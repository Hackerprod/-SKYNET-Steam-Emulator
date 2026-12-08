using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

/// <summary>
/// `SKYNET Steam Client.exe --verify-launcher-updates [--out file]`: self-check of the read-only update check. Fixture folders under the temp
/// directory and a fake HTTP server in this process; no real game, no real server, no Steam. Nothing outside the temp folder is touched.
/// </summary>
internal static partial class UpdateSelfCheck
{
    private static int _n, _bad;
    private static TextWriter _out = Console.Out;

    internal static void Check(bool ok, string what) { _n++; if (!ok) _bad++; _out.WriteLine((ok ? "updates ok: " : "updates FAIL: ") + what); _out.Flush(); }

    private sealed class Entry
    {
        public Entry(string path, byte[] data) { Path = path; Data = data; }
        public string Path { get; }
        public byte[] Data { get; }
    }

    private sealed class Fake : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Thread _thread;
        public string BaseUrl { get; }
        public int InfoStatus = 200, ManifestStatus = 200;
        public bool IndexStale;
        public string InfoState = "ready", ManifestId = "m1", ManifestIdInPayload = "", RetryAfter = "";
        public uint Version = 7007;
        public byte[] ManifestJson = new byte[0];
        public int InfoHits, ManifestHits, OtherHits, SlowMs;
        public volatile bool Mute;
        public ulong BuildId = 1;
        public Dictionary<string, object>? SteamInfo;
        // file endpoint
        public Dictionary<string, byte[]> Files = new();
        public int FileHits, FileStatus, FileStatusTimes, FlipTimes, DripMs;
        public long CutAfter, BytesServed;      // CutAfter: abort the connection once after that many body bytes (0 = never)
        public string FileMode = "normal";       // normal | mute | noresponse
        public Action<string>? OnFile;
        public Action? OnInfo;
        public string RangeServed = "";
        public readonly List<(string Path, long Start, long End)> Ranges = new();
        public readonly ManualResetEventSlim Unmute = new(false);
        public readonly List<string> Methods = new();
        public readonly List<string> Auth = new();
        private volatile bool _stop;

        public Fake()
        {
            var port = FreePort();
            BaseUrl = "http://127.0.0.1:" + port + "/";
            _listener.Prefixes.Add(BaseUrl);
            _listener.Start();
            _thread = new Thread(Loop) { IsBackground = true };
            _thread.Start();
        }

        private static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        private void Loop()
        {
            while (!_stop)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); } catch { return; }
                try { Handle(ctx); } catch { try { ctx.Response.Abort(); } catch { } }
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            lock (Methods) { Methods.Add(ctx.Request.HttpMethod); Auth.Add(ctx.Request.Headers["Authorization"] ?? ""); }
            if (SlowMs > 0) Thread.Sleep(SlowMs);
            var path = ctx.Request.Url!.AbsolutePath;
            var res = ctx.Response;
            if (path.EndsWith("/info"))
            {
                InfoHits++;
                OnInfo?.Invoke();
                if (InfoStatus != 200) { res.StatusCode = InfoStatus; if (RetryAfter.Length > 0) res.Headers["Retry-After"] = RetryAfter; res.Close(); return; }
                var body = new Dictionary<string, object> { ["appId"] = 570, ["state"] = InfoState, ["manifestId"] = IndexStale ? "" : InfoState == "ready" || InfoState == "indexing" || InfoState == "refreshing" ? ManifestId : "", ["clientVersion"] = Version, ["buildId"] = BuildId.ToString(), ["totalBytes"] = 1, ["fileCount"] = 1, ["message"] = "" };
                if (IndexStale) body["indexStale"] = true;
                if (SteamInfo != null) body["steam"] = SteamInfo;
                var json = JsonSerializer.Serialize(body);
                Send(res, 200, Encoding.UTF8.GetBytes(json), false);
            }
            else if (path.Contains("/manifest/"))
            {
                ManifestHits++;
                if (ManifestStatus != 200) { res.StatusCode = ManifestStatus; res.Close(); return; }
                if (Mute)
                {
                    // headers and a few bytes of a large body, then silence until released
                    res.StatusCode = 200; res.ContentLength64 = 1 << 20;
                    res.OutputStream.Write(new byte[10], 0, 10); res.OutputStream.Flush();
                    Unmute.Wait(30000);
                    try { res.Abort(); } catch { }
                    return;
                }
                Send(res, 200, ManifestJson, true);
            }
            else if (path.EndsWith("/file")) { FileHits++; ServeFile(ctx); }
            else { OtherHits++; res.StatusCode = 404; res.Close(); }
        }

        private void ServeFile(HttpListenerContext ctx)
        {
            var res = ctx.Response;
            var query = new Dictionary<string, string>();
            foreach (var pair in ctx.Request.Url!.Query.TrimStart('?').Split('&'))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0) query[pair.Substring(0, eq)] = Uri.UnescapeDataString(pair.Substring(eq + 1));
            }
            var rel = query.TryGetValue("path", out var qp) ? qp : "";
            OnFile?.Invoke(rel);
            if (FileStatusTimes > 0) { FileStatusTimes--; res.StatusCode = FileStatus; if (RangeServed.Length > 0) res.Headers["X-Content-Manifest"] = RangeServed; res.Close(); return; }
            if (FileMode == "noresponse") { Unmute.Wait(30000); try { res.Abort(); } catch { } return; }
            if ((query.TryGetValue("manifest", out var qm) ? qm : "") != ManifestId) { res.StatusCode = 410; res.Close(); return; }
            if (!Files.TryGetValue(rel, out var data)) { res.StatusCode = 404; res.Close(); return; }
            var spec = (ctx.Request.Headers["Range"] ?? "").Replace("bytes=", "").Split('-');
            var a = long.Parse(spec[0]); var b = Math.Min(long.Parse(spec[1]), data.Length - 1);
            lock (Ranges) Ranges.Add((rel, a, b));
            var len = (int)(b - a + 1);
            res.StatusCode = 206;
            res.ContentLength64 = len;
            res.Headers["Content-Range"] = "bytes " + a + "-" + b + "/" + data.Length;
            res.ContentType = "application/octet-stream";
            if (FileMode == "mute") { res.OutputStream.Write(new byte[1], 0, 1); res.OutputStream.Flush(); Unmute.Wait(30000); try { res.Abort(); } catch { } return; }
            var body = new byte[len];
            Buffer.BlockCopy(data, (int)a, body, 0, len);
            if (FlipTimes > 0 && len > 0) { FlipTimes--; body[len / 2] ^= 0x5A; }
            var block = DripMs > 0 ? 1024 : 65536;
            for (var off = 0; off < len; off += block)
            {
                var n = Math.Min(block, len - off);
                if (CutAfter > 0 && BytesServed + n >= CutAfter)
                {
                    var part = (int)Math.Max(0, CutAfter - BytesServed);
                    if (part > 0) res.OutputStream.Write(body, off, part);
                    res.OutputStream.Flush();
                    BytesServed += part; CutAfter = 0;
                    res.Abort();
                    return;
                }
                res.OutputStream.Write(body, off, n);
                BytesServed += n;
                if (DripMs > 0) { res.OutputStream.Flush(); Thread.Sleep(DripMs); }
            }
            res.Close();
        }

        private static void Send(HttpListenerResponse res, int code, byte[] body, bool gzip)
        {
            res.StatusCode = code;
            res.ContentType = "application/json";
            if (gzip)
            {
                using var ms = new MemoryStream();
                using (var z = new GZipStream(ms, CompressionMode.Compress, true)) z.Write(body, 0, body.Length);
                body = ms.ToArray();
                res.Headers["Content-Encoding"] = "gzip";
            }
            res.ContentLength64 = body.Length;
            res.OutputStream.Write(body, 0, body.Length);
            res.Close();
        }

        public void Dispose() { _stop = true; Unmute.Set(); try { _listener.Close(); } catch { } }
    }

    public static int Run(string[] args)
    {
        if (Array.IndexOf(args, "--apply-child") >= 0) return ApplyChild(args);
        string? outFile = null, shots = null;
        for (var i = 0; i < args.Length - 1; i++) { if (args[i] == "--out") outFile = args[i + 1]; if (args[i] == "--shots") shots = args[i + 1]; }
        _out = outFile != null ? new StreamWriter(outFile, false, new UTF8Encoding(false)) { AutoFlush = true } : new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var work = Path.Combine(Path.GetTempPath(), "skynet-launcher-updates-" + System.Diagnostics.Process.GetCurrentProcess().Id);
        try
        {
            Directory.CreateDirectory(work);
            Task.Run(() => All(work)).GetAwaiter().GetResult();
        }
        catch (Exception ex) { Check(false, "the check itself threw: " + ex); }
        finally { try { Directory.Delete(work, true); } catch { } }
        if (shots != null)
        {
            try { UpdateSelfCheckShots.Render(shots); Check(true, "visual: the window was rendered to " + shots); }
            catch (Exception ex) { Check(false, "visual: rendering failed: " + ex); }
        }
        try { UpdateSelfCheckShots.CheckSection(); } catch (Exception ex) { Check(false, "section: " + ex.Message); }
        _out.WriteLine("updates: " + _n + " checks, " + _bad + " problems");
        _out.Flush();
        return _bad == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- fixtures

    private static byte[] Noise(int length, int seed)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static string SteamInf(uint v) => "ClientVersion=" + v + "\r\nServerVersion=" + v + "\r\nPatchVersion=7.0\r\n";

    private static List<Entry> Build(uint version) => new()
    {
        new Entry("game/dota/steam.inf", Encoding.ASCII.GetBytes(SteamInf(version))),
        new Entry("game/bin/win64/dota2.exe", Noise(1000, 1)),
        new Entry("game/dota/pak01_dir.vpk", Noise(2 * 1024 * 1024 + 4321, 2)),
        new Entry("game/dota/maps/dota.vpk", Noise(1024 * 1024, 3)),
        new Entry("readme.txt", new byte[0]),
        new Entry("sub dir/caf\u00e9.txt", Noise(50, 4)),
    };

    private static void Write(string root, IEnumerable<Entry> entries)
    {
        foreach (var e in entries)
        {
            var full = Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, e.Data);
        }
    }

    private static byte[] ManifestOf(IEnumerable<Entry> entries, uint version, string id, bool v1 = true)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("v", v1 ? 1 : 2);
            w.WriteNumber("appId", 570);
            w.WriteString("buildId", "1");
            w.WriteNumber("clientVersion", version);
            w.WriteString("manifestId", id);
            w.WriteNumber("chunkSize", ContentHasher.ChunkSize);
            w.WriteStartArray("files");
            foreach (var e in entries)
            {
                byte[] chunks;
                using (var s = new MemoryStream(e.Data)) chunks = ContentHasher.HashChunks(s, e.Data.Length, null!, null!);
                w.WriteStartObject();
                w.WriteString("p", e.Path);
                w.WriteNumber("s", e.Data.Length);
                w.WriteNumber("m", 0);
                w.WriteNumber("f", 0);
                w.WriteString("h", ContentHasher.Hex(ContentHasher.FileHash(chunks)));
                w.WriteString("c", Convert.ToBase64String(chunks));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static string Snapshot(string root)
    {
        var sb = new StringBuilder();
        foreach (var f in Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
        {
            var fi = new FileInfo(f);
            sb.Append(f).Append('|').Append(fi.Attributes.HasFlag(FileAttributes.Directory) ? "d" : fi.Length.ToString()).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The folder without the launcher's own record folder.</summary>
    private static string SnapshotGame(string root) => SnapshotGame2(Snapshot(root));

    private static string SnapshotGame2(string snap) => string.Concat(snap.Split('\n').Where(l => l.Length > 0 && !l.Contains(".skynet-update")).Select(l => l + "\n"));

    private static Task<string?> Tok(CancellationToken ct) => Task.FromResult<string?>("tok-1");

    private static Task<UpdateStatus> Run(Fake f, string exe, bool full = false, uint app = 570, Func<CancellationToken, Task<string?>>? token = null, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        UpdateChecker.ForgetCache();
        return UpdateChecker.CheckAsync(new UpdateCheckRequest { ExePath = exe, AppId = app, BaseUrl = f.BaseUrl, FullCheck = full }, token ?? Tok, progress, ct);
    }

    // ---------------------------------------------------------------- checks

    private static async Task All(string work)
    {
        var entries = Build(7007);
        var root = Path.Combine(work, "lib", "dota 2 beta");
        Write(root, entries);
        var exe = Path.Combine(root, "game", "bin", "win64", "dota2.exe");
        var before = Snapshot(root);

        using var fake = new Fake();
        fake.ManifestJson = ManifestOf(entries, 7007, "m1");

        // the layout
        Check(UpdateLayout.FindRoot(exe) == root, "layout: the root is found by going up from the exe to the folder holding game\\dota\\steam.inf");
        Check(UpdateLayout.FindRoot(Path.Combine(root, "game", "bin", "win64", "x", "y", "z", "q", "r", "dota2.exe")) == null, "layout: too far below the root is not found");
        Check(UpdateLayout.ReadClientVersion(root) == 7007, "layout: ClientVersion is read from steam.inf");
        Check(!UpdateLayout.IsSteamManaged(root, 570), "layout: no appmanifest above the root means not managed by Steam");

        // up to date (sizes, then contents)
        var s = await Run(fake, exe);
        Check(s.State == UpdateState.UpToDate && !s.Verified && s.LocalVersion == 7007 && s.ServerVersion == 7007 && s.ChangedFiles == 0, "check: sizes and version equal => up to date, marked as not content-verified");
        var progressCalls = 0;
        s = await Run(fake, exe, full: true, progress: (a, b) => progressCalls++);
        Check(s.State == UpdateState.UpToDate && s.Verified && progressCalls > 0, "full check: every chunk matches => up to date and verified, with progress");
        Check(fake.Methods.All(m => m == "GET") && fake.Auth.All(a => a == "Bearer tok-1") && fake.OtherHits == 0, "client: only GET requests, always with the Bearer token, only info and manifest");
        Check(SnapshotGame(root) == SnapshotGame2(before) && Directory.GetFiles(Path.Combine(root, ".skynet-update"), "*", SearchOption.AllDirectories).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { "files.json", "lock", "observed.json" }) && !File.Exists(Path.Combine(root, ".skynet-update", "install.json")),
            "read-only: after the checks the game files are bit-for-bit unchanged; the one full check that found nothing wrong saved files.json (and its lock), no install header");

        // differences
        var changed = Build(7007);
        File.Delete(Path.Combine(root, "readme.txt"));                       // keep readme present at server: size 0 -> missing locally
        File.Delete(Path.Combine(root, "game", "dota", "maps", "dota.vpk")); // missing, 1 MiB
        File.AppendAllText(Path.Combine(root, "sub dir", "caf\u00e9.txt"), "x");  // size differs, 50 bytes at server
        var flip = Path.Combine(root, "game", "dota", "pak01_dir.vpk");      // same size, content differs in chunk 1 only
        var bytes = File.ReadAllBytes(flip); bytes[1024 * 1024 + 7] ^= 0xFF; File.WriteAllBytes(flip, bytes);
        File.WriteAllText(Path.Combine(root, "extra.txt"), "mine");           // extra file the server does not know
        var hashed = Snapshot(root);
        s = await Run(fake, exe);
        Check(s.State == UpdateState.UpdateAvailable && !s.Verified && s.MissingFiles == 2 && s.ChangedFiles == 3 && s.DownloadBytes == 1024 * 1024 + 50, "check by size: 2 missing + 1 size change counted, same-size content change not seen, extra file ignored");
        s = await Run(fake, exe, full: true);
        var pakSize = 2 * 1024 * 1024 + 4321;
        Check(s.State == UpdateState.UpdateAvailable && s.Verified && s.ChangedFiles == 4 && s.DownloadBytes == 1024 * 1024 + 50 + 1024 * 1024, "full check: the same-size file with one changed chunk is found and costs one chunk (" + pakSize + " byte file)");
        Check(Snapshot(root) == hashed, "read-only: the folder with differences is unchanged by the checks");
        Write(root, entries.Where(e => e.Path == "readme.txt" || e.Path.EndsWith("dota.vpk") || e.Path.Contains("caf")).ToList());
        File.WriteAllBytes(flip, entries.First(e => e.Path.EndsWith("pak01_dir.vpk")).Data);
        File.Delete(Path.Combine(root, "extra.txt"));

        // the server is ahead of a folder whose sizes all match
        fake.Version = 7010; fake.ManifestJson = ManifestOf(entries, 7010, "m1");
        s = await Run(fake, exe);
        Check(s.State == UpdateState.UpdateAvailable && s.ChangedFiles == 0 && s.Behind && s.Headline.Contains("7007") && s.Headline.Contains("7010"), "version: server build is newer and sizes match => update available with both versions shown, asks for a full check");
        Directory.CreateDirectory(Path.Combine(root, ".skynet-update"));
        File.WriteAllText(Path.Combine(root, ".skynet-update", "install.json"), "{\"manifestId\":\"m1\"}");
        s = await Run(fake, exe);
        Check(s.State == UpdateState.UpToDate, "record: the local record naming the server's manifest settles the version difference");
        Directory.Delete(Path.Combine(root, ".skynet-update"), true);
        fake.Version = 7007; fake.ManifestJson = ManifestOf(entries, 7007, "m1");

        // server answers
        fake.InfoStatus = 503; Check((await Run(fake, exe)).State == UpdateState.ServerUpdating, "server: 503 on info => the server is updating"); fake.InfoStatus = 200;
        fake.InfoState = "refreshing"; Check((await Run(fake, exe)).State == UpdateState.ServerUpdating, "server: state refreshing => the server is updating"); fake.InfoState = "ready";
        // the server's index is older than its installed game: never "up to date", never an update on offer, a plain message; also when an older server only says refreshing
        fake.InfoState = "refreshing"; fake.IndexStale = true; var preparing = await Run(fake, exe, full: true);
        Check(preparing.State == UpdateState.ServerUpdating && preparing.IndexStale && preparing.Headline.Contains("preparing the update for the new build") && !preparing.Headline.Contains("Up to date") && !UpdateGate.CanUpdate(preparing, out _),
            "server: indexStale (state refreshing, no manifest id) => 'preparing the update for the new build', no update on offer, not up to date, also on a full check");
        fake.InfoState = "ready"; var readyStale = await Run(fake, exe);
        Check(readyStale.State == UpdateState.ServerUpdating && readyStale.IndexStale && !UpdateGate.CanUpdate(readyStale, out _), "server: indexStale wins even if the state says ready");
        fake.IndexStale = false; fake.InfoState = "refreshing"; var oldRefreshing = await Run(fake, exe);
        Check(oldRefreshing.State == UpdateState.ServerUpdating && !oldRefreshing.IndexStale && oldRefreshing.Headline.Contains("The server is updating the game"), "server: a plain 'refreshing' keeps the old wording");
        fake.InfoState = "ready";
        Check((await Run(fake, exe)).State == UpdateState.UpToDate, "server: once the flag is gone the same copy reads up to date again");
        fake.ManifestStatus = 503; Check((await Run(fake, exe)).State == UpdateState.ServerUpdating, "server: 503 on the manifest => the server is updating"); fake.ManifestStatus = 200;
        fake.ManifestStatus = 409; Check((await Run(fake, exe)).State == UpdateState.ServerUpdating, "server: 409 on the manifest => the server is updating"); fake.ManifestStatus = 200;
        fake.ManifestStatus = 410; Check((await Run(fake, exe)).State == UpdateState.ServerUpdating, "server: 410 (the manifest changed) => the server is updating"); fake.ManifestStatus = 200;
        fake.InfoState = "unavailable"; Check((await Run(fake, exe)).State == UpdateState.NoIndex, "server: no index yet => says so"); fake.InfoState = "ready";
        fake.InfoStatus = 404; Check((await Run(fake, exe)).State == UpdateState.NoIndex, "server: 404 (game not set up) => no index"); fake.InfoStatus = 200;
        fake.InfoStatus = 401; Check((await Run(fake, exe)).State == UpdateState.NotSignedIn, "server: 401 => sign in"); fake.InfoStatus = 200;
        fake.InfoStatus = 403; Check((await Run(fake, exe)).State == UpdateState.Error, "server: 403 => error"); fake.InfoStatus = 200;
        fake.InfoStatus = 429; Check((await Run(fake, exe)).State == UpdateState.Error, "server: 429 => error, wait"); fake.InfoStatus = 200;
        fake.InfoStatus = 500; Check((await Run(fake, exe)).State == UpdateState.Error, "server: 500 => error"); fake.InfoStatus = 200;
        var hitsNoTok = fake.InfoHits;
        Check((await Run(fake, exe, token: ct => Task.FromResult<string?>(null))).State == UpdateState.NotSignedIn && fake.InfoHits == hitsNoTok, "session: no token => sign in, no request sent");
        fake.ManifestId = "other"; Check((await Run(fake, exe)).State == UpdateState.ServerUpdating, "server: the manifest carries another id than info announced => treated as changing"); fake.ManifestId = "m1";
        using (var dead = new Fake()) { var url = dead.BaseUrl; dead.Dispose(); UpdateChecker.ForgetCache(); var r = await UpdateChecker.CheckAsync(new UpdateCheckRequest { ExePath = exe, AppId = 570, BaseUrl = url }, Tok, null, default); Check(r.State == UpdateState.NoNetwork, "network: nothing listening => cannot reach the server"); }

        // manifest caching
        var hits = fake.ManifestHits;
        UpdateChecker.ForgetCache();
        await UpdateChecker.CheckAsync(new UpdateCheckRequest { ExePath = exe, AppId = 570, BaseUrl = fake.BaseUrl }, Tok, null, default);
        await UpdateChecker.CheckAsync(new UpdateCheckRequest { ExePath = exe, AppId = 570, BaseUrl = fake.BaseUrl }, Tok, null, default);
        Check(fake.ManifestHits == hits + 1, "cache: a second check of the same manifest id does not download it again");

        // hostile manifests
        var hostile = new[] { "../evil.txt", "a/../../evil.txt", "/abs.txt", "C:/x.txt", "a\\b.txt", "a//b.txt", "CON", "a/aux.txt", "tr.", "x:stream", "q?.txt" };
        var allRejected = true;
        foreach (var name in hostile)
        {
            var list = new List<Entry> { new Entry("ok.txt", new byte[3]), new Entry(name, new byte[3]) };
            allRejected &= !ClientManifest.TryParse(ManifestOf(list, 7007, "mx"), out _, out _);
        }
        Check(allRejected, "manifest: " + hostile.Length + " hostile names (traversal, absolute, drive, stream, device, separators) are all rejected by the parser");
        fake.ManifestJson = ManifestOf(new[] { new Entry("ok.txt", new byte[3]), new Entry("../evil.txt", new byte[3]) }, 7007, "m1");
        s = await Run(fake, exe);
        Check(s.State == UpdateState.Error && s.Headline.Contains("invalid or repeated path"), "manifest: a traversal name makes the whole check an error");
        Check(!File.Exists(Path.Combine(root, "..", "evil.txt")) && !File.Exists(Path.Combine(root, "evil.txt")) && !Directory.Exists(Path.Combine(root, ".skynet-update")), "manifest: nothing was created for the hostile name");
        Check(!ClientManifest.TryParse(ManifestOf(new[] { new Entry("A.txt", new byte[1]), new Entry("a.TXT", new byte[1]) }, 7007, "m"), out _, out _), "manifest: two paths equal ignoring case are rejected");
        Check(!ClientManifest.TryParse(ManifestOf(new Entry[0], 7007, "m", v1: false), out _, out _) && !ClientManifest.TryParse(Encoding.UTF8.GetBytes("not json"), out _, out _), "manifest: an unknown version and garbage are rejected");
        fake.ManifestJson = ManifestOf(entries, 7007, "m1");

        // cancellation of the full check
        var bigRoot = Path.Combine(work, "big");
        var bigEntries = new List<Entry> { new Entry("game/dota/steam.inf", Encoding.ASCII.GetBytes(SteamInf(7007))), new Entry("game/bin/win64/dota2.exe", Noise(10, 9)), new Entry("game/dota/big.vpk", Noise(24 * 1024 * 1024, 5)) };
        Write(bigRoot, bigEntries);
        fake.ManifestJson = ManifestOf(bigEntries, 7007, "m1");
        using (var cts = new CancellationTokenSource())
        {
            long seen = 0;
            var cancelled = false;
            try { await Run(fake, Path.Combine(bigRoot, "game", "bin", "win64", "dota2.exe"), full: true, progress: (a, b) => { seen = a; cts.Cancel(); }, ct: cts.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && seen < 24L * 1024 * 1024, "full check: cancelling stops it early (" + seen / (1024 * 1024) + " MiB read of 24)");
        }
        using (var cts = new CancellationTokenSource())
        {
            fake.SlowMs = 3000;
            cts.CancelAfter(200);
            var cancelled = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { await Run(fake, exe, ct: cts.Token); } catch (OperationCanceledException) { cancelled = true; }
            fake.SlowMs = 0;
            Check(cancelled && sw.ElapsedMilliseconds < 2500, "request: cancelling while the server is slow returns at once");
        }
        Check(UpdateClient.InfoTimeoutSeconds <= 30 && UpdateClient.ManifestTimeoutSeconds == 60, "client: per-request deadlines are 15 s for info and 60 s for the manifest");

        // a server that sends headers and then goes silent
        fake.Mute = true;
        using (var cts = new CancellationTokenSource())
        {
            cts.CancelAfter(3000);
            var cancelled = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { await Run(fake, exe, ct: cts.Token); } catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && sw.ElapsedMilliseconds < 5000, "mute server: cancelling at 3 s ends the check (took " + sw.ElapsedMilliseconds + " ms)");
        }
        fake.Unmute.Set(); Thread.Sleep(200); fake.Unmute.Reset();
        {
            UpdateChecker.ForgetCache();
            using var quick = new UpdateClient(fake.BaseUrl) { ManifestTimeout = 2 };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await UpdateChecker.CheckAsync(new UpdateCheckRequest { ExePath = exe, AppId = 570, BaseUrl = fake.BaseUrl }, Tok, null, default, quick);
            Check(r.State == UpdateState.NoNetwork && sw.ElapsedMilliseconds < 5000, "mute server: the manifest deadline fires (took " + sw.ElapsedMilliseconds + " ms) and reads as no answer");
        }
        fake.Unmute.Set(); fake.Mute = false; Thread.Sleep(200);
        var after = await Run(fake, Path.Combine(bigRoot, "game", "bin", "win64", "dota2.exe")); Check(after.State == UpdateState.UpToDate, "mute server: the next check works once the server answers again (" + after.State + " " + after.Detail + ")");

        // not supported, and a real Steam install
        var lone = Path.Combine(work, "lone"); Directory.CreateDirectory(lone); File.WriteAllText(Path.Combine(lone, "game.exe"), "x");
        var hitsBefore = fake.InfoHits;
        s = await Run(fake, Path.Combine(lone, "game.exe"));
        Check(s.State == UpdateState.Unsupported && fake.InfoHits == hitsBefore, "unsupported: an exe with no game\\dota\\steam.inf above it is not supported and the server is not asked");
        Check((await Run(fake, exe, app: 0)).State == UpdateState.Unsupported, "unsupported: a game without an App ID");
        fake.ManifestJson = ManifestOf(entries, 7007, "m1");
        var steamLib = Path.Combine(work, "steam");
        var steamRoot = Path.Combine(steamLib, "steamapps", "common", "dota 2 beta");
        Write(steamRoot, entries);
        File.WriteAllText(Path.Combine(steamLib, "steamapps", "appmanifest_570.acf"), "\"AppState\" { \"appid\" \"570\" }");
        var steamBefore = Snapshot(steamLib);
        s = await Run(fake, Path.Combine(steamRoot, "game", "bin", "win64", "dota2.exe"));
        Check(s.ManagedBySteam && s.State == UpdateState.UpToDate && s.Headline.Contains("belongs to Steam") && Snapshot(steamLib) == steamBefore, "steam: an appmanifest_570.acf in a parent marks the install as Steam's: it still checks, says to update from Steam, writes nothing");
        File.Delete(Path.Combine(steamRoot, "readme.txt"));
        s = await Run(fake, Path.Combine(steamRoot, "game", "bin", "win64", "dota2.exe"));
        Check(s.ManagedBySteam && s.State == UpdateState.UpdateAvailable && s.Headline.Contains("update it from Steam"), "steam: a difference is reported on a Steam install but the advice is to use Steam");
        Check(!File.Exists(Path.Combine(steamRoot, "readme.txt")), "steam: the missing file was not restored");

        await ApplyChecks(work);
        await SteamChecks(work);
        await RecordChecks(work);
    }
}
