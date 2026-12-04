using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// Download + install of hosted Workshop items: the real hook code (DownloadItem slot, worker, Srv.Download over HTTP, extractor, marker, callbacks) against a loopback server that serves real zip
/// packages, with hostile packages, hash/size/ETag mismatches, a dead and a hanging server, dropped connections (resume), updates, unsubscribe safety, concurrency and MAX_PATH.
/// </summary>
internal static partial class ContentChecks
{
    /// <summary>A package server on 127.0.0.1: GET api/workshop/items/{id}/package with Range/If-Range/ETag, a token check, and knobs to misbehave.</summary>
    internal sealed class PkgServer : IDisposable
    {
        public int Port; private HttpListener? _l; private volatile bool _stop;
        public readonly ConcurrentDictionary<ulong, byte[]> Data = new ConcurrentDictionary<ulong, byte[]>();
        public readonly ConcurrentDictionary<ulong, string> EtagOf = new ConcurrentDictionary<ulong, string>();
        public int PackageRequests; public readonly List<string> Ranges = new List<string>();
        public ManualResetEventSlim? Gate;          // when set: half of the body is sent, then the server waits for the gate
        public int DropFirst;                       // the first N package requests lose the connection after 40% of the body
        public int StatusOverride; public bool Hang; public string? EtagOverride;
        public string Token = "tok";
        public Func<string>? SessionSubs;           // the WorkshopSubscriptions array of a new session (a relogin re-reads the subscriptions)

        public PkgServer()
        {
            var port = 44000 + Environment.TickCount % 3000;
            for (var i = 0; i < 40 && _l == null; i++) { try { var l = new HttpListener(); l.Prefixes.Add("http://127.0.0.1:" + (port + i) + "/"); l.Start(); _l = l; Port = port + i; } catch { } }
            if (_l == null) throw new InvalidOperationException("loopback listener");
            new Thread(() => { while (!_stop) { HttpListenerContext c; try { c = _l.GetContext(); } catch { return; } ThreadPool.QueueUserWorkItem(_ => { try { Handle(c); } catch { try { c.Response.Abort(); } catch { } } }); } }) { IsBackground = true }.Start();
        }

        public string Url => "http://127.0.0.1:" + Port;

        private void Handle(HttpListenerContext c)
        {
            var path = c.Request.Url!.AbsolutePath;
            var r = c.Response;
            if (c.Request.HttpMethod == "POST" && path == "/api/auth/steam/session") { Write(r, 200, Encoding.UTF8.GetBytes("{\"AccessToken\":\"" + Token + "\",\"User\":{\"SteamId\":76561197960266728},\"WorkshopSubscriptions\":" + (SessionSubs?.Invoke() ?? "[]") + "}")); return; }
            if (c.Request.Headers["Authorization"] != "Bearer " + Token) { Write(r, 401, new byte[0]); return; }
            var parts = path.Split('/');   // "", api, workshop, items, id, package
            if (parts.Length != 6 || parts[5] != "package" || !ulong.TryParse(parts[4], out var id)) { Write(r, 404, new byte[0]); return; }
            var n = Interlocked.Increment(ref PackageRequests);
            lock (Ranges) Ranges.Add((c.Request.Headers["Range"] ?? "") + "|" + (c.Request.Headers["If-Range"] ?? ""));
            if (StatusOverride != 0) { Write(r, StatusOverride, new byte[0]); return; }
            if (Hang) { Thread.Sleep(5000); try { r.Abort(); } catch { } return; }
            if (!Data.TryGetValue(id, out var data)) { Write(r, 404, new byte[0]); return; }
            var etag = EtagOverride ?? (EtagOf.TryGetValue(id, out var e0) ? e0 : "\"" + Hex(SHA256.Create().ComputeHash(data)) + "\"");
            r.Headers["ETag"] = etag; r.Headers["Accept-Ranges"] = "bytes"; r.ContentType = "application/zip";
            long start = 0; var status = 200;
            var rg = c.Request.Headers["Range"]; var ifr = c.Request.Headers["If-Range"];
            if (rg != null && rg.StartsWith("bytes=") && (ifr == null || ifr == etag))
            {
                start = long.Parse(rg.Substring(6).TrimEnd('-').Split('-')[0]); status = 206;
                r.Headers["Content-Range"] = "bytes " + start + "-" + (data.Length - 1) + "/" + data.Length;
            }
            var len = data.Length - start;
            r.StatusCode = status; r.ContentLength64 = len;
            var cut = DropFirst >= n ? (int)(len * 4 / 10) : -1;
            var gate = Gate;
            if (cut >= 0) { r.OutputStream.Write(data, (int)start, cut); r.OutputStream.Flush(); Thread.Sleep(50); r.Abort(); return; }
            if (gate != null) { var half = (int)(len / 2); r.OutputStream.Write(data, (int)start, half); r.OutputStream.Flush(); gate.Wait(15000); r.OutputStream.Write(data, (int)start + half, (int)(len - half)); }
            else r.OutputStream.Write(data, (int)start, (int)len);
            r.Close();
        }

        private static void Write(HttpListenerResponse r, int code, byte[] b) { r.StatusCode = code; r.ContentLength64 = b.Length; r.OutputStream.Write(b, 0, b.Length); r.Close(); }
        public void Dispose() { _stop = true; try { _l?.Stop(); } catch { } }
    }

    private static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
    private static string Sha(byte[] b) { using (var s = SHA256.Create()) return Hex(s.ComputeHash(b)); }

    private sealed class ZEntry { public string Name = ""; public byte[] Data = new byte[0]; public int? Attr; }
    private static ZEntry ZE(string n, string text, int? attr = null) => new ZEntry { Name = n, Data = Encoding.UTF8.GetBytes(text), Attr = attr };

    private static byte[] BuildZip(IEnumerable<ZEntry> entries)
    {
        using (var ms = new MemoryStream())
        {
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true, Encoding.UTF8))
                foreach (var e in entries)
                {
                    var en = z.CreateEntry(e.Name, CompressionLevel.Optimal);
                    en.ExternalAttributes = e.Attr ?? (0x81A4 << 16);
                    using (var s = en.Open()) s.Write(e.Data, 0, e.Data.Length);
                }
            return ms.ToArray();
        }
    }

    private static byte[] Noise(int n, int seed) { var b = new byte[n]; new Random(seed).NextBytes(b); for (var i = 0; i < n; i++) b[i] = (byte)('a' + b[i] % 26); return b; }

    private static List<ZEntry> GoodFiles(string tag) => new List<ZEntry>
    {
        ZE("hero_selection.lua", "print('hero " + tag + "')"), ZE("bot_generic.lua", "-- generic " + tag), ZE(".gitignore", "*.tmp"), ZE("LICENSE", "MIT " + tag),
        ZE("docs/api/\u5B98\u65B9\u673A\u5668\u4EBA_2019.txt", "unicode name " + tag), ZE("docs/readme.md", "# " + tag), ZE("empty.txt", ""),
        new ZEntry { Name = "data/big.txt", Data = Noise(700_000, tag.Length) },
    };

    private static byte[] MemBytes(string s) => Encoding.UTF8.GetBytes(s);

    private static void DownloadChecks(string tmp)
    {
        var oldC = Srv.C; var oldTok = Srv.Token; var oldHas = Srv.HasSession; var oldSelf = Srv.SelfId; var oldGame = SteamApps.GameDir;
        var oldAuto = SteamUGC.AutoStartOnSubscribe; var oldAutoSub = SteamUGC.AutoStartSubscribed; SteamUGC.AutoStartSubscribed = false; var oldLim = SteamUGC.PackageLimits;
        var work = Path.Combine(tmp, "dl"); Directory.CreateDirectory(work);
        var root = Path.Combine(work, "root");
        PkgServer? srv = null;
        try
        {
            srv = new PkgServer();
            Srv.C = new Cfg { AppId = 570, ReportedAppId = 570, AccountId = 1000, Language = "english", Server = srv.Url };
            Srv.Token = "tok"; Srv.HasSession = true; Srv.SelfId = 76561197960266728UL;
            SteamUGC.WorkshopRoot = root; SteamUGC.AutoStartOnSubscribe = false; SteamUGC.MarkerTtlMs = 0;
            SteamUGC.RetryMinMs = 0; SteamUGC.MaxAttempts = 1000; SteamUGC.TransferRetryMs = 20; SteamUGC.TransferTimeoutMs = 4000;
            var fake = new FakeUgc();
            SteamUGC.Server = (m, p, b) => m == "DELETE" ? new Dictionary<string, object> { ["Success"] = true } : fake.Handle(m, p, b);
            var o = Obj("STEAMUGC_INTERFACE_VERSION021");
            var cbs = new List<Hub.Pending>(); void Pump() { cbs.AddRange(Drain(false)); }
            int St(ulong id) => (int)Call(o, "GetItemState", (long)id);
            string Content(ulong id) => Path.Combine(root, "Content", "570", id.ToString());
            string MarkerOf(ulong id) => Path.Combine(root, "_skynet-state", id + ".json");
            int Results(ulong id, int res) { Pump(); return cbs.Count(p => p.Id == 3406 && BitConverter.ToUInt64(p.Data, 8) == id && BitConverter.ToInt32(p.Data, 16) == res); }
            int Installed(ulong id) { Pump(); return cbs.Count(p => p.Id == 3405 && BitConverter.ToUInt64(p.Data, 8) == id); }
            bool WaitFor(Func<bool> f, int ms = 8000) { var end = Environment.TickCount + ms; while (Environment.TickCount < end) { if (f()) return true; Thread.Sleep(5); } return f(); }
            string Sub(ulong id, int rev) => "{\"PublishedFileId\":" + id + ",\"SubscribedAtUtc\":\"2024-01-01T00:00:00Z\",\"DisabledLocally\":false,\"Item\":" + J.Dump(fake.Items[id]) + "}";
            void Publish(ulong id, byte[] zip, int rev, string? shaOverride = null, long? sizeOverride = null)
            {
                var d = Hosted(id, "item " + id, rev); d["ConsumerAppId"] = 570; d["CreatorAppId"] = 570;
                d["Package"] = new Dictionary<string, object> { ["Revision"] = rev, ["Size"] = sizeOverride ?? zip.Length, ["Sha256"] = shaOverride ?? Sha(zip), ["Files"] = 1 };
                fake.Items[id] = d; if (!fake.Order.Contains(id)) fake.Order.Add(id);
                srv!.Data[id] = zip;
            }
            var curSubs = new List<ulong>();
            srv.SessionSubs = () => { lock (curSubs) return "[" + string.Join(",", curSubs.Select(i => Sub(i, 1))) + "]"; };
            void Subscribe(params ulong[] ids) { lock (curSubs) { curSubs.Clear(); curSubs.AddRange(ids); } SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[" + string.Join(",", ids.Select(i => Sub(i, 1))) + "]}")); }
            bool SameTree(string folder, IEnumerable<ZEntry> expect) => expect.All(e => File.Exists(Path.Combine(folder, e.Name.Replace('/', '\\'))) && File.ReadAllBytes(Path.Combine(folder, e.Name.Replace('/', '\\'))).SequenceEqual(e.Data))
                && Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length == expect.Count();
            bool NoLeftovers() => !Directory.Exists(Path.Combine(root, "Content", "570")) || Directory.GetFileSystemEntries(Path.Combine(root, "Content", "570")).All(x => !Path.GetFileName(x).StartsWith(".tmp-") && !Path.GetFileName(x).StartsWith(".old-"));
            bool NoParts() => !Directory.Exists(Path.Combine(root, "_skynet-dl")) || Directory.GetFiles(Path.Combine(root, "_skynet-dl")).Length == 0;
            void Settle() { SteamUGC.WaitDownloads(10000); SteamUGC.ResetDownloadState(); }

            // ---- A: success path, states over time, queue (B waits behind A), progress, dedupe, callbacks, files ----
            const ulong A = 7001, B = 7002;
            var filesA = GoodFiles("A"); var zipA = BuildZip(filesA); var filesB = GoodFiles("B"); var zipB = BuildZip(filesB);
            Publish(A, zipA, 1); Publish(B, zipB, 1); Subscribe(A, B);
            var folderBuf = Buf(520); var sizeBuf = Buf(16); var stampBuf = Buf(16);
            Check(St(A) == 9 && Call(o, "GetItemInstallInfo", (long)A, (long)sizeBuf, (long)folderBuf, 512, (long)stampBuf) == 0 && Call(o, "GetItemDownloadInfo", (long)A, (long)sizeBuf, (long)stampBuf) == 0, "before DownloadItem: Subscribed|NeedsUpdate (9), no install info, no download info");
            srv.Gate = new ManualResetEventSlim(false);
            var calls = 0; for (var i = 0; i < 100; i++) calls += (int)Call(o, "DownloadItem", (long)A, 1);
            var seenA = new List<int>(); int last = -1;
            Check(calls == 100, "DownloadItem on a hosted subscribed item returns true every time");
            var size = Buf(16, 0); var tot = Buf(16, 0);
            Check(WaitFor(() => { var s = St(A); if (s != last) { seenA.Add(s); last = s; } return s == 25; }), "A: the job runs (state 25 = Subscribed|NeedsUpdate|Downloading)");
            Check(WaitFor(() => Call(o, "GetItemDownloadInfo", (long)A, (long)size, (long)tot) == 1 && Marshal.ReadInt64(size) > 0 && Marshal.ReadInt64(size) < zipA.Length), "A: GetItemDownloadInfo shows partial progress of the real transfer");
            Check(Marshal.ReadInt64(tot) == zipA.Length && Marshal.ReadInt64(size) <= zipA.Length, "A: total bytes = package size");
            for (var i = 0; i < 20; i++) Call(o, "DownloadItem", (long)A, 1);
            Check(Call(o, "DownloadItem", (long)B, 0) == 1 && St(B) == 41, "B queued behind A: Subscribed|NeedsUpdate|DownloadPending (41) (" + St(B) + ")");
            Check(Call(o, "GetItemDownloadInfo", (long)B, (long)size, (long)tot) == 1 && Marshal.ReadInt64(size) == 0, "B: download info while queued: 0 bytes done");
            Check(St(A) == 25 && Call(o, "GetItemInstallInfo", (long)A, (long)sizeBuf, (long)folderBuf, 512, (long)stampBuf) == 0, "A while downloading: state 25, nothing installed yet, no folder");
            srv.Gate.Set(); srv.Gate = null;
            Check(WaitFor(() => St(A) == 5) && WaitFor(() => St(B) == 5), "A then B reach Subscribed|Installed (5)");
            seenA.Add(St(A));
            Check(srv.PackageRequests == 2, "one package request per item despite 120 DownloadItem calls (" + srv.PackageRequests + ")");
            Marshal.WriteInt64(sizeBuf, -1); Marshal.WriteInt32(stampBuf, 0);
            var ok = Call(o, "GetItemInstallInfo", (long)A, (long)sizeBuf, (long)folderBuf, 512, (long)stampBuf) == 1;
            var bytesA = filesA.Sum(e => (long)e.Data.Length);
            Check(ok && Ansi(folderBuf) == Content(A) && Marshal.ReadInt64(sizeBuf) == bytesA && Math.Abs(Marshal.ReadInt32(stampBuf) - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) < 60, "A: GetItemInstallInfo = true, folder <root>\\Content\\570\\id, size on disk, install time");
            Check(SameTree(Content(A), filesA) && SameTree(Content(B), filesB), "A and B extracted byte-identical (incl. unicode name, dotfile, empty file, 700 KB file)");
            Check(File.Exists(MarkerOf(A)) && !Directory.GetFiles(Content(A), "*skynet*", SearchOption.AllDirectories).Any() && NoLeftovers() && NoParts(), "marker outside the content folder; no .tmp/.old/.part leftovers");
            Check(Results(A, 1) == 1 && Installed(A) == 1 && Results(B, 1) == 1 && Installed(B) == 1, "DownloadItemResult_t (3406) and ItemInstalled_t (3405) posted exactly once per item");
            var cb = cbs.First(p => p.Id == 3406 && BitConverter.ToUInt64(p.Data, 8) == A);
            Check(cb.Data.Length == 24 && BitConverter.ToInt32(cb.Data, 0) == 570 && BitConverter.ToInt32(cb.Data, 16) == 1 && cbs.First(p => p.Id == 3405).Data.Length == 32, "callback layouts: DownloadItemResult_t {u32 app@0, u64 id@8, i32 result@16} (24 bytes), ItemInstalled_t {u32 app@0, u64 id@8} (32 bytes)");
            Check(seenA.Contains(25) && seenA[seenA.Count - 1] == 5 && seenA.All(s => s == 9 || s == 33 || s == 41 || s == 25 || s == 5 || s == 17), "state sequence of A: " + string.Join(" -> ", seenA));
            Check(Call(o, "GetItemDownloadInfo", (long)A, (long)size, (long)tot) == 0, "no download info after the install");
            // buffer bound: a path that does not fit is not written, a canary after the buffer stays
            var small = Buf(16, 0xEE); Check(Call(o, "GetItemInstallInfo", (long)A, (long)sizeBuf, (long)small, 8, (long)stampBuf) == 0 && Untouched2(small, 0, 16, 0xEE), "GetItemInstallInfo with a too small cch writes nothing");
            var fit = Buf(Content(A).Length + 1 + 8, 0xEE); Call(o, "GetItemInstallInfo", (long)A, (long)sizeBuf, (long)fit, (uint)(Content(A).Length + 1), (long)stampBuf);
            Check(Ansi(fit) == Content(A) && Untouched2(fit, Content(A).Length + 1, Content(A).Length + 9, 0xEE), "GetItemInstallInfo writes the path bounded by cch (canary intact)");
            Check(Call(o, "DownloadItem", (long)A, 1) == 1 && srv.PackageRequests == 2 && St(A) == 5, "DownloadItem on a current item: true, no new transfer");
            Settle();

            // ---- B: hostile packages ----
            var hostile = new List<(string Name, List<ZEntry> Files)>
            {
                ("zip-slip ../", new List<ZEntry> { ZE("a.lua", "x"), ZE("../evil.txt", "evil") }),
                ("zip-slip nested", new List<ZEntry> { ZE("a/../../evil.txt", "evil") }),
                ("backslash", new List<ZEntry> { ZE("..\\evil.txt", "evil") }),
                ("absolute /", new List<ZEntry> { ZE("/evil.txt", "evil") }),
                ("drive letter", new List<ZEntry> { ZE("C:/evil.txt", "evil") }),
                ("UNC", new List<ZEntry> { ZE("//server/share/evil.txt", "evil") }),
                ("ADS", new List<ZEntry> { ZE("a.lua", "x"), ZE("a.lua:evil", "evil") }),
                ("reserved name", new List<ZEntry> { ZE("con.txt", "x") }),
                ("reserved dir", new List<ZEntry> { ZE("aux/x.txt", "x") }),
                ("8.3 alias", new List<ZEntry> { ZE("PROGRA~1.txt", "x") }),
                ("trailing dot", new List<ZEntry> { ZE("a.lua.", "x") }),
                ("symlink attr", new List<ZEntry> { ZE("a.lua", "x"), ZE("link.lua", "..\\..\\evil.txt", unchecked((int)(0xA1FFu << 16))) }),
                ("reparse attr", new List<ZEntry> { ZE("a.lua", "x", (0x81A4 << 16) | 0x400) }),
                ("forbidden ext", new List<ZEntry> { ZE("a.lua", "x"), ZE("x.dll", "MZ") }),
                ("forbidden dotfile", new List<ZEntry> { ZE(".exe", "MZ") }),
                ("case duplicate", new List<ZEntry> { ZE("A.lua", "1"), ZE("a.lua", "2") }),
                ("file and folder", new List<ZEntry> { ZE("a", "1"), ZE("a/b.lua", "2") }),
                ("too long relative path", new List<ZEntry> { ZE(new string('d', 80) + "/" + new string('f', 80) + ".lua", "x") }),
                ("empty package", new List<ZEntry>()),
                ("zip bomb", new List<ZEntry> { new ZEntry { Name = "bomb.txt", Data = new byte[6 * 1024 * 1024] } }),
            };
            var evilFound = false; ulong hid = 7100;
            foreach (var h in hostile)
            {
                hid++; var z = BuildZip(h.Files); Publish(hid, z, 1); Subscribe(hid);
                var before = srv.PackageRequests;
                Call(o, "DownloadItem", (long)hid, 1);
                var done = WaitFor(() => Results(hid, 2) == 1);
                Check(done && St(hid) == 9 && !Directory.Exists(Content(hid)) && !File.Exists(MarkerOf(hid)) && NoLeftovers() && NoParts() && Installed(hid) == 0, "hostile package '" + h.Name + "' rejected: result 2, state 9, nothing installed, no leftovers");
                if (Directory.GetFiles(work, "evil.txt", SearchOption.AllDirectories).Length > 0 || File.Exists(Path.Combine(tmp, "evil.txt")) || File.Exists(Path.Combine(root, "evil.txt"))) evilFound = true;
                Settle();
            }
            Check(!evilFound, "no file escaped the extraction directory");
            // too many entries / total size / MAX_PATH of the destination
            {
                var lim = SteamUGC.PackageLimits; SteamUGC.PackageLimits = new WorkshopPackage.Limits { MaxEntries = 3 };
                hid++; Publish(hid, BuildZip(GoodFiles("many")), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && !Directory.Exists(Content(hid)) && NoLeftovers(), "more entries than the limit: rejected as a whole");
                Settle();
                SteamUGC.PackageLimits = new WorkshopPackage.Limits { MaxTotalBytes = 100_000 };
                hid++; Publish(hid, BuildZip(GoodFiles("total")), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && !Directory.Exists(Content(hid)) && NoLeftovers(), "inflated total above the limit: rejected, nothing left");
                Settle();
                // MAX_PATH: a 140 character relative path is under the server limit but over MAX_PATH under a deep root
                SteamUGC.PackageLimits = lim;
                var deep = Path.Combine(work, new string('r', 70), new string('s', 40)); SteamUGC.WorkshopRoot = deep;
                var rel = new string('p', 60) + "/" + new string('q', 78) + ".lua";
                hid++; Publish(hid, BuildZip(new List<ZEntry> { ZE("a.lua", "x"), ZE(rel, "x") }), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && !Directory.Exists(Path.Combine(deep, "Content", "570", hid.ToString())), "destination over MAX_PATH (root " + deep.Length + " + " + rel.Length + "): rejected, never truncated");
                SteamUGC.WorkshopRoot = root; Settle();
                // a root path leaving no room for entries: refused before any directory is created
                var huge = work + "\\" + new string('h', 200 - work.Length - 1); SteamUGC.WorkshopRoot = huge;
                hid++; Publish(hid, BuildZip(GoodFiles("huge")), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && !Directory.Exists(Path.Combine(huge, "Content")) && !Directory.Exists(huge), "a root path too long for any entry (" + huge.Length + "): download refused before any file is written");
                SteamUGC.WorkshopRoot = root; Settle();
            }

            // ---- C: wrong hash, wrong size, wrong ETag, corrupt zip ----
            {
                var good = BuildZip(GoodFiles("hash"));
                hid++; Publish(hid, good, 1, shaOverride: new string('0', 64)); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && St(hid) == 9 && !Directory.Exists(Content(hid)) && NoParts() && NoLeftovers(), "wrong SHA-256 in the row: rejected, state back to 9, part file removed");
                Settle();
                hid++; Publish(hid, good, 1, sizeOverride: good.Length + 5); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1, 15000) && !Directory.Exists(Content(hid)) && NoParts(), "package shorter than the announced size: rejected");
                Settle();
                hid++; Publish(hid, good, 1); Subscribe(hid); srv.EtagOverride = "\"" + new string('1', 64) + "\""; Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && !Directory.Exists(Content(hid)), "ETag different from the row hash: rejected"); srv.EtagOverride = null;
                Settle();
                var junk = Noise(5000, 3); hid++; Publish(hid, junk, 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && !Directory.Exists(Content(hid)) && NoLeftovers() && NoParts(), "right hash but not a zip: rejected, nothing left");
                Settle();
                var trunc = good.Take(good.Length / 2).ToArray(); hid++; Publish(hid, trunc, 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && !Directory.Exists(Content(hid)) && NoLeftovers(), "truncated zip with a matching hash: rejected, nothing left");
                Settle();
            }

            // ---- D: server down, timeout, backoff, attempts and cooldown, auth failure, 404/410 ----
            {
                var good = BuildZip(GoodFiles("net")); hid++; var N1 = hid; Publish(N1, good, 1); Subscribe(N1);
                srv.StatusOverride = 500; SteamUGC.TransferTries = 1; SteamUGC.RetryMinMs = 600; SteamUGC.MaxAttempts = 3; SteamUGC.CooldownMs = 900;
                Call(o, "DownloadItem", (long)N1, 1);
                Check(WaitFor(() => Results(N1, 2) == 1) && St(N1) == 9, "server error 500: DownloadItemResult 2, state 9");
                var reqs = srv.PackageRequests; var getItems = fake.Log.Count(x => x == "GET api/workshop/items/" + N1);
                var t0 = Environment.TickCount; var spin = 0; while (Environment.TickCount - t0 < 400) { Call(o, "DownloadItem", (long)N1, 1); spin++; Thread.Sleep(2); }
                Check(spin > 10 && srv.PackageRequests == reqs && fake.Log.Count(x => x == "GET api/workshop/items/" + N1) == getItems && St(N1) == 9, "100 ms polling inside the backoff window does not hit the server (" + spin + " calls)");
                Thread.Sleep(300);
                Call(o, "DownloadItem", (long)N1, 1);
                Check(WaitFor(() => Results(N1, 2) == 2), "after the backoff the next DownloadItem makes the next attempt");
                Thread.Sleep(650); Call(o, "DownloadItem", (long)N1, 1);
                Check(WaitFor(() => Results(N1, 2) == 3) && SteamUGC.FailedAttempts(N1) == 3, "third attempt");
                Thread.Sleep(650);
                Check(Call(o, "DownloadItem", (long)N1, 1) == 0 && SteamUGC.FailedAttempts(N1) == 3, "after the maximum attempts DownloadItem gives up (false) during the cooldown");
                Thread.Sleep(450); srv.StatusOverride = 0;
                Check(Call(o, "DownloadItem", (long)N1, 1) == 1 && WaitFor(() => St(N1) == 5) && SameTree(Content(N1), GoodFiles("net")), "after the cooldown a new attempt starts and succeeds once the server is back");
                Settle(); SteamUGC.RetryMinMs = 0; SteamUGC.MaxAttempts = 1000;
                // 401 / 404 / 410 map to AccessDenied / FileNotFound / Fail without retries inside the attempt
                SteamUGC.TransferTries = 3;
                foreach (var (code, want) in new[] { (403, 15), (404, 9), (410, 2) })
                {
                    hid++; Publish(hid, good, 1); Subscribe(hid); srv.StatusOverride = code; var r0 = srv.PackageRequests; Call(o, "DownloadItem", (long)hid, 1);
                    Check(WaitFor(() => Results(hid, want) == 1) && srv.PackageRequests - r0 == 1 && St(hid) == 9, "HTTP " + code + " -> DownloadItemResult " + want + ", one request");
                    Settle();
                }
                srv.StatusOverride = 0;
                // token no longer valid: 401 -> new session (with the subscriptions) -> the retry succeeds
                hid++; var L1 = hid; var fl1 = GoodFiles("relogin"); Publish(L1, BuildZip(fl1), 1); Subscribe(L1); srv.Token = "other"; Call(o, "DownloadItem", (long)L1, 1);
                Check(WaitFor(() => St(L1) == 5) && SameTree(Content(L1), fl1) && Srv.Token == "other", "401: the hook logs in again and the download succeeds");
                srv.Token = "tok"; Srv.Token = "tok"; Srv.HasSession = true; Settle();
                // 401 even after the new session: AccessDenied
                hid++; Publish(hid, good, 1); Subscribe(hid); srv.StatusOverride = 401; Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 15) == 1) && St(hid) == 9, "401 after logging in again: AccessDenied (15)");
                srv.StatusOverride = 0; Srv.Token = "tok"; Srv.HasSession = true; Settle();
                // hanging server: socket timeout -> 16
                hid++; Publish(hid, good, 1); Subscribe(hid); srv.Hang = true; SteamUGC.TransferTimeoutMs = 300; SteamUGC.TransferTries = 1; Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 16) == 1) && St(hid) == 9 && NoParts(), "server that never answers: timeout result 16, state 9");
                srv.Hang = false; SteamUGC.TransferTimeoutMs = 4000; SteamUGC.TransferTries = 3; Settle();
                // server unreachable (closed port) -> 3
                var realUrl = Srv.C.Server; Srv.C.Server = "http://127.0.0.1:9";
                hid++; Publish(hid, good, 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 3) == 1, 20000) && St(hid) == 9, "server unreachable: NoConnection (3), state 9");
                Srv.C.Server = realUrl; Settle();
                // metadata endpoint down: no transfer at all
                var keep = SteamUGC.Server; SteamUGC.Server = (m, p, b) => null; var r1 = srv.PackageRequests;
                hid++; var ghost = hid; Publish(ghost, good, 1); Subscribe(ghost); Call(o, "DownloadItem", (long)ghost, 1);
                Check(WaitFor(() => Results(ghost, 3) == 1) && srv.PackageRequests == r1, "item details unavailable: failure 3 without a transfer"); SteamUGC.Server = keep; Settle();
            }

            // ---- E: dropped connection is resumed with Range + If-Range; cancel on unsubscribe; shutdown ----
            {
                var files = GoodFiles("resume"); var z = BuildZip(files); hid++; var R1 = hid; Publish(R1, z, 1); Subscribe(R1);
                lock (srv.Ranges) srv.Ranges.Clear(); var r0 = srv.PackageRequests; srv.DropFirst = srv.PackageRequests + 1;
                Call(o, "DownloadItem", (long)R1, 1);
                Check(WaitFor(() => St(R1) == 5) && srv.PackageRequests - r0 == 2 && SameTree(Content(R1), files), "connection lost at 40%: the second request resumes and the result is byte-identical");
                string r2; lock (srv.Ranges) r2 = srv.Ranges.Last();
                Check(r2.StartsWith("bytes=") && r2.EndsWith("|\"" + Sha(z) + "\""), "resume request carries Range and If-Range = the strong ETag (" + r2.Substring(0, Math.Min(30, r2.Length)) + ")");
                Settle(); srv.DropFirst = 0;
                // unsubscribe during the transfer: the job is canceled, nothing installed, no callbacks
                hid++; var U1 = hid; Publish(U1, BuildZip(GoodFiles("cancel")), 1); Subscribe(U1); srv.Gate = new ManualResetEventSlim(false);
                Call(o, "DownloadItem", (long)U1, 1);
                Check(WaitFor(() => Call(o, "GetItemDownloadInfo", (long)U1, (long)size, (long)tot) == 1 && Marshal.ReadInt64(size) > 0), "transfer running");
                var cu = (ulong)Call(o, "UnsubscribeItem", (long)U1); SteamUGC.Drain();
                srv.Gate.Set(); srv.Gate = null;
                Check(WaitFor(() => SteamUGC.WaitDownloads(50)) && St(U1) == 0 && !Directory.Exists(Content(U1)) && !File.Exists(MarkerOf(U1)) && NoParts() && NoLeftovers() && Results(U1, 1) == 0 && Installed(U1) == 0, "unsubscribe during a download cancels it: nothing installed, no callbacks, no part file");
                Settle();
                // shutdown: CancelAllDownloads
                hid++; var S1 = hid; Publish(S1, BuildZip(GoodFiles("stop")), 1); Subscribe(S1); srv.Gate = new ManualResetEventSlim(false);
                Call(o, "DownloadItem", (long)S1, 1);
                WaitFor(() => Call(o, "GetItemDownloadInfo", (long)S1, (long)size, (long)tot) == 1 && Marshal.ReadInt64(size) > 0);
                SteamUGC.CancelAllDownloads(); srv.Gate.Set(); srv.Gate = null;
                Check(SteamUGC.WaitDownloads(8000) && St(S1) == 9 && !Directory.Exists(Content(S1)) && NoParts() && Results(S1, 1) == 0, "shutdown cancels the job: state 9, no files, no callbacks");
                Settle();
            }

            // ---- F: update: a newer revision makes NeedsUpdate; DownloadItem replaces atomically; the old folder is gone ----
            {
                var v1 = new List<ZEntry> { ZE("hero_selection.lua", "v1"), ZE("old_only.lua", "gone later"), ZE("keep.txt", "k1") }; var v2 = new List<ZEntry> { ZE("hero_selection.lua", "v2"), ZE("new_only.lua", "new"), ZE("keep.txt", "k2") };
                hid++; var P = hid; Publish(P, BuildZip(v1), 1); Subscribe(P); Call(o, "DownloadItem", (long)P, 1);
                Check(WaitFor(() => St(P) == 5) && SameTree(Content(P), v1), "update: revision 1 installed (5)");
                Settle(); Pump(); cbs.Clear();
                // a listing that carries revision 2 makes the subscribed item NeedsUpdate
                var up = Hosted(P, "item", 2); up["ConsumerAppId"] = 570; up["Package"] = new Dictionary<string, object> { ["Revision"] = 2, ["Size"] = BuildZip(v2).Length, ["Sha256"] = Sha(BuildZip(v2)), ["Files"] = 3 };
                fake.Items[P] = up; srv.Data[P] = BuildZip(v2);
                var q = Call(o, "CreateQueryUGCDetailsRequest", (long)MakeIds(P), 1); Send(o, q); Call(o, "ReleaseQueryUGCRequest", q);
                Check(St(P) == 13, "a newer server revision in a listing: installed + NeedsUpdate (13) (" + St(P) + ")");
                var gate = new ManualResetEventSlim(false); srv.Gate = gate;
                Call(o, "DownloadItem", (long)P, 1);
                Check(WaitFor(() => St(P) == 29) && SameTree(Content(P), v1), "while updating: 29 (installed old | NeedsUpdate | Downloading), the old content stays usable");
                gate.Set(); srv.Gate = null;
                Check(WaitFor(() => St(P) == 5) && SameTree(Content(P), v2) && NoLeftovers() && Results(P, 1) == 1 && Installed(P) == 1, "update installed: only the new revision's files, state 5, callbacks again");
                var mk = J.Parse(File.ReadAllText(MarkerOf(P)));
                Check(J.I(mk, "revision") == 2 && J.S(mk, "sha256") == Sha(BuildZip(v2)) && J.S(mk, "source") == "skynet" && J.U64(mk, "id") == P, "marker carries revision 2, sha256, source, id");
                Settle();
                // a failed update keeps the old install usable
                var v3 = BuildZip(new List<ZEntry> { ZE("a.lua", "3"), ZE("../evil.txt", "e") });
                var up3 = Hosted(P, "item", 3); up3["ConsumerAppId"] = 570; up3["Package"] = new Dictionary<string, object> { ["Revision"] = 3, ["Size"] = v3.Length, ["Sha256"] = Sha(v3), ["Files"] = 2 };
                fake.Items[P] = up3; srv.Data[P] = v3; Subscribe(P);
                Call(o, "DownloadItem", (long)P, 1);
                Check(WaitFor(() => Results(P, 2) == 1) && St(P) == 13 && SameTree(Content(P), v2) && NoLeftovers(), "failed update: the installed revision 2 stays in place, state 13");
                Settle();
            }

            // ---- G: unsubscribe removes only what is provably ours ----
            {
                var files = GoodFiles("unsub"); hid++; var X = hid; Publish(X, BuildZip(files), 1); Subscribe(X); Call(o, "DownloadItem", (long)X, 1); WaitFor(() => St(X) == 5); Settle();
                var cu = (ulong)Call(o, "UnsubscribeItem", (long)X); SteamUGC.Drain(); var r = Result(cu, 1315, 16);
                Check(r != null && BitConverter.ToInt32(r, 0) == 1 && !Directory.Exists(Content(X)) && !File.Exists(MarkerOf(X)) && St(X) == 0, "unsubscribe of an installed item removes its folder and marker");
                // foreign marker (other source): nothing deleted
                string Plant(ulong id, string marker) { Directory.CreateDirectory(Content(id)); File.WriteAllText(Path.Combine(Content(id), "keep.txt"), "mine"); Directory.CreateDirectory(Path.GetDirectoryName(MarkerOf(id))!); if (marker != null) File.WriteAllText(MarkerOf(id), marker); return Content(id); }
                void Unsub(ulong id) { fake.Items[id] = Hosted(id, "u", 1); fake.Items[id]["ConsumerAppId"] = 570; Subscribe(id); Call(o, "UnsubscribeItem", (long)id); SteamUGC.Drain(); }
                hid++; var Y = hid; var py = Plant(Y, "{\"source\":\"other\",\"revision\":1}"); Unsub(Y);
                Check(File.Exists(Path.Combine(py, "keep.txt")) && File.Exists(MarkerOf(Y)), "a marker of another source: content and marker untouched");
                hid++; var Z = hid; var pz = Plant(Z, "{\"source\":\"skynet\",\"id\":" + (Z + 1) + ",\"revision\":1}"); Unsub(Z);
                Check(File.Exists(Path.Combine(pz, "keep.txt")), "a marker that names another item: untouched");
                hid++; var W = hid; var pw = Plant(W, null!); Unsub(W);
                Check(File.Exists(Path.Combine(pw, "keep.txt")), "no marker (e.g. a real Steam folder with the same id): untouched");
                hid++; var V = hid; var pv = Plant(V, "garbage{"); Unsub(V);
                Check(File.Exists(Path.Combine(pv, "keep.txt")), "a garbage marker: untouched");
                // a path in the marker is never used
                var foreign = Path.Combine(work, "foreign"); Directory.CreateDirectory(foreign); File.WriteAllText(Path.Combine(foreign, "precious.txt"), "p");
                hid++; var T = hid; var pt = Plant(T, "{\"source\":\"skynet\",\"id\":" + T + ",\"revision\":1,\"folder\":\"" + foreign.Replace("\\", "\\\\") + "\",\"path\":\"" + foreign.Replace("\\", "\\\\") + "\"}"); Unsub(T);
                Check(File.Exists(Path.Combine(foreign, "precious.txt")) && !Directory.Exists(pt) && !File.Exists(MarkerOf(T)), "a folder named in the marker is ignored: the derived folder is removed, the foreign one is untouched");
                // junction as the content folder: refused; junction inside the content folder: removed as a link, target untouched
                var target = Path.Combine(work, "jt"); Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "precious.txt"), "p");
                hid++; var K = hid; Directory.CreateDirectory(Path.GetDirectoryName(MarkerOf(K))!); Directory.CreateDirectory(Path.Combine(root, "Content", "570"));
                File.WriteAllText(MarkerOf(K), "{\"source\":\"skynet\",\"id\":" + K + ",\"revision\":1}");
                var linkOk = Junction(Content(K), target);
                if (linkOk) { Unsub(K); Check(File.Exists(Path.Combine(target, "precious.txt")) && Directory.Exists(Content(K)), "the content folder is a junction: refused, target untouched"); Directory.Delete(Content(K)); }
                else Check(true, "junction creation unavailable here (skipped)");
                hid++; var K2 = hid; Plant(K2, "{\"source\":\"skynet\",\"id\":" + K2 + ",\"revision\":1}");
                linkOk = Junction(Path.Combine(Content(K2), "lnk"), target);
                if (linkOk) { Unsub(K2); Check(File.Exists(Path.Combine(target, "precious.txt")) && !Directory.Exists(Content(K2)) && !File.Exists(MarkerOf(K2)), "a junction inside the content folder is removed as a link, never followed"); }
                else Check(true, "junction creation unavailable here (skipped)");
            }

            // ---- H: concurrency, real Steam folder, root rules ----
            {
                var gs = new[] { 7501UL, 7502UL, 7503UL }; var fl = new Dictionary<ulong, List<ZEntry>>();
                foreach (var g in gs) { fl[g] = GoodFiles("c" + g); Publish(g, BuildZip(fl[g]), 1); }
                Subscribe(gs); var r0 = srv.PackageRequests; var bad = 0;
                var ths = Enumerable.Range(0, 8).Select(t => new Thread(() => { for (var i = 0; i < 150; i++) foreach (var g in gs) if (Call(o, "DownloadItem", (long)g, 1) != 1) Interlocked.Increment(ref bad); })).ToList();
                ths.ForEach(t => t.Start()); ths.ForEach(t => t.Join());
                var allIn = gs.All(g => WaitFor(() => St(g) == 5));
                Check(allIn && bad == 0 && srv.PackageRequests - r0 == 3 && gs.All(g => SameTree(Content(g), fl[g])) && gs.All(g => Results(g, 1) is >= 1 and <= 2 && Installed(g) == 1), "8 threads x 450 concurrent DownloadItem calls: one transfer per item, one set of callbacks, files identical (installed " + allIn + ", bad " + bad + ", " + (srv.PackageRequests - r0) + " requests, tree " + string.Join("/", gs.Select(g => SameTree(Content(g), fl[g]))) + ", results " + string.Join("/", gs.Select(g => Results(g, 1))) + ", installed cb " + string.Join("/", gs.Select(g => Installed(g))) + ")");
                Settle();
                // a real Steam folder with the same id is never read or written
                var steamDir = Path.Combine(work, "SteamLibrary", "steamapps", "workshop", "content", "570", "7601"); Directory.CreateDirectory(steamDir); File.WriteAllText(Path.Combine(steamDir, "real.lua"), "steam");
                var f7601 = GoodFiles("steam"); Publish(7601, BuildZip(f7601), 1); Subscribe(7601); SteamApps.GameDir = Path.Combine(work, "SteamLibrary", "steamapps", "common", "dota 2 beta", "game", "bin", "win64");
                Check(St(7601) == 9 && Call(o, "GetItemInstallInfo", 7601, (long)sizeBuf, (long)folderBuf, 512, 0) == 0, "a Steam workshop folder with the same id is not our install");
                Call(o, "DownloadItem", 7601, 1); WaitFor(() => St(7601) == 5);
                Check(File.ReadAllText(Path.Combine(steamDir, "real.lua")) == "steam" && Directory.GetFiles(steamDir).Length == 1 && SameTree(Content(7601), f7601), "the install goes to the SKYNET root; the Steam folder is unchanged");
                Settle();
                // root selection: explicit > env var > GameDir\SKYNET\Workshop; a Steam workshop path is refused
                SteamUGC.WorkshopRoot = null;
                var envOld = Environment.GetEnvironmentVariable("SKYNET_WORKSHOP_ROOT");
                try
                {
                    Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", null);
                    var dflt = Path.Combine(SteamApps.GameDir, "SKYNET", "Workshop");
                    var r1 = SteamUGC.Root();
                    Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", Path.Combine(work, "envroot"));
                    var r2 = SteamUGC.Root();
                    Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", Path.Combine(work, "SteamLibrary", "steamapps", "workshop"));
                    var r3 = SteamUGC.Root();
                    Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", "\\\\server\\share\\w");
                    var r4 = SteamUGC.Root();
                    Check(r1 == dflt && r2 == Path.Combine(work, "envroot") && r3 == null && r4 == null, "install root: default <GameDir>\\SKYNET\\Workshop (no scripts\\vscripts), SKYNET_WORKSHOP_ROOT overrides, a Steam workshop folder or a UNC path is refused (" + r1 + " | " + r2 + " | " + r3 + " | " + r4 + ")");
                    // default root with a Dota-like layout: game\dota\scripts\vscripts present -> skynet_ws under it; the old root is left alone
                    var gameDirOld = SteamApps.GameDir;
                    try
                    {
                        var dg = Path.Combine(work, "DotaLayout", "game", "bin", "win64"); Directory.CreateDirectory(dg);
                        SteamApps.GameDir = dg; Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", null);
                        var oldRoot = Path.Combine(dg, "SKYNET", "Workshop");
                        var n0 = SteamUGC.Root();
                        Check(n0 == oldRoot, "default root without scripts\\vscripts falls back to <GameDir>\\SKYNET\\Workshop (" + n0 + ")");
                        var vsDir = Path.Combine(work, "DotaLayout", "game", "dota", "scripts", "vscripts"); Directory.CreateDirectory(vsDir);
                        Directory.CreateDirectory(Path.Combine(oldRoot, "Content", "570", "1")); File.WriteAllText(Path.Combine(oldRoot, "Content", "570", "1", "keep.txt"), "old");
                        var n1 = SteamUGC.Root();
                        Check(n1 == Path.Combine(vsDir, "skynet_ws") && !n1!.Contains(".."), "default root with game\\dota\\scripts\\vscripts is game\\dota\\scripts\\vscripts\\skynet_ws, normalised (" + n1 + ")");
                        Check(File.ReadAllText(Path.Combine(oldRoot, "Content", "570", "1", "keep.txt")) == "old", "the old default root is left untouched");
                        SteamApps.GameDir = dg + "\\";
                        Check(SteamUGC.Root() == n1, "a trailing separator on GameDir gives the same default root");
                        SteamApps.GameDir = Path.Combine(work, "DotaLayout", "game", "bin", "win64", ".", "..", "win64");
                        Check(SteamUGC.Root() == n1, "dot segments in GameDir are normalised");
                        SteamApps.GameDir = dg;
                        Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", Path.Combine(work, "envroot2"));
                        Check(SteamUGC.Root() == Path.Combine(work, "envroot2"), "SKYNET_WORKSHOP_ROOT wins over the vscripts default");
                        Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", Path.Combine(vsDir, "..", "x"));
                        Check(SteamUGC.Root() == null, "'..' in SKYNET_WORKSHOP_ROOT is refused, not resolved");
                        Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", null);
                        Check(SteamUGC.DefaultRoot(null) == null && SteamUGC.DefaultRoot("") == null, "no game folder known: no default root");
                        Check(SteamUGC.DefaultRoot(Path.Combine(work, "NoSuchGame", "bin")) == Path.Combine(work, "NoSuchGame", "bin", "SKYNET", "Workshop"), "a layout without dota\\scripts\\vscripts keeps the old default root");
                        SteamApps.GameDir = Path.Combine(work, "SteamLibrary", "steamapps", "common", "dota 2 beta", "game", "bin", "win64");
                        var vsSteam = Path.Combine(work, "SteamLibrary", "steamapps", "common", "dota 2 beta", "game", "dota", "scripts", "vscripts"); Directory.CreateDirectory(vsSteam);
                        Check(SteamUGC.Root() == Path.Combine(vsSteam, "skynet_ws"), "a default root under steamapps\\common (not steamapps\\workshop) is accepted (" + SteamUGC.Root() + ")");
                    }
                    finally { SteamApps.GameDir = gameDirOld; }
                }
                finally { Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", envOld); SteamUGC.WorkshopRoot = root; }
            }

            // ---- J: review fixes: failed swaps keep the install, foreign folders are never replaced, links in the root, root rules, one 3406, disk full, stale sweep, entry count ----
            {
                var v1 = new List<ZEntry> { ZE("hero_selection.lua", "v1"), ZE("keep.txt", "k1") }; var v2 = new List<ZEntry> { ZE("hero_selection.lua", "v2"), ZE("new_only.lua", "n") };
                hid++; var P = hid; Publish(P, BuildZip(v1), 1); Subscribe(P); Call(o, "DownloadItem", (long)P, 1);
                Check(WaitFor(() => St(P) == 5) && SameTree(Content(P), v1), "J: revision 1 installed");
                Settle(); Pump(); cbs.Clear();
                void Bump(int rev, List<ZEntry> files) { var z = BuildZip(files); Publish(P, z, rev); Subscribe(P); }
                // (1) the rename of the installed folder is refused (antivirus): marker and install stay, state 13 and install info still true
                Bump(2, v2);
                SteamUGC.MoveHook = (from, to) => { if (from == Content(P)) throw new IOException("injected: folder locked"); };
                Call(o, "DownloadItem", (long)P, 1);
                Check(WaitFor(() => Results(P, 2) == 1) && St(P) == 13 && SameTree(Content(P), v1) && File.Exists(MarkerOf(P)) && J.I(J.Parse(File.ReadAllText(MarkerOf(P))), "revision") == 1 && Call(o, "GetItemInstallInfo", (long)P, (long)sizeBuf, (long)folderBuf, 512, (long)stampBuf) == 1 && NoLeftovers(), "rename of the old folder fails: old install, marker and install info stay (state 13)");
                Settle();
                // the second rename (new folder into place) fails: the old folder is put back
                SteamUGC.MoveHook = (from, to) => { if (to == Content(P) && from != Content(P)) { if (Directory.Exists(from) && Path.GetFileName(from).StartsWith(".tmp-")) throw new IOException("injected: second rename"); } };
                Call(o, "DownloadItem", (long)P, 1);
                Check(WaitFor(() => Results(P, 2) == 2) && St(P) == 13 && SameTree(Content(P), v1) && J.I(J.Parse(File.ReadAllText(MarkerOf(P))), "revision") == 1 && NoLeftovers(), "rename of the new folder fails: the old folder is restored, marker intact");
                SteamUGC.MoveHook = null; Settle();
                // a real open handle inside the folder
                using (var hold = new FileStream(Path.Combine(Content(P), "hero_selection.lua"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Call(o, "DownloadItem", (long)P, 1);
                    Check(WaitFor(() => Results(P, 2) == 3) && St(P) == 13 && SameTree(Content(P), v1) && File.Exists(MarkerOf(P)) && NoLeftovers(), "an open handle in the installed folder blocks the swap: install and marker stay");
                }
                Settle();
                Call(o, "DownloadItem", (long)P, 1);
                Check(WaitFor(() => St(P) == 5) && SameTree(Content(P), v2), "after the handle is released the update installs");
                Settle();
                // (2) a folder that exists without a marker, or with a foreign marker, is never replaced
                hid++; var F1 = hid; Publish(F1, BuildZip(GoodFiles("f1")), 1); Subscribe(F1); Directory.CreateDirectory(Content(F1)); File.WriteAllText(Path.Combine(Content(F1), "users_own.txt"), "mine");
                Call(o, "DownloadItem", (long)F1, 1);
                Check(WaitFor(() => Results(F1, 15) == 1) && File.ReadAllText(Path.Combine(Content(F1), "users_own.txt")) == "mine" && Directory.GetFileSystemEntries(Content(F1)).Length == 1 && !File.Exists(MarkerOf(F1)) && NoLeftovers() && St(F1) == 9, "an existing folder without marker is not replaced: AccessDenied (15), file intact, no leftovers");
                Settle();
                hid++; var F2 = hid; Publish(F2, BuildZip(GoodFiles("f2")), 1); Subscribe(F2); Directory.CreateDirectory(Content(F2)); File.WriteAllText(Path.Combine(Content(F2), "users_own.txt"), "mine"); Directory.CreateDirectory(Path.GetDirectoryName(MarkerOf(F2))!); File.WriteAllText(MarkerOf(F2), "{\"source\":\"other\",\"revision\":1}");
                Call(o, "DownloadItem", (long)F2, 1);
                Check(WaitFor(() => Results(F2, 15) == 1) && File.Exists(Path.Combine(Content(F2), "users_own.txt")) && NoLeftovers(), "a folder with a foreign marker is not replaced either");
                Settle();
                // (4) links in the path: nothing is created behind a junction
                var tgt = Path.Combine(work, "jtarget"); Directory.CreateDirectory(tgt);
                var jr = Path.Combine(work, "jroot");
                if (Junction(jr, tgt))
                {
                    SteamUGC.WorkshopRoot = jr; hid++; Publish(hid, BuildZip(GoodFiles("jr")), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                    Check(WaitFor(() => Results(hid, 2) == 1) && Directory.GetFileSystemEntries(tgt).Length == 0, "the root itself is a junction: refused, the target stays empty (no folders created behind it)");
                    Settle();
                    var r2 = Path.Combine(work, "root2"); Directory.CreateDirectory(r2); var t2 = Path.Combine(work, "jtarget2"); Directory.CreateDirectory(t2);
                    Junction(Path.Combine(r2, "Content"), t2); SteamUGC.WorkshopRoot = r2; hid++; Publish(hid, BuildZip(GoodFiles("jc")), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                    Check(WaitFor(() => Results(hid, 2) == 1) && Directory.GetFileSystemEntries(t2).Length == 0 && !Directory.Exists(Path.Combine(r2, "_skynet-dl")) , "<root>\\Content is a junction: refused, nothing created behind it");
                    Settle();
                    // removal: marker present, but Content is a junction -> nothing deleted
                    var vict = Path.Combine(t2, "570", hid.ToString()); Directory.CreateDirectory(vict); File.WriteAllText(Path.Combine(vict, "precious.txt"), "p");
                    Directory.CreateDirectory(Path.Combine(r2, "_skynet-state")); File.WriteAllText(Path.Combine(r2, "_skynet-state", hid + ".json"), "{\"source\":\"skynet\",\"id\":" + hid + ",\"revision\":1}");
                    fake.Items[hid] = Hosted(hid, "u", 1); fake.Items[hid]["ConsumerAppId"] = 570; Subscribe(hid); Call(o, "UnsubscribeItem", (long)hid); SteamUGC.Drain();
                    Check(File.Exists(Path.Combine(vict, "precious.txt")), "unsubscribe with a junction at <root>\\Content deletes nothing");
                    SteamUGC.WorkshopRoot = jr; Subscribe(hid); Call(o, "UnsubscribeItem", (long)hid); SteamUGC.Drain();
                    Check(Directory.Exists(tgt), "unsubscribe with a junction as the root deletes nothing");
                    SteamUGC.WorkshopRoot = root;
                }
                else Check(true, "junction creation unavailable (skipped)");
                // (5) root rules: relative / '..' / 8.3 alias of steamapps\workshop
                var envOld = Environment.GetEnvironmentVariable("SKYNET_WORKSHOP_ROOT"); SteamUGC.WorkshopRoot = null;
                try
                {
                    string R(string v) { Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", v); return SteamUGC.Root() ?? "null"; }
                    var rel1 = R("relative\\dir"); var dots = R(Path.Combine(work, "a", "..", "b")); var drive = R("D:foo"); var slash = R("\\only\\rooted");
                    Check(rel1 == "null" && dots == "null" && drive == "null" && slash == "null", "root rules: relative, '..', drive-relative and rootless paths are refused");
                    var sw = Path.Combine(work, "SteamLibrary3", "steamapps", "workshop", "content"); Directory.CreateDirectory(sw);
                    var shortP = new StringBuilder(300); var okShort = GetShortPathName(Path.Combine(work, "SteamLibrary3", "steamapps"), shortP, 300) > 0 && !shortP.ToString().EndsWith("steamapps", StringComparison.OrdinalIgnoreCase);
                    if (okShort) Check(R(Path.Combine(shortP.ToString(), "workshop", "content")) == "null", "an 8.3 alias (" + Path.GetFileName(shortP.ToString()) + ") of steamapps\\workshop does not evade the refusal");
                    else Check(R(sw) == "null", "steamapps\\workshop refused (8.3 names are off on this volume, alias not testable)");
                }
                finally { Environment.SetEnvironmentVariable("SKYNET_WORKSHOP_ROOT", envOld); SteamUGC.WorkshopRoot = root; }
                // (6) one DownloadItemResult over a subscribe -> install cycle with a hot 100 ms poll
                SteamUGC.AutoStartOnSubscribe = true; hid++; var D6 = hid; Publish(D6, BuildZip(GoodFiles("d6")), 1);
                Call(o, "SubscribeItem", (long)D6); SteamUGC.Drain();
                var until = Environment.TickCount + 2500; while (Environment.TickCount < until) { Call(o, "DownloadItem", (long)D6, 1); St(D6); Call(o, "GetItemInstallInfo", (long)D6, (long)sizeBuf, (long)folderBuf, 512, (long)stampBuf); Thread.Sleep(100); }
                Check(St(D6) == 5 && Results(D6, 1) == 1 && cbs.Count(p => p.Id == 3406 && BitConverter.ToUInt64(p.Data, 8) == D6) == 1 && Installed(D6) == 1, "subscribe -> install with a 100 ms poll: exactly one DownloadItemResult and one ItemInstalled");
                SteamUGC.AutoStartOnSubscribe = false; Settle();
                // (9) disk full while streaming: result 27, no retry
                hid++; var D9 = hid; Publish(D9, BuildZip(GoodFiles("d9")), 1); Subscribe(D9); var r9 = srv.PackageRequests;
                Srv.DownloadFault = pos => { if (pos > 1000) throw new IOException("disk full", unchecked((int)0x80070070)); };
                Call(o, "DownloadItem", (long)D9, 1);
                Check(WaitFor(() => Results(D9, 27) == 1) && srv.PackageRequests - r9 == 1 && St(D9) == 9 && NoParts(), "disk full while streaming: DiskFull (27), one request, part removed");
                Srv.DownloadFault = null; Settle();
                // (10) stale .part / .tmp- / .old- of an earlier run are swept when the next job starts
                Directory.CreateDirectory(Path.Combine(root, "_skynet-dl")); File.WriteAllText(Path.Combine(root, "_skynet-dl", "424242.part"), "stale");
                Directory.CreateDirectory(Path.Combine(root, "Content", "570", ".tmp-deadbeef")); File.WriteAllText(Path.Combine(root, "Content", "570", ".tmp-deadbeef", "x.lua"), "x"); Directory.CreateDirectory(Path.Combine(root, "Content", "570", ".old-cafebabe"));
                hid++; Publish(hid, BuildZip(GoodFiles("sweep")), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => St(hid) == 5) && !File.Exists(Path.Combine(root, "_skynet-dl", "424242.part")) && NoLeftovers() && NoParts(), "stale .part, .tmp- and .old- of an earlier run are removed by the next job");
                Settle();
                // the sweep removes only the exact names the code creates
                var cdir = Path.Combine(root, "Content", "570"); var ddir = Path.Combine(root, "_skynet-dl");
                string[] keepDirs = { ".tmp-userfolder", ".old-mine", ".tmp-", ".tmp-FEEDF00D", ".old-cafebabe0", ".tmp-cafebab" }; string[] keepParts = { "my.part", "x1234.part", ".part", "1234.part.bak", "5678.PART" };
                string[] goneDirs = { ".tmp-deadbeef", ".old-0123abcd" };
                foreach (var d in keepDirs.Concat(goneDirs)) { Directory.CreateDirectory(Path.Combine(cdir, d)); File.WriteAllText(Path.Combine(cdir, d, "u.txt"), "u"); }
                foreach (var f in keepParts.Concat(new[] { "1234.part", "99.part" })) File.WriteAllText(Path.Combine(ddir, f), "p");
                hid++; Publish(hid, BuildZip(GoodFiles("sweep2")), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1); WaitFor(() => St(hid) == 5); Settle();
                Check(keepDirs.All(d => File.Exists(Path.Combine(cdir, d, "u.txt"))) && keepParts.All(f => File.Exists(Path.Combine(ddir, f))), "the sweep leaves look-alike names alone (.tmp-userfolder, .old-mine, .tmp-, my.part, 1234.part.bak, ...)");
                Check(goneDirs.All(d => !Directory.Exists(Path.Combine(cdir, d))) && !File.Exists(Path.Combine(ddir, "1234.part")) && !File.Exists(Path.Combine(ddir, "99.part")), "the sweep removes exactly .tmp-/.old- + 8 hex and <digits>.part");
                foreach (var d in keepDirs) Directory.Delete(Path.Combine(cdir, d), true); foreach (var f in keepParts) File.Delete(Path.Combine(ddir, f));
                // a marker that names another id must not make a user's folder look installed
                hid++; var M2 = hid; Publish(M2, BuildZip(GoodFiles("m2")), 1); Subscribe(M2); Directory.CreateDirectory(Content(M2)); File.WriteAllText(Path.Combine(Content(M2), "users_own.txt"), "mine");
                File.WriteAllText(MarkerOf(M2), "{\"source\":\"skynet\",\"id\":" + (M2 + 1) + ",\"revision\":1}");
                Check(St(M2) == 9 && Call(o, "GetItemInstallInfo", (long)M2, (long)sizeBuf, (long)folderBuf, 512, (long)stampBuf) == 0, "a marker naming another id: not installed (9), no install info");
                Call(o, "DownloadItem", (long)M2, 1);
                Check(WaitFor(() => Results(M2, 15) == 1) && St(M2) == 9 && File.Exists(Path.Combine(Content(M2), "users_own.txt")), "and the install is refused, the state stays 9");
                File.WriteAllText(MarkerOf(M2), "{\"source\":\"skynet\",\"appId\":480,\"revision\":1}"); SteamUGC.InvalidateMarker(M2);
                Check(St(M2) == 9, "a marker naming another app: not installed");
                Settle();
                // (12) more entries than the limit: refused from the end-of-central-directory count
                hid++; Publish(hid, BuildZip(Enumerable.Range(0, 5200).Select(i => ZE("f" + i + ".txt", "x"))), 1); Subscribe(hid); Call(o, "DownloadItem", (long)hid, 1);
                Check(WaitFor(() => Results(hid, 2) == 1) && !Directory.Exists(Content(hid)) && NoLeftovers(), "5200 entries: refused (limit 5000) before the archive is opened");
                Settle();
            }

            // ---- I: Subscribe starts the download by itself ----
            {
                SteamUGC.AutoStartOnSubscribe = true; SteamApps.GameDir = oldGame;
                var files = GoodFiles("auto"); hid++; var Q = hid; Publish(Q, BuildZip(files), 1);
                var cs = (ulong)Call(o, "SubscribeItem", (long)Q); SteamUGC.Drain();
                Check(WaitFor(() => St(Q) == 5) && SameTree(Content(Q), files), "SubscribeItem of a hosted item starts the download and installs it");
                SteamUGC.AutoStartOnSubscribe = false;
            }

            // ---- J: subscribed hosted items start their download by themselves (session snapshot, list=subscribed query, GetNumSubscribedItems) ----
            {
                SteamUGC.AutoStartOnSubscribe = false;
                void ListQ() { var hq = Call(o, "CreateQueryUserUGCRequest", 0, 6, 0, 0, 570, 570, 1); Send(o, hq); Call(o, "ReleaseQueryUGCRequest", hq); }
                int ItemGets(ulong id) { lock (fake.Log) return fake.Log.Count(x => x == "GET api/workshop/items/" + id); }
                void Mark(ulong id) { if (!fake.Subscribed.Contains(id)) fake.Subscribed.Add(id); }
                // J1: subscribed in an earlier session, not installed: the list query starts exactly one job; repeated queries and polls add none
                hid++; var J1 = hid; var filesJ1 = GoodFiles("j1"); Publish(J1, BuildZip(filesJ1), 1); Mark(J1);
                var req0 = srv.PackageRequests;
                Subscribe(J1); Thread.Sleep(300);
                Check(srv.PackageRequests == req0 && St(J1) == 9, "J1: with the automatic start off nothing downloads");
                SteamUGC.AutoStartSubscribed = true;
                ListQ();
                Check(WaitFor(() => St(J1) == 5) && SameTree(Content(J1), filesJ1) && srv.PackageRequests == req0 + 1, "J1: subscribed + not installed: the list query starts one download and installs it (" + (srv.PackageRequests - req0) + " package request)");
                for (var i = 0; i < 6; i++) { ListQ(); Call(o, "GetNumSubscribedItems", 0); }
                Thread.Sleep(300);
                Check(srv.PackageRequests == req0 + 1 && ItemGets(J1) == 1 && Results(J1, 1) == 1 && Installed(J1) == 1, "J1: repeated list queries and polls: still one job, one result, one ItemInstalled");
                // J2: installed and current: no job, no server call, no result posted
                var jreq = srv.PackageRequests; var jget = ItemGets(J1); Subscribe(J1); Thread.Sleep(300); ListQ(); Thread.Sleep(300);
                Check(srv.PackageRequests == jreq && ItemGets(J1) == jget && Results(J1, 1) == 1 && St(J1) == 5, "J2: installed at the current revision: no job, no request, no second DownloadItemResult");
                // J3: outdated (the server has revision 2): one re-download
                var filesJ3 = GoodFiles("j3"); Publish(J1, BuildZip(filesJ3), 2);
                ListQ();
                Check(WaitFor(() => SameTree(Content(J1), filesJ3) && St(J1) == 5) && srv.PackageRequests == jreq + 1 && File.ReadAllText(MarkerOf(J1)).Contains("\"revision\":2"), "J3: outdated: one re-download to revision 2 (" + (srv.PackageRequests - jreq) + " request)");
                for (var i = 0; i < 4; i++) ListQ();
                Thread.Sleep(300);
                Check(srv.PackageRequests == jreq + 1 && Results(J1, 1) == 2, "J3: further queries at the same revision start nothing");
                Settle();
                // J4: a failing download is attempted once automatically; the backoff and the once-per-revision rule keep the server quiet
                SteamUGC.RetryMinMs = 60000;
                hid++; var J4 = hid; Publish(J4, BuildZip(GoodFiles("j4")), 1); Mark(J4); Subscribe(J4, J1); srv.StatusOverride = 500; var r4 = srv.PackageRequests;
                ListQ();
                Check(WaitFor(() => Results(J4, 2) >= 1) && srv.PackageRequests > r4, "J4: the failing package makes one automatic attempt and a failure result");
                var after4 = srv.PackageRequests;
                for (var i = 0; i < 6; i++) { ListQ(); Call(o, "DownloadItem", (long)J4, 1); Call(o, "GetNumSubscribedItems", 0); }
                Thread.Sleep(400);
                Check(srv.PackageRequests == after4 && St(J4) == 9, "J4: queries, polls and DownloadItem inside the backoff do not hit the server again (" + (srv.PackageRequests - after4) + " extra)");
                srv.StatusOverride = 0; SteamUGC.RetryMinMs = 0; Settle();
                // J5: not hosted / not ours: nothing starts
                hid++; var J5 = hid; var plain = Mk(J5, "plain"); plain["ConsumerAppId"] = 570; plain["CreatorAppId"] = 570; fake.Items[J5] = plain; fake.Order.Add(J5); Mark(J5);
                var g5 = ItemGets(J5); var r5 = srv.PackageRequests; Subscribe(J5); ListQ(); Call(o, "GetNumSubscribedItems", 0); Thread.Sleep(400);
                Check(srv.PackageRequests == r5 && ItemGets(J5) == g5 && St(J5) != 5, "J5: a non-hosted subscription starts no download");
                // J6: GetNumSubscribedItems / GetSubscribedItems alone also start a missing item, off the calling thread
                hid++; var J6 = hid; var filesJ6 = GoodFiles("j6"); Publish(J6, BuildZip(filesJ6), 1); SteamUGC.AutoStartSubscribed = false; Subscribe(J6); Thread.Sleep(100);
                SteamUGC.AutoStartSubscribed = true; var sw6 = System.Diagnostics.Stopwatch.StartNew(); var n6 = Call(o, "GetNumSubscribedItems", 0); sw6.Stop();
                Check(n6 == 1 && sw6.ElapsedMilliseconds < 200, "J6: GetNumSubscribedItems returns at once (" + sw6.ElapsedMilliseconds + " ms)");
                Check(WaitFor(() => St(J6) == 5) && SameTree(Content(J6), filesJ6), "J6: GetNumSubscribedItems started the missing download");
                SteamUGC.AutoStartSubscribed = false; Settle();
            }
        }
        catch (Exception ex) { Check(false, "download checks crashed: " + ex); }
        finally
        {
            try { SteamUGC.CancelAllDownloads(); SteamUGC.WaitDownloads(5000); } catch { }
            srv?.Dispose();
            SteamUGC.Server = (m, p, b) => null; SteamUGC.WorkshopRoot = null; SteamUGC.AutoStartOnSubscribe = oldAuto; SteamUGC.AutoStartSubscribed = oldAutoSub; SteamUGC.PackageLimits = oldLim; SteamUGC.MarkerTtlMs = 2000;
            SteamUGC.RetryMinMs = 5000; SteamUGC.MaxAttempts = 4; SteamUGC.CooldownMs = 60000; SteamUGC.TransferTries = 3; SteamUGC.TransferRetryMs = 1000; SteamUGC.TransferTimeoutMs = 20000;
            SteamApps.GameDir = oldGame; Srv.C = oldC; Srv.Token = oldTok; Srv.HasSession = oldHas; Srv.SelfId = oldSelf;
            SteamUGC.ResetDownloadState();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint cch);

    private static IntPtr MakeIds(ulong id) { var b = Buf(8, 0); Marshal.WriteInt64(b, 0, (long)id); return b; }

    private static bool Junction(string link, string target)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
            if (p == null) return false; if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } return false; }
            return Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }
}
