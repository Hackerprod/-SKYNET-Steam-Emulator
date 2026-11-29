using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamFriends Get{Small,Medium,Large}FriendAvatar and ISteamUtils GetImageSize/GetImageRGBA, following the legacy flow:
/// an unknown avatar returns -1 and is downloaded (GET api/users/{id}/avatar, PNG) on a worker thread; once decoded the three
/// sizes (32/64/184 RGBA) get stable handles and AvatarImageLoaded_t (334) + PersonaStateChange(avatar) are posted.
/// </summary>
internal static class Avatars
{
    private sealed class Av { public int[] H = new int[3]; public byte[][] Rgba = new byte[3][]; }

    private static readonly int[] Dim = { 32, 64, 184 };
    private static readonly ConcurrentDictionary<ulong, Av> ById = new ConcurrentDictionary<ulong, Av>();
    private static readonly ConcurrentDictionary<int, KeyValuePair<Av, int>> ByHandle = new ConcurrentDictionary<int, KeyValuePair<Av, int>>();
    private static readonly ConcurrentDictionary<ulong, long> Fetching = new ConcurrentDictionary<ulong, long>();   // id -> tick of last failure (0 = in flight)
    private static int _next;

    /// <summary>size: 0 small (32), 1 medium (64), 2 large (184). r[1] = CSteamID.</summary>
    public static long Get(long[] r, int size)
    {
        var id = (ulong)r[1];
        if (id == 65535) id = Srv.SelfId;
        if (ById.TryGetValue(id, out var av)) return av.H[size];
        Request(id);
        return -1;
    }

    public static long GetImageSize(long[] r)
    {
        var ok = ByHandle.TryGetValue((int)r[1], out var e);
        var d = ok ? Dim[e.Value] : 0;
        if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], d);
        if (r[3] != 0) Marshal.WriteInt32((IntPtr)r[3], d);
        return ok ? 1 : 0;
    }

    public static long GetImageRGBA(long[] r)
    {
        if (!ByHandle.TryGetValue((int)r[1], out var e) || r[2] == 0) return 0;
        var b = e.Key.Rgba[e.Value];
        if ((int)r[3] < b.Length) return 0;
        Marshal.Copy(b, 0, (IntPtr)r[2], b.Length);
        return 1;
    }

    private static void Request(ulong id)
    {
        if (id == 0 || !Srv.HasSession) return;
        var now = Environment.TickCount;
        lock (Fetching)
        {
            if (Fetching.TryGetValue(id, out var t) && (t == 0 || now - t < 5000)) return;   // in flight, or failed recently
            Fetching[id] = 0;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var ok = false;
            try { ok = Download(id); }
            catch (Exception ex) { Log.W("avatar " + id + ": " + ex.Message); }
            lock (Fetching) { if (ok) Fetching.TryRemove(id, out var _x); else Fetching[id] = Environment.TickCount | 1; }
        });
    }

    private static bool Download(ulong id)
    {
        var req = (HttpWebRequest)WebRequest.Create(Srv.C.Server.TrimEnd('/') + "/api/users/" + id + "/avatar");
        req.Proxy = null; req.Timeout = 8000; req.ReadWriteTimeout = 8000;
        if (Srv.Token.Length > 0) req.Headers[HttpRequestHeader.Authorization] = "Bearer " + Srv.Token;
        byte[] body;
        using (var resp = (HttpWebResponse)req.GetResponse())
        {
            var ret = resp.Headers["X-SKYNET-Avatar-SteamId"];
            if (!string.IsNullOrEmpty(ret) && (!ulong.TryParse(ret, out var rid) || rid != id)) { Log.W("avatar identity mismatch req=" + id + " got=" + ret); return false; }
            using (var s = resp.GetResponseStream()) using (var ms = new MemoryStream()) { s.CopyTo(ms); body = ms.ToArray(); }
        }
        var rgba = Decode(body);
        var created = false;
        if (!ById.TryGetValue(id, out var av))
        {
            var n = new Av();
            for (var i = 0; i < 3; i++) { n.H[i] = Interlocked.Increment(ref _next); n.Rgba[i] = rgba[i]; }
            av = ById.GetOrAdd(id, n);
            if (av == n) { created = true; for (var i = 0; i < 3; i++) ByHandle[n.H[i]] = new KeyValuePair<Av, int>(n, i); }
        }
        if (!created) for (var i = 0; i < 3; i++) av.Rgba[i] = rgba[i];
        var d = new byte[20];   // AvatarImageLoaded_t { CSteamID id; int image, wide, tall }
        BitConverter.GetBytes(id).CopyTo(d, 0);
        BitConverter.GetBytes(av.H[2]).CopyTo(d, 8);
        BitConverter.GetBytes(Dim[2]).CopyTo(d, 12);
        BitConverter.GetBytes(Dim[2]).CopyTo(d, 16);
        Hub.Post(334, d);
        Hub.Post(304, Hub.Persona(id, 0x40));
        Log.W("avatar loaded id=" + id + " handles=" + av.H[0] + "/" + av.H[1] + "/" + av.H[2] + " src=" + body.Length + "B");
        return true;
    }

    /// <summary>PNG bytes to the three RGBA buffers (32/64/184).</summary>
    public static byte[][] Decode(byte[] png)
    {
        using (var img = new Bitmap(new MemoryStream(png)))
        {
            var o = new byte[3][];
            for (var i = 0; i < 3; i++) o[i] = ToRgba(img, Dim[i]);
            return o;
        }
    }

    /// <summary>Resize to size x size (high quality bicubic, as the legacy ImageHelper) and return RGBA bytes, row-major.</summary>
    public static byte[] ToRgba(Image src, int size)
    {
        using (var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            using (var ia = new ImageAttributes())
            {
                g.CompositingMode = CompositingMode.SourceCopy; g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality; ia.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(src, new Rectangle(0, 0, size, size), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            }
            var bd = bmp.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var o = new byte[size * size * 4];
            try { Marshal.Copy(bd.Scan0, o, 0, o.Length); } finally { bmp.UnlockBits(bd); }
            for (var i = 0; i < o.Length; i += 4) { var b = o[i]; o[i] = o[i + 2]; o[i + 2] = b; }   // BGRA -> RGBA
            return o;
        }
    }
}
