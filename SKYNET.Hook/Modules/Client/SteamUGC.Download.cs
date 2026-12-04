using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// Download and install of hosted Workshop items (ISteamUGC::DownloadItem / GetItemDownloadInfo and the state bits 16/32/4/8).
/// One job per item (repeated DownloadItem calls are folded), one dedicated worker thread, nothing on the game thread, the package is streamed to
/// disk (never held in memory), verified (SHA-256 + size), extracted safely (WorkshopPackage) into a temp directory next to the content folder and renamed into
/// place; only then the ownership marker is written (outside the content folder) and the callbacks are posted. A failed attempt is not retried by itself: the game's next
/// DownloadItem starts the next attempt, but not earlier than RetryMinMs after the failure, and after MaxAttempts failures not before CooldownMs.
///   state (hosted): 1 subscribed | (marker current: 4 installed | marker older than the server revision: 4|8 | no marker: 8) | 32 queued | 16 running.
/// Decision (owner): with no launcher key the root stays the default one (DefaultRoot), so downloads are never disabled for lack of a key.
/// Layout under the install root R = the explicit WorkshopRoot, else SKYNET_WORKSHOP_ROOT, else DefaultRoot = game\dota\scripts\vscripts\skynet_ws (the game resolves require only there), or GameDir\SKYNET\Workshop when that folder is absent (never a Steam workshop folder):
///   R\Content\app\id (content), R\Content\app\.tmp-xxxxxxxx / .old-xxxxxxxx (staging, same volume), R\_skynet-dl\id.part, R\_skynet-state\id.json (marker).
/// </summary>
internal static partial class SteamUGC
{
    /// <summary>Seams of the self-test: minimum wait between two attempts of one item, attempts before the cooldown, the cooldown, socket timeout, transfer tries inside one attempt and the wait between them.</summary>
    internal static int RetryMinMs = 5000, MaxAttempts = 4, CooldownMs = 60000, TransferTimeoutMs = 20000, TransferTries = 3, TransferRetryMs = 1000, TransferTotalMs = 15 * 60 * 1000;
    /// <summary>A new hosted subscription starts its download by itself (self-tests of other features switch it off).</summary>
    internal static bool AutoStartOnSubscribe = true;
    /// <summary>Subscribed hosted items that are not installed (or outdated) start their download once per revision per process, when the session snapshot, a query or GetSubscribedItems shows them (like Steam's background download).</summary>
    internal static bool AutoStartSubscribed = true;
    internal static long MaxPackageBytes = 256L * 1024 * 1024;
    internal static WorkshopPackage.Limits PackageLimits = new WorkshopPackage.Limits();
    private const int EAccessDenied = 15, EDiskFull = 27, MaxQueuedDownloads = 64;

    private sealed class Job { public ulong Id; public bool Gs; public volatile bool Running; public long Done, Total; public readonly CancellationTokenSource Cts = new CancellationTokenSource(); }
    private sealed class FailInfo { public int Attempts; public long LastMs; public bool GaveUp; }
    private static readonly object DlLock = new object();
    private static readonly Dictionary<ulong, Job> Jobs = new Dictionary<ulong, Job>();
    private static readonly Dictionary<ulong, FailInfo> Fails = new Dictionary<ulong, FailInfo>();
    private static readonly Dictionary<ulong, long> CurrentPosted = new Dictionary<ulong, long>();
    private static readonly BlockingCollection<ulong> DlQueue = new BlockingCollection<ulong>(MaxQueuedDownloads);
    private static readonly ConcurrentDictionary<ulong, object> IdLocks = new ConcurrentDictionary<ulong, object>();
    private static readonly Dictionary<ulong, int> AutoSeen = new Dictionary<ulong, int>();   // item -> the revision the automatic start was decided for (under DlLock)
    private static int _dlStarted, _autoRun, _autoDirty;
    private static int _rootLogged;

    private static object IdLock(ulong id) => IdLocks.GetOrAdd(id, _ => new object());
    private static long NowMs() => (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
    private static string IdText(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>The install root, or null when none can be used (no game folder known, a UNC path, or a path inside a Steam workshop folder).</summary>
    internal static string? Root()
    {
        var r = WorkshopRoot;
        if (string.IsNullOrEmpty(r)) { try { r = Environment.GetEnvironmentVariable("SKYNET_WORKSHOP_ROOT"); } catch { } }
        if (string.IsNullOrWhiteSpace(r)) r = DefaultRoot(SteamApps.GameDir);
        if (string.IsNullOrWhiteSpace(r)) return null;
        // absolute with a drive letter, no '..' (a relative path would depend on the current directory of the game)
        if (r!.Length < 4 || !((r[0] >= 'A' && r[0] <= 'Z') || (r[0] >= 'a' && r[0] <= 'z')) || r[1] != ':' || (r[2] != '\\' && r[2] != '/')) { if (Interlocked.Exchange(ref _rootLogged, 1) == 0) Log.W("[UGC] workshop root refused: it must be an absolute path with a drive letter"); return null; }
        foreach (var seg0 in r.Split('\\', '/')) if (seg0 == "..") { if (Interlocked.Exchange(ref _rootLogged, 1) == 0) Log.W("[UGC] workshop root refused: '..' in the path"); return null; }
        string full;
        try { full = LongPath(Path.GetFullPath(r).TrimEnd('\\')); } catch { return null; }
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.Length < 4) return null;
        var segs = full.Split('\\');
        for (var i = 0; i + 1 < segs.Length; i++)
            if (string.Equals(segs[i], "steamapps", StringComparison.OrdinalIgnoreCase) && string.Equals(segs[i + 1], "workshop", StringComparison.OrdinalIgnoreCase))
            { if (Interlocked.Exchange(ref _rootLogged, 1) == 0) Log.W("[UGC] workshop root refused: it is inside a Steam workshop folder"); return null; }
        return full;
    }

    /// <summary>
    /// Default install root for a game folder gameDir (the dir of the game exe, game\bin\win64 for Dota): game\dota\scripts\vscripts\skynet_ws when that vscripts folder exists
    /// (the game resolves script require paths only under scripts\vscripts, and a bot script requires files from the folder GetItemInstallInfo returns), otherwise the old
    /// GameDir\SKYNET\Workshop (other games and layouts are unaffected). The old root is never touched; one log line says when it exists.
    /// </summary>
    internal static string? DefaultRoot(string? gameDir)
    {
        if (string.IsNullOrEmpty(gameDir)) return null;
        var old = Path.Combine(gameDir, "SKYNET", "Workshop");
        try
        {
            var vs = Path.GetFullPath(Path.Combine(gameDir, "..", "..", "dota", "scripts", "vscripts"));
            if (Directory.Exists(vs))
            {
                if (Directory.Exists(old) && Interlocked.Exchange(ref _oldRootLogged, 1) == 0) Log.W("[UGC] old workshop root " + old + " exists and is no longer used; delete it by hand");
                return Path.Combine(vs, "skynet_ws");
            }
        }
        catch { }
        return old;
    }
    private static int _oldRootLogged;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint cch);

    /// <summary>Expands 8.3 aliases (STEAMA~1) of the part of the path that exists, so the steamapps\workshop rule cannot be evaded; the missing tail is kept as written.</summary>
    internal static string LongPath(string full)
    {
        var tail = new List<string>(); var cur = full;
        while (cur.Length > 3 && !Directory.Exists(cur) && !File.Exists(cur)) { tail.Insert(0, Path.GetFileName(cur)); cur = Path.GetDirectoryName(cur) ?? ""; }
        if (cur.Length == 0) return full;
        var sb = new StringBuilder(1024);
        var n = GetLongPathNameW(cur, sb, (uint)sb.Capacity);
        var lp = n > 0 && n < sb.Capacity ? sb.ToString() : cur;
        foreach (var t in tail) lp = Path.Combine(lp, t);
        return lp;
    }

    /// <summary>Creates dir (under root) one component at a time, refusing a link in any existing component, so nothing is created behind a junction. root itself is checked, its ancestors are the user's.</summary>
    private static bool EnsureSafeDir(string root, string dir)
    {
        if (!dir.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        if (Directory.Exists(root) ? WorkshopPackage.IsReparse(root) : false) return false;
        if (!Directory.Exists(root)) Directory.CreateDirectory(root);
        var cur = root;
        foreach (var seg in dir.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, seg);
            if (Directory.Exists(cur)) { if (WorkshopPackage.IsReparse(cur)) return false; }
            else { if (File.Exists(cur)) return false; Directory.CreateDirectory(cur); if (WorkshopPackage.IsReparse(cur)) return false; }
        }
        return true;
    }

    private static string ContentDir(string root) => Path.Combine(root, "Content", Srv.C.AppId.ToString(CultureInfo.InvariantCulture));
    private static string MarkerFile(string root, ulong id) => Path.Combine(root, "_skynet-state", IdText(id) + ".json");

    // ---- ISteamUGC slots ----

    private static long DownloadInfo(ulong id, IntPtr pDone, IntPtr pTotal)
    {
        long done, total;
        lock (DlLock) { if (!Jobs.TryGetValue(id, out var j)) return 0; done = Interlocked.Read(ref j.Done); total = Interlocked.Read(ref j.Total); }
        if (pDone != IntPtr.Zero) Marshal.WriteInt64(pDone, done);
        if (pTotal != IntPtr.Zero) Marshal.WriteInt64(pTotal, total);
        return 1;
    }

    private static int DlFlags(ulong id) { lock (DlLock) return Jobs.TryGetValue(id, out var j) ? (j.Running ? 16 : 32) : 0; }

    /// <summary>DownloadItem for a subscribed hosted item: true when a job runs/was queued (or the item is current, or the attempt is only postponed), false when the call cannot be served.</summary>
    internal static bool StartDownload(ulong id, bool gs = false)
    {
        Sub? s; lock (L) _subs.TryGetValue(id, out s);
        if (s == null || s.Disabled || !IsHosted(id, s)) return false;
        var root = Root();
        if (root == null) return false;
        var postCurrent = false; var now = NowMs();
        lock (DlLock)
        {
            var current = Marker(id, out var curRev, out _) && (s.Item.Revision <= 0 || curRev >= s.Item.Revision);
            if (Jobs.ContainsKey(id)) return true;                                   // dedupe: the game asks every 100 ms
            if (current)
            {
                if (!CurrentPosted.TryGetValue(id, out var last) || now - last > 10000) { CurrentPosted[id] = now; postCurrent = true; }
            }
            else
            {
                if (Fails.TryGetValue(id, out var f))
                {
                    if (f.GaveUp && now - f.LastMs < CooldownMs) return false;
                    if (f.GaveUp) Fails.Remove(id);
                    else if (now - f.LastMs < RetryMinMs) return true;                // backoff: the state stays NeedsUpdate, the server is not hit
                }
                var j = new Job { Id = id, Gs = gs, Total = Math.Max(0, s.Item.PackageSize) };
                Jobs[id] = j;
                if (!DlQueue.TryAdd(id)) { Jobs.Remove(id); return false; }
                if (Interlocked.Exchange(ref _dlStarted, 1) == 0)
                    new Thread(DlLoop) { IsBackground = true, Name = "skynet-ugc-dl" }.Start();
                return true;
            }
        }
        if (postCurrent) PostDownloadResult(id, EOk, gs);
        return true;
    }

    /// <summary>Asks for an automatic pass over the subscriptions, off the caller's thread; cheap when every subscribed hosted item was already decided at its revision.</summary>
    internal static void AutoSyncSoon()
    {
        if (!AutoStartSubscribed || !AutoPending()) return;
        if (Interlocked.Exchange(ref _autoRun, 1) != 0) { Volatile.Write(ref _autoDirty, 1); return; }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            while (true)
            {
                try { AutoSyncNow(); } catch (Exception ex) { Log.W("[UGC] auto download pass failed: " + ex.GetType().Name); }
                Volatile.Write(ref _autoRun, 0);
                if (Interlocked.Exchange(ref _autoDirty, 0) == 0 || Interlocked.Exchange(ref _autoRun, 1) != 0) break;
            }
        });
    }

    private static List<(ulong Id, int Rev)> AutoCandidates()
    {
        var l = new List<(ulong, int)>();
        lock (L) foreach (var s in _subs.Values) if (!s.Disabled && s.Item != null && !s.Item.Banned && IsHosted(s.Id, s)) l.Add((s.Id, s.Item.Revision));
        return l;
    }

    private static bool AutoPending() { var c = AutoCandidates(); lock (DlLock) return c.Any(x => !AutoSeen.TryGetValue(x.Id, out var r) || r != x.Rev); }

    /// <summary>One pass: each enabled hosted subscription that is not installed at its current revision gets the normal download job (dedupe, backoff, cooldown, queue bound and the serial worker are StartDownload's). Never posts a result for an item that is already current.</summary>
    internal static void AutoSyncNow()
    {
        if (!AutoStartSubscribed) return;
        foreach (var (id, rev) in AutoCandidates())
        {
            lock (DlLock) { if (AutoSeen.TryGetValue(id, out var r) && r == rev) continue; if (Jobs.ContainsKey(id)) { AutoSeen[id] = rev; continue; } }
            if (Marker(id, out var cur, out _) && (rev <= 0 || cur >= rev)) { lock (DlLock) AutoSeen[id] = rev; continue; }
            if (StartDownload(id)) lock (DlLock) AutoSeen[id] = rev;   // false (no root, queue full, cooldown) = decided again at the next trigger, without any server call
        }
    }

    private static void PostDownloadResult(ulong id, int result, bool gs = false) =>
        Hub.Post(3406, N.Struct(24, b => { N.W32(b, 0, (int)Srv.C.ReportedAppId); N.W64(b, 8, id); N.W32(b, 16, result); }), gs);   // DownloadItemResult_t { AppId_t; PublishedFileId_t; EResult } pack 8

    private static void PostInstalled(ulong id, bool gs = false) =>
        Hub.Post(3405, N.Struct(32, b => { N.W32(b, 0, (int)Srv.C.ReportedAppId); N.W64(b, 8, id); }), gs);                          // ItemInstalled_t { AppId_t; PublishedFileId_t } (+ zeroed legacy handle/manifest of newer SDKs)

    /// <summary>Cancels a running or queued job of this item and forgets its failures (unsubscribe, shutdown).</summary>
    internal static void CancelDownload(ulong id) { lock (DlLock) { if (Jobs.TryGetValue(id, out var j)) j.Cts.Cancel(); Fails.Remove(id); CurrentPosted.Remove(id); AutoSeen.Remove(id); } }

    internal static void CancelAllDownloads() { lock (DlLock) foreach (var j in Jobs.Values) j.Cts.Cancel(); }

    /// <summary>Self-test: blocks until no job is queued or running (and the failure bookkeeping is done).</summary>
    internal static bool WaitDownloads(int ms)
    {
        var end = NowMs() + ms;
        while (NowMs() < end) { lock (DlLock) if (Jobs.Count == 0) return true; Thread.Sleep(10); }
        return false;
    }

    /// <summary>Self-test: forgets failure/backoff bookkeeping.</summary>
    internal static void ResetDownloadState() { lock (DlLock) { Fails.Clear(); CurrentPosted.Clear(); AutoSeen.Clear(); } }
    internal static int FailedAttempts(ulong id) { lock (DlLock) return Fails.TryGetValue(id, out var f) ? f.Attempts : 0; }

    // ---- the worker ----

    private static void DlLoop()
    {
        try { AppDomain.CurrentDomain.ProcessExit += (s, e) => { CancelAllDownloads(); WaitDownloads(1500); }; } catch { }   // closing the game cancels the transfer and removes its .part / .tmp- files
        foreach (var id in DlQueue.GetConsumingEnumerable())
        {
            Job? j; lock (DlLock) Jobs.TryGetValue(id, out j);
            if (j == null) continue;
            int res;
            try { res = RunJob(j); }
            catch (OperationCanceledException) { res = -1; }
            catch (Exception ex) { Log.W("[UGC] download " + id + " failed: " + ex.GetType().Name); res = EFail; }
            lock (DlLock)
            {
                Jobs.Remove(id);
                if (res == EOk) { Fails.Remove(id); CurrentPosted[id] = NowMs(); }   // the next poll of an installed item must not post a second 3406
                else if (res > 0) { if (!Fails.TryGetValue(id, out var f)) Fails[id] = f = new FailInfo(); f.Attempts++; f.LastMs = NowMs(); f.GaveUp = f.Attempts >= MaxAttempts; }
            }
            if (res == EOk) { PostDownloadResult(id, EOk, j.Gs); PostInstalled(id, j.Gs); }
            else if (res > 0) PostDownloadResult(id, res, j.Gs);
            else Log.W("[UGC] download " + id + " canceled");
        }
    }

    private static int MapStatus(int status, string err) =>
        err == "DiskFull" ? EDiskFull : status == 401 || status == 403 ? EAccessDenied : status == 404 ? EFileNotFound : status == 429 || err == "Timeout" ? ETimeout : status == 0 ? ENoConnection : EFail;

    private static bool IsHex64(string s) { if (s.Length != 64) return false; foreach (var c in s) if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f' || c >= 'A' && c <= 'F')) return false; return true; }

    /// <summary>One attempt; returns an EResult (1 = installed), or -1 / throws OperationCanceledException when canceled.</summary>
    private static int RunJob(Job j)
    {
        var id = j.Id; var ct = j.Cts.Token;
        var root = Root();
        if (root == null) return EFail;
        j.Running = true;
        ct.ThrowIfCancellationRequested();
        // 1. what the server says today (revision, hash, size); the cached subscription row may be stale
        LastStatus = 0;
        var fresh = Item.From(Server("GET", "api/workshop/items/" + id, null));
        if (fresh == null) return MapStatus(LastStatus, "");
        if (!fresh.Hosted || fresh.Id != id || fresh.Revision <= 0 || !IsHex64(fresh.PackageSha) || fresh.PackageSize <= 0 || fresh.PackageSize > MaxPackageBytes) { Log.W("[UGC] download " + id + ": the server row has no usable package"); return EFail; }
        var sha = fresh.PackageSha.ToLowerInvariant(); var size = fresh.PackageSize; var rev = fresh.Revision;
        lock (L) { if (!_subs.TryGetValue(id, out var s)) return -1; if (fresh.Revision >= s.Item.Revision) { s.Item.Revision = rev; s.Item.PackageSha = sha; s.Item.PackageSize = size; } }
        Interlocked.Exchange(ref j.Total, size);
        // 2. room: the package, its extracted copy and some slack
        var contentDir = ContentDir(root); var dlDir = Path.Combine(root, "_skynet-dl"); var stateDir = Path.Combine(root, "_skynet-state");
        var budget = PackageLimits.MaxFullPath - (contentDir.Length + 1 + IdText(id).Length + 1);   // room left for the relative path of an entry
        if (budget < 60) { Log.W("[UGC] download " + id + ": the workshop root path is too long"); return EFail; }
        try
        {
            if (!EnsureSafeDir(root, contentDir) || !EnsureSafeDir(root, dlDir) || !EnsureSafeDir(root, stateDir)) { Log.W("[UGC] download " + id + ": a folder of the workshop root is a link or a file, refused"); return EFail; }
        }
        catch (Exception ex) { Log.W("[UGC] download " + id + ": cannot prepare the workshop root: " + ex.GetType().Name); return EAccessDenied; }
        try
        {
            var pr = Path.GetPathRoot(root);
            if (!string.IsNullOrEmpty(pr) && !pr!.StartsWith(@"\\", StringComparison.Ordinal) && new DriveInfo(pr).AvailableFreeSpace < size * 2 + 64L * 1024 * 1024) { Log.W("[UGC] download " + id + ": not enough free disk space"); return EDiskFull; }
        }
        catch { }
        CleanStale(contentDir, dlDir);
        var part = Path.Combine(dlDir, IdText(id) + ".part");
        try
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            // 3. transfer (resumes with Range inside this attempt), hash
            var result = EFail; var got = false; var etagBad = false;
            for (var t = 0; t < TransferTries && !got; t++)
            {
                ct.ThrowIfCancellationRequested();
                long have = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (have > size) { File.Delete(part); have = 0; }
                if (have < size)
                {
                    int st; string etag, err;
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        linked.CancelAfter(TransferTotalMs);
                        st = Srv.Download("api/workshop/items/" + IdText(id) + "/package?rev=" + rev.ToString(CultureInfo.InvariantCulture), part, have, have > 0 ? "\"" + sha + "\"" : null, size, TransferTimeoutMs, linked.Token, p => Interlocked.Exchange(ref j.Done, p), out etag, out err);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (st == 200 || st == 206)
                    {
                        var e = etag.Trim().Trim('"');
                        if (e.Length > 0 && !string.Equals(e, sha, StringComparison.OrdinalIgnoreCase)) { etagBad = true; break; }
                    }
                    else
                    {
                        result = MapStatus(st, err);
                        Log.W("[UGC] download " + id + ": transfer failed status=" + st + " " + err);
                        if (st == 401 || st == 403 || st == 404 || st == 410 || st == 429 || err == "TooLarge" || err == "DiskFull") break;
                        if (st == 416) { try { File.Delete(part); } catch { } }
                        if (t + 1 < TransferTries && ct.WaitHandle.WaitOne(TransferRetryMs * (t + 1))) ct.ThrowIfCancellationRequested();
                        continue;
                    }
                }
                got = File.Exists(part) && new FileInfo(part).Length == size;
                if (!got) result = EFail;   // the stream ended early or with the wrong length: resume, and fail if it stays wrong
            }
            if (etagBad) { Log.W("[UGC] download " + id + ": the ETag does not match the package hash"); return EFail; }
            if (!got) return result == EOk ? EFail : result;
            Interlocked.Exchange(ref j.Done, size);
            if (!string.Equals(WorkshopPackage.Sha256Hex(part, ct), sha, StringComparison.OrdinalIgnoreCase)) { Log.W("[UGC] download " + id + ": SHA-256 mismatch"); return EFail; }
            // 4. extract into a temp directory next to the final folder, then swap
            var final = Path.Combine(contentDir, IdText(id));
            var tmp = Path.Combine(contentDir, ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            long bytes;
            try { bytes = WorkshopPackage.Extract(part, tmp, final, PackageLimits, ct); }
            catch (WorkshopPackage.PackageException ex) { Log.W("[UGC] download " + id + ": package rejected: " + ex.Message); return EFail; }
            catch (InvalidDataException) { Log.W("[UGC] download " + id + ": the package is not a valid zip"); return EFail; }
            catch (IOException ex) { Log.W("[UGC] download " + id + ": extraction failed: " + ex.GetType().Name); return IsDiskFull(ex) ? EDiskFull : EFail; }
            try { return Install(id, root, contentDir, tmp, final, rev, sha, bytes, ct); }
            finally { try { if (Directory.Exists(tmp)) WorkshopPackage.SafeDelete(tmp); } catch { } }
        }
        finally { try { if (File.Exists(part)) File.Delete(part); } catch { } }
    }

    private static bool IsDiskFull(IOException ex) { var h = ex.HResult & 0xFFFF; return h == 0x70 || h == 0x27; }

    /// <summary>Exactly the names this code creates: ".tmp-" / ".old-" + 8 lower-case hex digits for folders, "&lt;numeric id&gt;.part" for downloads. Anything else in those folders is not ours and is never swept.</summary>
    private static readonly System.Text.RegularExpressions.Regex StagingName = new System.Text.RegularExpressions.Regex("^\\.(tmp|old)-[0-9a-f]{8}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex PartName = new System.Text.RegularExpressions.Regex("^[0-9]{1,20}\\.part$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Removes the leftovers of an interrupted job or a closed game: every .tmp-/.old- folder and every .part file (the worker runs one job at a time, so nothing of a live job is touched).</summary>
    private static void CleanStale(string contentDir, string dlDir)
    {
        try
        {
            foreach (var d in Directory.GetDirectories(contentDir))
            {
                var n = Path.GetFileName(d);
                if (StagingName.IsMatch(n)) { try { WorkshopPackage.SafeDelete(d); } catch { } }
            }
            foreach (var f in Directory.GetFiles(dlDir)) { var n = Path.GetFileName(f); if (PartName.IsMatch(n)) { try { File.Delete(f); } catch { } } }
        }
        catch { }
    }

    /// <summary>Self-test seam: called before every directory rename of an install; may throw to simulate a locked folder.</summary>
    internal static Action<string, string>? MoveHook;
    private static void MoveDir(string from, string to) { MoveHook?.Invoke(from, to); Directory.Move(from, to); }

    /// <summary>True when R\_skynet-state\id.json exists, is a plain small file and says it is ours (source "skynet"; id and app match when present).</summary>
    private static bool MarkerIsOurs(string root, ulong id, out string why)
    {
        why = "";
        try
        {
            var markerFile = MarkerFile(root, id);
            if (!File.Exists(markerFile) || WorkshopPackage.IsReparse(markerFile)) { why = "no marker"; return false; }
            if (new FileInfo(markerFile).Length > 65536) { why = "the marker is too big"; return false; }
            var m = J.Parse(File.ReadAllText(markerFile));
            if (!(m is IDictionary<string, object>) || J.S(m, "source") != "skynet") { why = "the marker is not ours"; return false; }
            if (J.Get(m, "id") != null && J.U64(m, "id") != id) { why = "the marker names another item"; return false; }
            if (J.Get(m, "appId") != null && J.U64(m, "appId") != Srv.C.AppId) { why = "the marker names another app"; return false; }
            return true;
        }
        catch (Exception ex) { why = "the marker cannot be read (" + ex.GetType().Name + ")"; return false; }
    }

    /// <summary>
    /// Swaps the extracted folder in and writes the ownership marker. An existing content folder is replaced only when a SKYNET marker proves it is ours (else the install is refused and the folder stays);
    /// the old marker stays in place until the new one replaces it, so every failure path (rename refused by an antivirus or an open handle, marker write) leaves the previous install and marker as they were.
    /// Returns an EResult. All under the item lock.
    /// </summary>
    private static int Install(ulong id, string root, string contentDir, string tmp, string final, int rev, string sha, long bytes, CancellationToken ct)
    {
        lock (IdLock(id))
        {
            ct.ThrowIfCancellationRequested();
            lock (L) if (!_subs.ContainsKey(id)) return -1;                         // unsubscribed meanwhile
            if (WorkshopPackage.IsReparse(Path.Combine(root, "_skynet-state"))) return EFail;
            var marker = MarkerFile(root, id);
            string? old = null;
            if (File.Exists(final)) { Log.W("[UGC] install " + id + ": a file is in the way of the content folder, refused"); return EFail; }
            if (Directory.Exists(final))
            {
                if (WorkshopPackage.IsReparse(final)) { Log.W("[UGC] install " + id + ": the content folder is a reparse point, left alone"); return EFail; }
                if (!MarkerIsOurs(root, id, out var why)) { Log.W("[UGC] install " + id + ": the folder " + final + " exists and is not SKYNET's (" + why + "): refused, nothing replaced or deleted"); return EAccessDenied; }
                old = Path.Combine(contentDir, ".old-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try { MoveDir(final, old); }
                catch (Exception ex) { Log.W("[UGC] install " + id + ": the installed folder cannot be renamed (" + ex.GetType().Name + "), keeping the installed revision"); return EFail; }
            }
            try { MoveDir(tmp, final); }
            catch (Exception ex) { Log.W("[UGC] install " + id + ": rename failed: " + ex.GetType().Name); if (old != null) { try { Directory.Move(old, final); } catch { } } return EFail; }
            try
            {
                var m = new Dictionary<string, object>
                {
                    ["source"] = "skynet", ["id"] = id, ["appId"] = Srv.C.AppId, ["revision"] = rev, ["sha256"] = sha, ["size"] = bytes,
                    ["installedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                };
                var tmpMarker = marker + ".tmp";
                File.WriteAllText(tmpMarker, J.Dump(m), new UTF8Encoding(false));
                if (File.Exists(marker)) File.Replace(tmpMarker, marker, null); else File.Move(tmpMarker, marker);
            }
            catch (Exception ex)
            {
                Log.W("[UGC] install " + id + ": marker write failed: " + ex.GetType().Name);
                try { WorkshopPackage.SafeDelete(final); } catch { }
                if (old != null) { try { Directory.Move(old, final); old = null; } catch { } }
                InvalidateMarker(id); return EFail;
            }
            InvalidateMarker(id);
            lock (L) Installs.Remove(id);
            if (old != null) { try { WorkshopPackage.SafeDelete(old); } catch (Exception ex) { Log.W("[UGC] install " + id + ": the replaced folder was not removed: " + ex.GetType().Name); } }
            return EOk;
        }
    }

    // ---- unsubscribe: remove only what is provably ours ----

    /// <summary>
    /// Removes the content folder and the marker of a hosted item, but only when its marker says it is ours (source "skynet", and id/app matching when present). The folder is re-derived
    /// from root + app + numeric id (a path in the marker is never used), must be directly under the content directory and not a reparse point; links inside are removed, never followed.
    /// </summary>
    internal static bool RemoveInstall(ulong id)
    {
        var root = Root();
        if (root == null) return false;
        lock (IdLock(id))
        {
            try
            {
                var markerFile = MarkerFile(root, id);
                if (!MarkerIsOurs(root, id, out var why)) { Log.W("[UGC] unsubscribe " + id + ": " + why + ", content left untouched"); return false; }
                var contentDir = Path.GetFullPath(ContentDir(root));
                var folder = Path.GetFullPath(Path.Combine(contentDir, IdText(id)));
                if (!string.Equals(Path.GetDirectoryName(folder), contentDir, StringComparison.OrdinalIgnoreCase) || !contentDir.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) { Log.W("[UGC] unsubscribe " + id + ": the folder is not under the install root, left untouched"); return false; }
                if (WorkshopPackage.IsReparse(root) || WorkshopPackage.IsReparse(Path.Combine(root, "Content")) || WorkshopPackage.IsReparse(contentDir) || WorkshopPackage.IsReparse(Path.Combine(root, "_skynet-state")) || (Directory.Exists(folder) && WorkshopPackage.IsReparse(folder))) { Log.W("[UGC] unsubscribe " + id + ": a reparse point is in the way, left untouched"); return false; }
                if (Directory.Exists(folder)) WorkshopPackage.SafeDelete(folder);
                File.Delete(markerFile);
                return true;
            }
            catch (Exception ex) { Log.W("[UGC] unsubscribe " + id + ": removal failed: " + ex.GetType().Name); return false; }
            finally { InvalidateMarker(id); lock (L) Installs.Remove(id); }
        }
    }
}
