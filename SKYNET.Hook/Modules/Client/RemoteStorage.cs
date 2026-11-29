using SKYNET.Iface;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// ISteamRemoteStorage (every version) and ISteamUser::GetUserDataFolder on local disk: SKYNET\userdata\(accountId)\remote and \local, following the legacy
/// SteamRemoteStorage (tag legacy-steam-api) without its cloud sync (the files are persisted by definition):
///  - cloud is always enabled for the account and the app, the quota is 1 GiB total minus the bytes stored (int32 or uint64 outputs by version), FilePersisted = the file exists,
///    sync platforms are remembered per file (default all);
///  - FileReadAsync reads the range at once and completes RemoteStorageFileReadAsyncComplete_t (1332), FileReadAsyncComplete copies the bytes out once;
///  - a write stream buffers its chunks and writes the file when it is closed; BeginFileWriteBatch / EndFileWriteBatch only track the batch state;
///  - the published-file enumerations complete with an empty OK result (there is no Workshop through this interface); everything else of the pre-UGC Workshop API stays default.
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
    }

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

    public static long FileExists(long[] r) { var p = P(r[1]); return p != null && File.Exists(p) ? 1 : 0; }

    // "Stop syncing with the cloud, keep the local file": nothing is synced here, so only the legacy result remains (true when the file exists).
    public static long FileForget(long[] r) => FileExists(r);

    public static long GetFileSize(long[] r)
    {
        var p = P(r[1]);
        try { return p != null && File.Exists(p) ? (int)Math.Min(new FileInfo(p).Length, int.MaxValue) : 0; } catch { return 0; }
    }

    public static long GetFileTimestamp(long[] r)
    {
        var p = P(r[1]);
        try { return p != null && File.Exists(p) ? new DateTimeOffset(File.GetLastWriteTimeUtc(p)).ToUnixTimeSeconds() : 0; } catch { return 0; }
    }

    public static long FileRead(long[] r)
    {
        var p = P(r[1]); var buf = (IntPtr)r[2]; var cub = (int)r[3];
        if (p == null || buf == IntPtr.Zero || cub <= 0) return 0;
        try
        {
            byte[] data;
            lock (L) { if (!File.Exists(p)) return 0; data = File.ReadAllBytes(p); }
            var n = Math.Min(data.Length, cub);
            if (n > 0) Marshal.Copy(data, 0, buf, n);
            return n;
        }
        catch (Exception ex) { Log.W("RemoteStorage FileRead " + N.ReadStr(r[1]) + ": " + ex.Message); return 0; }
    }

    private static bool Write(string? name, IntPtr data, int cub)
    {
        if (cub < 0 || (cub > 0 && data == IntPtr.Zero)) { Log.W("RemoteStorage write rejected: '" + name + "' cub=" + cub); return false; }
        var bytes = new byte[cub];
        if (cub > 0) Marshal.Copy(data, bytes, 0, cub);
        return Write(name, bytes);
    }

    private static bool Write(string? name, byte[] bytes)
    {
        var p = Resolve(_remote, name);
        var cub = bytes.Length;
        if (p == null) { Log.W("RemoteStorage write rejected: '" + name + "' cub=" + cub); return false; }
        var tmp = p + ".tmp";
        lock (L)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(p)) File.Replace(tmp, p, null); else File.Move(tmp, p);
                Log.W("RemoteStorage write " + name + " " + cub + " bytes");
                return true;
            }
            catch (Exception ex)
            {
                Log.W("RemoteStorage write " + name + " failed: " + ex.Message);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return false;
            }
        }
    }

    public static long FileWrite(long[] r) => Write(N.ReadStr(r[1]), (IntPtr)r[2], (int)r[3]) ? 1 : 0;

    public static long FileWriteAsync(long[] r)
    {
        var ok = Write(N.ReadStr(r[1]), (IntPtr)r[2], (int)(uint)r[3]);
        var call = Hub.NewCall();
        Hub.CompleteCall(call, 1331, BitConverter.GetBytes(ok ? 1 : 2));
        return (long)call;
    }

    public static long FileDelete(long[] r)
    {
        var p = P(r[1]);
        if (p == null) return 0;
        lock (L)
        {
            try { if (!File.Exists(p)) return 0; File.Delete(p); Log.W("RemoteStorage delete " + N.ReadStr(r[1])); return 1; }
            catch (Exception ex) { Log.W("RemoteStorage delete failed: " + ex.Message); return 0; }
        }
    }

    /// <summary>The files GetFileCount and GetFileNameAndSize enumerate: everything under the remote folder except *.tmp, ordered by relative path.</summary>
    private static List<string> Files()
    {
        var list = new List<string>();
        if (_remote.Length == 0 || !Directory.Exists(_remote)) return list;
        var prefix = _remote.TrimEnd('\\') + "\\";
        foreach (var f in Directory.EnumerateFiles(_remote, "*", SearchOption.AllDirectories))
            if (!f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                list.Add(f.Substring(prefix.Length).Replace('\\', '/'));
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
                    try { size = File.Exists(p) ? (int)Math.Min(new FileInfo(p).Length, int.MaxValue) : 0; } catch { size = 0; }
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
        try { foreach (var f in Files()) { var p = Resolve(_remote, f); if (p != null && File.Exists(p)) used += new FileInfo(p).Length; } } catch { }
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
            if (!File.Exists(p)) return 0;
            var len = new FileInfo(p).Length;
            if (offset >= len || cub > len - offset) return 0;
            bytes = new byte[cub];
            using (var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { f.Seek(offset, SeekOrigin.Begin); var n = 0; while (n < bytes.Length) { var k = f.Read(bytes, n, bytes.Length - n); if (k <= 0) break; n += k; } }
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
