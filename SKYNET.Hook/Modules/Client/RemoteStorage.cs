using SKYNET.Iface;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>ISteamRemoteStorage and ISteamUser::GetUserDataFolder on local disk: SKYNET\userdata\(accountId)\remote and \local.</summary>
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
        }
        return null;
    }

    private static string _remote = "", _local = "";
    private static readonly object L = new object();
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
        var p = Resolve(_remote, name);
        if (p == null || cub < 0 || (cub > 0 && data == IntPtr.Zero)) { Log.W("RemoteStorage write rejected: '" + name + "' cub=" + cub); return false; }
        var tmp = p + ".tmp";
        lock (L)
        {
            try
            {
                var bytes = new byte[cub];
                if (cub > 0) Marshal.Copy(data, bytes, 0, cub);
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
