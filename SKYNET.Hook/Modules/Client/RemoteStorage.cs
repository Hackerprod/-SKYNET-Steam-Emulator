using SKYNET.Iface;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// ISteamRemoteStorage (every version) and ISteamUser::GetUserDataFolder on local disk: SKYNET\userdata\(accountId)\remote and \local, following the legacy
/// SteamRemoteStorage (tag legacy-steam-api) without its cloud sync (the files are persisted by definition):
///  - cloud is always enabled for the account and the app, the quota is 1 GiB total minus the bytes stored (int32 or uint64 outputs by version), FilePersisted = the file exists,
///    sync platforms are remembered per file (default all);
///  - FileReadAsync reads the range at once and completes RemoteStorageFileReadAsyncComplete_t (1332), FileReadAsyncComplete copies the bytes out once;
///  - a write stream buffers its chunks and writes the file when it is closed; BeginFileWriteBatch / EndFileWriteBatch only track the batch state;
///  - FileWriteAsync and FileDelete never touch the disk on the calling thread: the write or delete is staged in a pending overlay (name -> latest bytes, or a delete tombstone) that every read answers from first
///    (exists, size, timestamp, read, async read, enumeration, quota, share), and ONE FIFO write lane persists the overlay entries; FileWriteAsync completes its call result from the lane after the file is on disk
///    (or failed). FileWrite and closing a write stream stay synchronous. A name with no pending entry is read from disk as always, so another process's edits stay visible. The lane is flushed where the process ends;
///    a hard kill loses what is staged and not yet persisted;
///  - the published-file enumerations complete with an empty OK result (there is no Workshop through this interface); everything else of the pre-UGC Workshop API stays default;
///  - a UGC handle is an opaque uint64 valid for every user of the server (0 and 0xFFFFFFFFFFFFFFFF are invalid). FileShare sends the file's current content to the server, which keeps
///    an immutable snapshot, and completes RemoteStorageFileShareResult_t (1307) with the handle. UGCDownload completes RemoteStorageDownloadUGCResult_t (1317) from the local cache
///    or, when it is missing, from the server; GetUGCDetails, GetUGCDownloadProgress and UGCRead answer for downloaded handles, GetCachedUGCCount / GetCachedUGCHandle list them. Files up to
///    16 MiB; the cache lives under the data folder, separately per server, and survives restarts. Network work never runs on the calling thread (separate upload and download lanes).
/// </summary>
internal static class RemoteStorage
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "FileExists": return (o, r) => FileExists(r);
            case "FileForget": return (o, r) => FileForget(r);
            case "GetFileSize": return (o, r) => GetFileSize(r);
            case "GetFileTimestamp": return (o, r) => GetFileTimestamp(r);
            case "FileRead": return (o, r) => FileRead(r);
            case "FileWrite": return (o, r) => FileWrite(r);
            case "FileWriteAsync": return (o, r) => FileWriteAsync(r);
            case "FileDelete": return (o, r) => FileDelete(r);
            case "GetFileCount": return (o, r) => GetFileCount(r);
            case "GetFileNameAndSize": return (o, r) => GetFileNameAndSize(r);
            case "IsCloudEnabledForApp": case "IsCloudEnabledForAccount": return (o, r) => 1;
            case "GetQuota": { var wide = row.ParamTypes.Length > 0 && row.ParamTypes[0].Contains("64"); return (o, r) => GetQuota((IntPtr)r[1], (IntPtr)r[2], wide); }   // int32 outputs up to v013, uint64 from v014
            case "FilePersisted": return (o, r) => FileExists(r);
            case "SetSyncPlatforms": return (o, r) => { var p = P(r[1]); if (p == null) return 0; lock (L) Platforms[p] = (uint)r[2]; return 1; };
            case "GetSyncPlatforms": return (o, r) => { var p = P(r[1]); if (p == null) return 0; lock (L) return Platforms.TryGetValue(p, out var v) ? (int)v : -1; };   // default: all platforms (0xFFFFFFFF)
            case "FileReadAsync": return (o, r) => ReadAsync(o, N.ReadStr(r[1]), (uint)r[2], (uint)r[3]);
            case "FileReadAsyncComplete": return (o, r) => ReadAsyncComplete((ulong)r[1], (IntPtr)r[2], (uint)r[3]);
            case "FileWriteStreamOpen": return (o, r) => { lock (L) { var h = ++_stream; Streams[h] = new Stream { Name = N.ReadStr(r[1]) }; return (long)h; } };
            case "FileWriteStreamWriteChunk": return (o, r) => WriteChunk((ulong)r[1], (IntPtr)r[2], (int)r[3]);
            case "FileWriteStreamClose": return (o, r) => CloseStream((ulong)r[1]);
            case "FileWriteStreamCancel": return (o, r) => { lock (L) return Streams.Remove((ulong)r[1]) ? 1 : 0; };
            case "BeginFileWriteBatch": return (o, r) => { lock (L) { if (_batch) return 0; _batch = true; return 1; } };
            case "EndFileWriteBatch": return (o, r) => { lock (L) { if (!_batch) return 0; _batch = false; return 1; } };
            case "EnumerateUserPublishedFiles": return (o, r) => EmptyEnumeration(o, 1312);   // RemoteStorageEnumerateUserPublishedFilesResult_t
            case "EnumerateUserSharedWorkshopFiles": return (o, r) => EmptyEnumeration(o, 1326);   // RemoteStorageEnumerateUserSharedWorkshopFilesResult_t
            case "FileShare": return (o, r) => ShareFile(o, N.ReadStr(r[1]));
            case "UGCDownload": return (o, r) => UgcDownload(o, (ulong)r[1]);   // the priority of the later versions is ignored
            case "GetUGCDownloadProgress": return (o, r) => UgcProgress((ulong)r[1], (IntPtr)r[2], (IntPtr)r[3]);   // uint32* in v006, int32* later: both 4 bytes
            case "GetUGCDetails": return (o, r) => UgcDetails((ulong)r[1], (IntPtr)r[2], (IntPtr)r[3], (IntPtr)r[4], (IntPtr)r[5]);
            case "UGCRead":
            {
                // (handle, buffer, cub) up to v008, + offset from v009, + action from v012
                var withOffset = row.ParamNames.Length >= 4;
                return (o, r) => UgcRead((ulong)r[1], (IntPtr)r[2], (int)r[3], withOffset, withOffset ? (uint)r[4] : 0, row.ParamNames.Length >= 5 ? (int)r[5] : 0);
            }
            case "GetCachedUGCCount": return (o, r) => CachedHandles().Count;
            case "GetCachedUGCHandle": return (o, r) => { var l = CachedHandles(); var i = (int)r[1]; return i >= 0 && i < l.Count ? (long)l[i] : unchecked((long)InvalidHandle); };
        }
        return null;
    }

    private static string _remote = "", _local = "";
    private static readonly object L = new object();
    private sealed class Stream { public string Name = ""; public List<byte> Data = new List<byte>(); }
    private static readonly Dictionary<ulong, Stream> Streams = new Dictionary<ulong, Stream>();
    private static readonly Dictionary<string, uint> Platforms = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
    private sealed class Async { public byte[] Bytes = new byte[0]; }
    private static readonly Dictionary<ulong, Async> Reads = new Dictionary<ulong, Async>();
    private static readonly HashSet<string> Reading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<ulong, string> ReadFile = new Dictionary<ulong, string>();
    private static ulong _stream;
    private static bool _batch;
    private const int MaxName = 260;

    /// <summary>Called once at startup; the account id is fixed for the whole process.</summary>
    public static void Init(uint accountId)
    {
        var user = N.DataPath("userdata", accountId.ToString());
        _remote = Path.GetFullPath(Path.Combine(user, "remote"));
        _local = Path.GetFullPath(Path.Combine(user, "local"));
        if (!_exitHooked) { _exitHooked = true; try { AppDomain.CurrentDomain.ProcessExit += (s, e) => Flush(1000); } catch { } }
    }

    private static bool _exitHooked;

    /// <summary>Waits until every write staged before this call is persisted (true) or the timeout passes (false). Called where the process ends.</summary>
    internal static bool Flush(int timeoutMs) => StoreLane.Flush(timeoutMs);

    /// <summary>Resolves a relative storage name under root; null when it escapes the root or is malformed.</summary>
    internal static string? Resolve(string root, string? name)
    {
        if (string.IsNullOrEmpty(name) || name!.Length > MaxName || root.Length == 0) return null;
        var rel = name.Replace('\\', '/');
        if (rel.IndexOf(':') >= 0 || rel.StartsWith("/", StringComparison.Ordinal) || Path.IsPathRooted(rel)) return null;
        foreach (var seg in rel.Split('/')) if (seg == "..") return null;
        try
        {
            var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', '\\')));
            var prefix = root.TrimEnd('\\') + "\\";
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && full.Length > prefix.Length ? full : null;
        }
        catch { return null; }
    }

    private static string? P(long nameRegister) => Resolve(_remote, N.ReadStr(nameRegister));

    // ---- pending overlay: writes and deletes the game was told about, not necessarily on disk yet ----

    /// <summary>One staged write (Bytes) or delete (Bytes null) of a file; replaced by the next write of the same file, removed once persisted.</summary>
    private sealed class Pend
    {
        public string Rel = ""; public byte[]? Bytes; public DateTime Utc;
        public Pend? Next;                 // the entry that replaced this one in the overlay
        public bool Done, Ok;              // persisted (or failed for good)
        public List<Action<bool>>? Waiters;
        public int Tries;                  // failed attempts of a delete
    }
    private static readonly Dictionary<string, Pend> Overlay = new Dictionary<string, Pend>(StringComparer.OrdinalIgnoreCase);   // full path -> latest staged entry
    private static readonly object DiskLock = new object();   // one disk write at a time (the lane and the synchronous writers)
    private static readonly Lane StoreLane = new Lane("skynet-rs-store");

    private static Pend Stage(string p, byte[]? bytes)
    {
        var e = new Pend { Rel = p.Substring(_remote.TrimEnd('\\').Length + 1).Replace('\\', '/'), Bytes = bytes, Utc = DateTime.UtcNow };
        lock (L) { if (Overlay.TryGetValue(p, out var old)) old.Next = e; Overlay[p] = e; }
        return e;
    }

    /// <summary>The disk step of a persist (replaced by a self-test): the temp file + replace write of a file, or the delete of it for null bytes.</summary>
    internal static Func<string, byte[]?, bool> DiskPersist = (p, bytes) =>
    {
        var tmp = p + ".tmp";
        try
        {
            if (bytes == null) { if (File.Exists(p)) File.Delete(p); return true; }
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(tmp, bytes);
            if (File.Exists(p)) File.Replace(tmp, p, null); else File.Move(tmp, p);
            return true;
        }
        catch (Exception ex)
        {
            Log.W("RemoteStorage " + (bytes == null ? "delete " : "write ") + p.Substring(p.LastIndexOf('\\') + 1) + " failed: " + ex.Message);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    };

    /// <summary>Runs the callback with the final result of an entry (at once when it is known already).</summary>
    private static void Await(Pend e, Action<bool> cb)
    {
        bool ok;
        lock (L) { if (!e.Done) { (e.Waiters ??= new List<Action<bool>>()).Add(cb); return; } ok = e.Ok; }
        cb(ok);
    }

    private static void Complete(Pend e, bool ok)
    {
        List<Action<bool>>? w;
        lock (L) { e.Done = true; e.Ok = ok; w = e.Waiters; e.Waiters = null; }
        if (w != null) foreach (var cb in w) { try { cb(ok); } catch (Exception ex) { Log.W("RemoteStorage completion failed: " + ex.Message); } }
    }

    /// <summary>
    /// Puts a staged entry on disk and finishes it (<see cref="Complete"/>). An entry that a newer write replaced is not written: it finishes with the result of the entry that replaced it, so the game is
    /// never told OK for data that did not reach the disk. A failed write leaves the overlay (reads show the disk again); a failed delete stays staged (the file stays deleted for reads) and is retried
    /// up to three times before it is reported.
    /// </summary>
    private static void Persist(string p, Pend e)
    {
        lock (DiskLock)
        {
            Pend? next;
            lock (L) next = e.Next;
            if (next != null) { Await(next, ok => Complete(e, ok)); return; }
            var ok = DiskPersist(p, e.Bytes);
            if (ok)
            {
                Log.W(e.Bytes == null ? "RemoteStorage delete " + e.Rel : "RemoteStorage write " + e.Rel + " " + e.Bytes.Length + " bytes");
                lock (L) { if (Overlay.TryGetValue(p, out var cur) && cur == e) Overlay.Remove(p); }
                Complete(e, true);
            }
            else if (e.Bytes == null)
            {
                if (++e.Tries < 3) { StoreLane.Enqueue(() => { Thread.Sleep(250); Persist(p, e); }); return; }
                Log.W("RemoteStorage delete " + e.Rel + " failed " + e.Tries + " times: the file stays deleted for the game and is still on disk");
                Complete(e, false);
            }
            else
            {
                lock (L) { if (Overlay.TryGetValue(p, out var cur) && cur == e) Overlay.Remove(p); }
                Complete(e, false);
            }
        }
    }

    /// <summary>Persists on the calling thread and returns the result (waits for the entry that replaced it, if any).</summary>
    private static bool PersistNow(string p, Pend e)
    {
        var ok = false; var done = new ManualResetEventSlim(false);
        Await(e, r => { ok = r; done.Set(); });
        Persist(p, e);
        return done.Wait(30000) && ok;
    }

    /// <summary>Size of a file as the game must see it (staged entry first, else disk); -1 when it does not exist.</summary>
    private static long SizeOf(string p)
    {
        lock (L) { if (Overlay.TryGetValue(p, out var e)) return e.Bytes == null ? -1 : e.Bytes.Length; }
        try { var fi = new FileInfo(p); return fi.Exists ? fi.Length : -1; } catch { return -1; }
    }

    private static long TimeOf(string p)
    {
        DateTime utc;
        lock (L) { if (Overlay.TryGetValue(p, out var e)) return e.Bytes == null ? 0 : new DateTimeOffset(e.Utc).ToUnixTimeSeconds(); }
        try { if (!File.Exists(p)) return 0; utc = File.GetLastWriteTimeUtc(p); } catch { return 0; }
        return new DateTimeOffset(utc).ToUnixTimeSeconds();
    }

    /// <summary>The whole content as the game must see it; null when the file does not exist.</summary>
    private static byte[]? ReadAll(string p)
    {
        lock (L) { if (Overlay.TryGetValue(p, out var e)) return e.Bytes; }
        try { return File.Exists(p) ? File.ReadAllBytes(p) : null; } catch (FileNotFoundException) { return null; } catch (DirectoryNotFoundException) { return null; }
    }

    public static long FileExists(long[] r) { var p = P(r[1]); return p != null && SizeOf(p) >= 0 ? 1 : 0; }

    // "Stop syncing with the cloud, keep the local file": nothing is synced here, so only the legacy result remains (true when the file exists).
    public static long FileForget(long[] r) => FileExists(r);

    public static long GetFileSize(long[] r)
    {
        var p = P(r[1]);
        return p == null ? 0 : (int)Math.Min(Math.Max(0, SizeOf(p)), int.MaxValue);
    }

    public static long GetFileTimestamp(long[] r)
    {
        var p = P(r[1]);
        return p == null ? 0 : TimeOf(p);
    }

    public static long FileRead(long[] r)
    {
        var p = P(r[1]); var buf = (IntPtr)r[2]; var cub = (int)r[3];
        if (p == null || buf == IntPtr.Zero || cub <= 0) return 0;
        try
        {
            var data = ReadAll(p);
            if (data == null) return 0;
            var n = Math.Min(data.Length, cub);
            if (n > 0) Marshal.Copy(data, 0, buf, n);
            return n;
        }
        catch (Exception ex) { Log.W("RemoteStorage FileRead " + N.ReadStr(r[1]) + ": " + ex.Message); return 0; }
    }

    private static byte[]? Copy(string? name, IntPtr data, int cub)
    {
        if (cub < 0 || (cub > 0 && data == IntPtr.Zero)) { Log.W("RemoteStorage write rejected: '" + name + "' cub=" + cub); return null; }
        var bytes = new byte[cub];
        if (cub > 0) Marshal.Copy(data, bytes, 0, cub);
        return bytes;
    }

    /// <summary>Synchronous write (FileWrite, closing a stream): staged, then persisted on the calling thread.</summary>
    private static bool Write(string? name, byte[]? bytes)
    {
        if (bytes == null) return false;
        var p = Resolve(_remote, name);
        if (p == null) { Log.W("RemoteStorage write rejected: '" + name + "' cub=" + bytes.Length); return false; }
        return PersistNow(p, Stage(p, bytes));
    }

    public static long FileWrite(long[] r) { var name = N.ReadStr(r[1]); return Write(name, Copy(name, (IntPtr)r[2], (int)r[3])) ? 1 : 0; }

    /// <summary>SteamAPICall_t FileWriteAsync(name, data, cub): the data is staged at once and the call completes (1331) from the write lane after the file is persisted; a rejected write completes with a failure.</summary>
    public static long FileWriteAsync(long[] r)
    {
        var name = N.ReadStr(r[1]);
        var bytes = Copy(name, (IntPtr)r[2], (int)(uint)r[3]);
        var p = bytes == null ? null : Resolve(_remote, name);
        var call = Hub.NewCall();
        if (p == null) { if (bytes != null) Log.W("RemoteStorage write rejected: '" + name + "' cub=" + bytes.Length); Hub.CompleteCall(call, 1331, BitConverter.GetBytes(2)); return (long)call; }
        var e = Stage(p, bytes);
        Await(e, ok => Hub.CompleteCall(call, 1331, BitConverter.GetBytes(ok ? 1 : 2)));
        StoreLane.Enqueue(() => Persist(p, e));
        return (long)call;
    }

    /// <summary>Stages a delete tombstone (the file is gone for every read at once) and persists it on the write lane.</summary>
    public static long FileDelete(long[] r)
    {
        var p = P(r[1]);
        if (p == null || SizeOf(p) < 0) return 0;
        var e = Stage(p, null);
        StoreLane.Enqueue(() => Persist(p, e));
        return 1;
    }

    /// <summary>The files GetFileCount and GetFileNameAndSize enumerate: everything under the remote folder except *.tmp, plus staged writes, minus staged deletes; ordered by relative path.</summary>
    private static List<string> Files()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_remote.Length != 0 && Directory.Exists(_remote))
        {
            var prefix = _remote.TrimEnd('\\') + "\\";
            foreach (var f in Directory.EnumerateFiles(_remote, "*", SearchOption.AllDirectories))
                if (!f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                { var rel = f.Substring(prefix.Length).Replace('\\', '/'); names[rel] = rel; }
        }
        lock (L) foreach (var e in Overlay.Values) { if (e.Bytes == null) names.Remove(e.Rel); else names[e.Rel] = e.Rel; }
        var list = names.Values.ToList();
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    public static long GetFileCount(long[] r)
    {
        try { return Files().Count; }
        catch { return 0; }
    }

    /// <summary>ISteamRemoteStorage::GetFileNameAndSize(int iFile, int32* pnFileSizeInBytes): const char* name (cached native string), size written through r[2].</summary>
    public static long GetFileNameAndSize(long[] r)
    {
        var size = 0;
        long ret = 0;
        try
        {
            var i = (int)r[1];
            var files = Files();
            if (i >= 0 && i < files.Count)
            {
                var p = Resolve(_remote, files[i]);
                if (p != null)
                {
                    size = (int)Math.Min(Math.Max(0, SizeOf(p)), int.MaxValue);
                    ret = (long)N.Str(files[i]);
                }
            }
        }
        catch { size = 0; ret = 0; }
        if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], size);
        return ret;
    }

    // ---- quota, async read, write streams, enumerations ----

    /// <summary>bool GetQuota(int32|uint64* total, int32|uint64* available): 1 GiB minus what is stored.</summary>
    private static long GetQuota(IntPtr total, IntPtr available, bool wide)
    {
        const long Total = 1L << 30;
        long used = 0;
        try { foreach (var f in Files()) { var p = Resolve(_remote, f); if (p != null) used += Math.Max(0, SizeOf(p)); } } catch { }
        var free = Math.Max(0, Total - used);
        if (total != IntPtr.Zero) { if (wide) Marshal.WriteInt64(total, Total); else Marshal.WriteInt32(total, (int)Total); }
        if (available != IntPtr.Zero) { if (wide) Marshal.WriteInt64(available, free); else Marshal.WriteInt32(available, (int)free); }
        return 1;
    }

    /// <summary>SteamAPICall_t FileReadAsync(file, offset, cub): invalid call (0) for cub 0, a bad name, a missing file, a range outside the file or a read of the same file still pending.</summary>
    private static long ReadAsync(IfaceObj o, string name, uint offset, uint cub)
    {
        var p = Resolve(_remote, name);
        if (cub == 0 || cub > int.MaxValue || p == null) return 0;
        lock (L) { if (Reading.Contains(p)) return 0; }
        byte[] bytes;
        try
        {
            var len = SizeOf(p);
            if (len < 0 || offset >= len || cub > len - offset) return 0;
            bytes = new byte[cub];
            byte[]? staged; lock (L) staged = Overlay.TryGetValue(p, out var pe) ? pe.Bytes : null;
            if (staged != null) Array.Copy(staged, offset, bytes, 0, cub);
            else using (var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { f.Seek(offset, SeekOrigin.Begin); var n = 0; while (n < bytes.Length) { var k = f.Read(bytes, n, bytes.Length - n); if (k <= 0) break; n += k; } }
        }
        catch (Exception ex) { Log.W("RemoteStorage FileReadAsync " + name + ": " + ex.Message); return 0; }
        var call = Hub.NewCall(o.Gs);
        lock (L) { Reading.Add(p); Reads[call] = new Async { Bytes = bytes }; ReadFile[call] = p; }
        Hub.CompleteCall(call, 1332, N.Struct(24, b => { N.W64(b, 0, call); N.W32(b, 8, 1); N.W32(b, 12, (int)offset); N.W32(b, 16, (int)cub); }));   // RemoteStorageFileReadAsyncComplete_t
        return (long)call;
    }

    /// <summary>bool FileReadAsyncComplete(call, buffer, cub): copies the bytes once; false for an unknown handle or a NULL buffer (the handle is consumed either way).</summary>
    private static long ReadAsyncComplete(ulong call, IntPtr buf, uint cub)
    {
        Async? a;
        lock (L)
        {
            if (!Reads.TryGetValue(call, out a)) return 0;
            Reads.Remove(call);
            if (ReadFile.TryGetValue(call, out var f)) { Reading.Remove(f); ReadFile.Remove(call); }
        }
        if (buf == IntPtr.Zero) return 0;
        var n = (int)Math.Min(cub, (uint)a.Bytes.Length);
        if (n > 0) Marshal.Copy(a.Bytes, 0, buf, n);
        return 1;
    }

    private static long WriteChunk(ulong handle, IntPtr data, int cub)
    {
        if (cub < 0 || (cub > 0 && data == IntPtr.Zero)) return 0;
        var b = new byte[cub];
        if (cub > 0) Marshal.Copy(data, b, 0, cub);
        lock (L) { if (!Streams.TryGetValue(handle, out var s)) return 0; s.Data.AddRange(b); return 1; }
    }

    private static long CloseStream(ulong handle)
    {
        Stream? s;
        lock (L) { if (!Streams.TryGetValue(handle, out s)) return 0; Streams.Remove(handle); }
        return Write(s.Name, s.Data.ToArray()) ? 1 : 0;
    }

    /// <summary>A call completed with an OK result that lists no files (struct of 416 bytes: eResult, results returned, total, 50 ids).</summary>
    private static long EmptyEnumeration(IfaceObj o, int id)
    {
        var c = Hub.NewCall(o.Gs); Hub.CompleteCall(c, id, N.Struct(416, b => N.W32(b, 0, 1)));
        return (long)c;
    }

    // ---- shared files (UGC handles): FileShare, UGCDownload, UGCRead and the cache accessors ----

    private const ulong InvalidHandle = ulong.MaxValue;   // k_UGCHandleInvalid
    private const int EOk = 1, EFail = 2, ENoConnection = 3, EFileNotFound = 9, ELimitExceeded = 25;
    /// <summary>Largest file FileShare sends and UGCDownload accepts.</summary>
    internal const int MaxShared = 16 * 1024 * 1024;
    private const int MaxNameBytes = 259;   // m_rgchFilename[260] keeps a NUL

    /// <summary>One lane of background work: a lazily started thread running its queue in order.</summary>
    private sealed class Lane
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = new System.Collections.Concurrent.BlockingCollection<Action>();
        private readonly string _name;
        private int _started;
        public Lane(string name) { _name = name; }

        public void Enqueue(Action work)
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
                new Thread(() => { foreach (var w in _work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("RemoteStorage " + _name + " work failed: " + ex.Message); } } }) { IsBackground = true, Name = _name }.Start();
            _work.Add(work);
        }

        public bool Flush(int timeoutMs)
        {
            if (Volatile.Read(ref _started) == 0) return true;
            var done = new ManualResetEventSlim(false); Enqueue(done.Set); return done.Wait(timeoutMs);
        }

        public void Drain() { Flush(10000); }
    }

    // Uploads and downloads run on separate lanes so a slow upload never delays the downloads of other handles.
    private static readonly Lane UploadLane = new Lane("skynet-rs-up"), DownloadLane = new Lane("skynet-rs-down");

    /// <summary>The server round trip (method, path, body -> HTTP status and parsed JSON; status 0 = no answer). A self-test replaces it.</summary>
    internal static Func<string, string, object?, (int Status, object? Body)> Server = (method, path, body) =>
    {
        var t = Srv.Call(method, path, body, 30000, out var st);
        if (t == null) return (0, null);
        return (st, st / 100 == 2 ? J.Parse(t) ?? new Dictionary<string, object>() : null);
    };

    /// <summary>Blocks until everything queued so far ran (self-test).</summary>
    internal static void Drain() { StoreLane.Drain(); UploadLane.Drain(); DownloadLane.Drain(); }

    private static readonly object UL = new object();
    private static readonly Dictionary<ulong, List<ulong>> Waiting = new Dictionary<ulong, List<ulong>>();   // handle being downloaded -> the calls waiting for it
    private static readonly Dictionary<ulong, long> Cursors = new Dictionary<ulong, long>();   // read position of the versions of UGCRead without an offset

    private sealed class Entry { public ulong Handle, Owner; public uint App; public int Size; public string Name = "", Sha256 = ""; public string Bin = ""; }

    private static bool Valid(ulong handle) => handle != 0 && handle != InvalidHandle;

    /// <summary>The cache is per server: handles are only unique within one server (and one database), so another server must never be served from it.</summary>
    private static string CacheDir()
    {
        var id = (Srv.C.Server ?? "").Trim().TrimEnd('/').ToLowerInvariant();
        using (var sha = SHA256.Create())
            return N.DataPath("ugc", BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(id))).Replace("-", "").ToLowerInvariant().Substring(0, 16));
    }

    /// <summary>The cached entry of a handle: a sidecar and a content file of the size it states; anything else is ignored.</summary>
    private static Entry? LoadEntry(ulong handle)
    {
        if (!Valid(handle)) return null;
        try
        {
            var dir = CacheDir();
            var meta = Path.Combine(dir, handle.ToString() + ".json");
            var bin = Path.Combine(dir, handle.ToString() + ".bin");
            if (!File.Exists(meta) || !File.Exists(bin)) return null;
            var o = J.Parse(File.ReadAllText(meta, Encoding.UTF8));
            if (o == null || J.U64(o, "handle") != handle) return null;
            var e = new Entry { Handle = handle, Owner = J.U64(o, "owner"), App = (uint)J.U64(o, "app"), Size = J.I(o, "size"), Name = J.S(o, "name"), Sha256 = J.S(o, "sha256"), Bin = bin };
            return e.Size >= 0 && new FileInfo(bin).Length == e.Size ? e : null;
        }
        catch { return null; }
    }

    private static List<ulong> CachedHandles()
    {
        var list = new List<ulong>();
        try
        {
            var dir = CacheDir();
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
                    if (ulong.TryParse(Path.GetFileNameWithoutExtension(f), out var h) && LoadEntry(h) != null) list.Add(h);
        }
        catch { }
        list.Sort();
        return list;
    }

    private static string Sha256Hex(byte[] data)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>Writes the content, then the sidecar (the commit marker), each through a temporary file; the file names come from the handle only.</summary>
    private static bool StoreEntry(ulong handle, byte[] content, string name, uint app, ulong owner, string sha256)
    {
        if (!Valid(handle)) return false;
        try
        {
            var dir = CacheDir();
            Directory.CreateDirectory(dir);
            var bin = Path.Combine(dir, handle.ToString() + ".bin");
            var meta = Path.Combine(dir, handle.ToString() + ".json");
            File.WriteAllBytes(bin + ".tmp", content);
            if (File.Exists(bin)) File.Delete(bin);
            File.Move(bin + ".tmp", bin);
            var json = J.Dump(new Dictionary<string, object> { ["handle"] = handle.ToString(), ["owner"] = owner.ToString(), ["app"] = app, ["size"] = content.Length, ["name"] = name, ["sha256"] = sha256 });
            File.WriteAllText(meta + ".tmp", json, new UTF8Encoding(false));
            if (File.Exists(meta)) File.Delete(meta);
            File.Move(meta + ".tmp", meta);
            return true;
        }
        catch (Exception ex) { Log.W("RemoteStorage ugc cache " + handle + " failed: " + ex.Message); return false; }
    }

    /// <summary>The UTF-8 bytes of a name cut to the 259 bytes a char[260] keeps, never inside a character.</summary>
    private static byte[] NameBytes(string name)
    {
        var b = Encoding.UTF8.GetBytes(name ?? "");
        var len = Math.Min(b.Length, MaxNameBytes);
        if (len < b.Length) while (len > 0 && (b[len] & 0xC0) == 0x80) len--;
        var r = new byte[len];
        Array.Copy(b, r, len);
        return r;
    }

    /// <summary>RemoteStorageFileShareResult_t (280 bytes): eResult @0, handle @8, name @16.</summary>
    private static byte[] ShareResult(int result, ulong handle, string name) => N.Struct(280, b => { N.W32(b, 0, result); N.W64(b, 8, handle); var n = NameBytes(name); Array.Copy(n, 0, b, 16, n.Length); });

    /// <summary>RemoteStorageDownloadUGCResult_t (296 bytes): eResult @0, handle @8, app @16, size @20, name @24, owner @288.</summary>
    private static byte[] DownloadResult(int result, ulong handle, Entry? e) => N.Struct(296, b =>
    {
        N.W32(b, 0, result); N.W64(b, 8, handle);
        if (e == null) return;
        N.W32(b, 16, (int)e.App); N.W32(b, 20, e.Size);
        var n = NameBytes(e.Name); Array.Copy(n, 0, b, 24, n.Length);
        N.W64(b, 288, e.Owner);
    });

    /// <summary>SteamAPICall_t FileShare(name): shares the file as it is, completing RemoteStorageFileShareResult_t (1307) once the server holds a snapshot; 0 for a bad name.</summary>
    private static long ShareFile(IfaceObj o, string name)
    {
        var p = Resolve(_remote, name);
        if (p == null) return 0;
        var call = Hub.NewCall(o.Gs);
        var len = SizeOf(p);
        if (len < 0) { Hub.CompleteCall(call, 1307, ShareResult(EFileNotFound, InvalidHandle, name)); return (long)call; }
        if (len > MaxShared) { Hub.CompleteCall(call, 1307, ShareResult(ELimitExceeded, InvalidHandle, name)); return (long)call; }
        UploadLane.Enqueue(() =>
        {
            byte[]? bytes;
            try { bytes = ReadAll(p); }
            catch (Exception ex) { Log.W("RemoteStorage share " + name + ": " + ex.Message); bytes = null; }
            if (bytes == null) { Hub.CompleteCall(call, 1307, ShareResult(EFileNotFound, InvalidHandle, name)); return; }
            if (bytes.Length > MaxShared) { Hub.CompleteCall(call, 1307, ShareResult(ELimitExceeded, InvalidHandle, name)); return; }
            var res = Server("POST", "api/storage/files/share", new Dictionary<string, object> { ["FileName"] = name, ["ContentBase64"] = Convert.ToBase64String(bytes) });
            var handle = res.Status / 100 == 2 ? J.U64(res.Body, "Handle") : 0;
            var result = res.Status == 0 ? ENoConnection : res.Status == 413 ? ELimitExceeded : res.Status / 100 == 2 && Valid(handle) ? EOk : EFail;
            if (result != EOk) handle = InvalidHandle;
            else StoreEntry(handle, bytes, name, Srv.C.AppId, Srv.SelfId, Sha256Hex(bytes));   // the owner's own download of the handle is then a local hit
            Log.W("RemoteStorage share " + name + " " + bytes.Length + " bytes -> " + (result == EOk ? handle.ToString() : "result " + result));
            Hub.CompleteCall(call, 1307, ShareResult(result, handle, name));
        });
        return (long)call;
    }

    /// <summary>SteamAPICall_t UGCDownload(handle): completes RemoteStorageDownloadUGCResult_t (1317); a cached handle completes at once, calls for a handle already being fetched wait for that fetch.</summary>
    private static long UgcDownload(IfaceObj o, ulong handle)
    {
        if (!Valid(handle)) return 0;
        var call = Hub.NewCall(o.Gs);
        var hit = LoadEntry(handle);
        if (hit != null) { Hub.CompleteCall(call, 1317, DownloadResult(EOk, handle, hit)); return (long)call; }
        lock (UL)
        {
            if (Waiting.TryGetValue(handle, out var waiters)) { waiters.Add(call); return (long)call; }
            Waiting[handle] = new List<ulong> { call };
        }
        DownloadLane.Enqueue(() =>
        {
            Entry? e = null;
            var result = EOk;
            // A failure of the fetch must still complete the waiting calls, or later downloads of this handle would wait for ever.
            try { e = LoadEntry(handle); if (e == null) result = Fetch(handle, out e); }
            catch (Exception ex) { Log.W("RemoteStorage ugc download " + handle + ": " + ex.Message); e = null; result = EFail; }
            List<ulong> calls;
            lock (UL) { calls = Waiting[handle]; Waiting.Remove(handle); }
            Log.W("RemoteStorage ugc download " + handle + " -> " + result + " " + (e?.Size ?? 0) + " bytes");
            foreach (var c in calls) Hub.CompleteCall(c, 1317, DownloadResult(result, handle, result == EOk ? e : null));
        });
        return (long)call;
    }

    /// <summary>GET api/storage/ugc/{handle} into the cache; the server's answer is checked before anything is written.</summary>
    private static int Fetch(ulong handle, out Entry? entry)
    {
        entry = null;
        var res = Server("GET", "api/storage/ugc/" + handle, null);
        if (res.Status == 0) return ENoConnection;
        if (res.Status == 404) return EFileNotFound;
        if (res.Status / 100 != 2 || J.U64(res.Body, "Handle") != handle) return EFail;
        var b64 = J.S(res.Body, "ContentBase64");
        if (b64.Length > (MaxShared + 2) / 3 * 4) return EFail;
        byte[] content;
        try { content = Convert.FromBase64String(b64); } catch (FormatException) { return EFail; }
        var sha = J.S(res.Body, "Sha256").ToLowerInvariant();
        if (content.Length > MaxShared || content.Length != J.I(res.Body, "Size") || (sha.Length > 0 && sha != Sha256Hex(content))) return EFail;
        var name = J.S(res.Body, "FileName");
        if (!StoreEntry(handle, content, name, (uint)J.U64(res.Body, "AppId"), J.U64(res.Body, "OwnerSteamId"), Sha256Hex(content))) return EFail;
        entry = LoadEntry(handle);
        return entry == null ? EFail : EOk;
    }

    /// <summary>bool GetUGCDownloadProgress(handle, downloaded*, expected*): true only while the download runs (0 of an unknown total); a cached file reports its size and false.</summary>
    private static long UgcProgress(ulong handle, IntPtr downloaded, IntPtr expected)
    {
        bool pending; int size = 0;
        lock (UL) pending = Waiting.ContainsKey(handle);
        if (!pending) size = LoadEntry(handle)?.Size ?? 0;
        if (downloaded != IntPtr.Zero) Marshal.WriteInt32(downloaded, size);
        if (expected != IntPtr.Zero) Marshal.WriteInt32(expected, size);
        return pending ? 1 : 0;
    }

    /// <summary>bool GetUGCDetails(handle, app*, name**, size*, owner*): the metadata of a downloaded (or own shared) handle; false and nothing written otherwise.</summary>
    private static long UgcDetails(ulong handle, IntPtr app, IntPtr name, IntPtr size, IntPtr owner)
    {
        var e = LoadEntry(handle);
        if (e == null) return 0;
        if (app != IntPtr.Zero) Marshal.WriteInt32(app, (int)e.App);
        if (name != IntPtr.Zero) Marshal.WriteIntPtr(name, N.Str(e.Name));
        if (size != IntPtr.Zero) Marshal.WriteInt32(size, e.Size);
        if (owner != IntPtr.Zero) Marshal.WriteInt64(owner, unchecked((long)e.Owner));
        return 1;
    }

    /// <summary>
    /// int32 UGCRead(handle, buffer, cub[, offset[, action]]): bytes read from a downloaded handle, -1 for a handle that is not downloaded. From v009 the read starts at offset;
    /// before that it continues from the position the previous read left, which restarts at 0 once the last byte was read. The action (0 until finished, 1 continue, 2 close)
    /// only decides whether the handle stays open: reads after the end or a close are still served from the cache, which is persistent.
    /// </summary>
    private static long UgcRead(ulong handle, IntPtr buf, int cub, bool withOffset, uint offset, int action)
    {
        var e = LoadEntry(handle);
        if (e == null) return -1;
        if (buf == IntPtr.Zero || cub <= 0) return 0;
        long pos;
        if (withOffset) pos = offset;
        else lock (UL) pos = Cursors.TryGetValue(handle, out var c) ? c : 0;
        var n = pos >= e.Size ? 0 : (int)Math.Min(cub, e.Size - pos);
        if (n > 0)
        {
            try
            {
                var data = new byte[n];
                using (var f = new FileStream(e.Bin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    f.Seek(pos, SeekOrigin.Begin);
                    var got = 0;
                    while (got < n) { var k = f.Read(data, got, n - got); if (k <= 0) break; got += k; }
                    n = got;
                }
                if (n > 0) Marshal.Copy(data, 0, buf, n);
            }
            catch (Exception ex) { Log.W("RemoteStorage UGCRead " + handle + ": " + ex.Message); return -1; }
        }
        if (!withOffset) lock (UL) { if (action == 2 || pos + n >= e.Size) Cursors.Remove(handle); else Cursors[handle] = pos + n; }
        return n;
    }

    /// <summary>ISteamUser::GetUserDataFolder: UTF-8, NUL terminated, no trailing separator.</summary>
    public static long GetUserDataFolder(long[] r)
    {
        var buf = (IntPtr)r[1]; var cub = (int)r[2];
        if (buf == IntPtr.Zero || cub <= 0 || _local.Length == 0) return 0;
        try { Directory.CreateDirectory(Path.Combine(_local, "cfg")); } catch (Exception ex) { Log.W("RemoteStorage local dir: " + ex.Message); }
        var b = Encoding.UTF8.GetBytes(_local.TrimEnd('\\'));
        if (b.Length + 1 > cub) return 0;
        Marshal.Copy(b, 0, buf, b.Length);
        Marshal.WriteByte(buf, b.Length, 0);
        return 1;
    }
}
