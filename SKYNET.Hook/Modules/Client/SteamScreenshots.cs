using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamScreenshots (STEAMSCREENSHOTS_INTERFACE_VERSION001..003), every override of the interface in one place. Follows the legacy steam_api
/// SteamScreenshots (tag legacy-steam-api): the screenshots a game hands over are stored under &lt;data dir&gt;\Screenshots\&lt;appid&gt;\ as
/// &lt;handle D10&gt;.png (or the original extension), with an index file screenshots.json that a background writer keeps current
/// (<see cref="CoalescedWriter"/>; bursts of changes coalesce). A handle is returned at once, the file work runs on a pooled thread and ends with
/// ScreenshotReady_t (2301: u32 handle, i32 result 1 = OK / 2 = fail). TriggerScreenshot posts ScreenshotRequested_t (2302, one byte): the game answers
/// by calling WriteScreenshot. HookScreenshots / IsScreenshotsHooked keep the flag. SetLocation / TagUser / TagPublishedFile edit the record of a known
/// handle. Client-only (callbacks go to the client queue). r[0] = this.
/// </summary>
internal static class SteamScreenshots
{
    private sealed class Shot
    {
        public uint Handle, AppId; public string Path = "", Thumb = "", VrPath = ""; public int VrType, Width, Height; public long Created; public string Location = "";
        public List<ulong> Users = new List<ulong>(), Files = new List<ulong>();
    }

    private static readonly object Gate = new object();
    private static readonly Dictionary<uint, Shot> Shots = new Dictionary<uint, Shot>();
    private static uint _next = 1;
    private static bool _loaded, _hooked;
    private static CoalescedWriter? _writer;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;
        switch (row.Name)
        {
            case "WriteScreenshot": return (o, r) => Write(r[1], (uint)r[2], (int)r[3], (int)r[4]);
            case "AddScreenshotToLibrary": return (o, r) => Import(N.ReadStr(r[1]), N.ReadStr(r[2]), (int)r[3], (int)r[4], 0, null);
            case "AddVRScreenshotToLibrary": return (o, r) => Import(N.ReadStr(r[2]), "", 0, 0, (int)r[1], N.ReadStr(r[3]));
            case "TriggerScreenshot": return (o, r) => { Hub.Post(2302, new byte[1]); return 0; };
            case "HookScreenshots": return (o, r) => { _hooked = (byte)r[1] != 0; return 0; };
            case "IsScreenshotsHooked": return (o, r) => _hooked ? 1 : 0;
            case "SetLocation": return (o, r) => Edit((uint)r[1], s => s.Location = N.ReadStr(r[2])) ? 1 : 0;
            case "TagUser": return (o, r) => r[2] != 0 && Edit((uint)r[1], s => { if (!s.Users.Contains((ulong)r[2])) s.Users.Add((ulong)r[2]); }) ? 1 : 0;
            case "TagPublishedFile": return (o, r) => r[2] != 0 && Edit((uint)r[1], s => { if (!s.Files.Contains((ulong)r[2])) s.Files.Add((ulong)r[2]); }) ? 1 : 0;
        }
        return null;
    }

    private static string Root() => N.DataPath("Screenshots", Srv.C.AppId.ToString());
    private static string FileFor(uint h, string ext) => Path.Combine(Root(), h.ToString("D10") + ext);
    private static string SafeExt(string p) { var e = Path.GetExtension(p); return string.IsNullOrWhiteSpace(e) || e.Length > 10 ? ".png" : e; }

    private static long Write(long rgbPtr, uint size, int w, int h)
    {
        if (rgbPtr == 0 || w <= 0 || h <= 0) return 0;
        var need = (long)w * h * 3;
        if (need > size || need > int.MaxValue) return 0;
        var rgb = new byte[need];
        Marshal.Copy((IntPtr)rgbPtr, rgb, 0, rgb.Length);
        var handle = Allocate();
        Work(handle, () => { var p = FileFor(handle, ".png"); SaveRgb(p, rgb, w, h); Add(new Shot { Handle = handle, Path = p, Width = w, Height = h }); });
        return handle;
    }

    /// <summary>AddScreenshotToLibrary (file, thumbnail, w, h) and AddVRScreenshotToLibrary (file, VR file; the size is read from the image).</summary>
    private static long Import(string file, string thumb, int w, int h, int vrType, string? vrFile)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return 0;
        if (vrFile != null && (string.IsNullOrWhiteSpace(vrFile) || !File.Exists(vrFile))) return 0;
        var handle = Allocate();
        Work(handle, () =>
        {
            var s = new Shot { Handle = handle, Path = FileFor(handle, SafeExt(file)), Width = w, Height = h, VrType = vrType };
            File.Copy(Path.GetFullPath(file), s.Path, true);
            if (!string.IsNullOrWhiteSpace(thumb) && File.Exists(thumb)) { s.Thumb = FileFor(handle, ".thumb" + SafeExt(thumb)); File.Copy(Path.GetFullPath(thumb), s.Thumb, true); }
            if (vrFile != null)
            {
                s.VrPath = FileFor(handle, ".vr" + SafeExt(vrFile)); File.Copy(Path.GetFullPath(vrFile), s.VrPath, true);
                using (var img = Image.FromFile(s.Path)) { s.Width = img.Width; s.Height = img.Height; }
            }
            Add(s);
        });
        return handle;
    }

    /// <summary>Runs the file work off the game thread and ends with ScreenshotReady_t (2301).</summary>
    private static void Work(uint handle, Action work) => ThreadPool.QueueUserWorkItem(_ =>
    {
        var ok = true;
        try { Directory.CreateDirectory(Root()); work(); }
        catch (Exception ex) { ok = false; Log.W("screenshot " + handle + " failed: " + ex.Message); }
        Hub.Post(2301, N.Struct(8, b => { N.W32(b, 0, (int)handle); N.W32(b, 4, ok ? 1 : 2); }));
    });

    private static void SaveRgb(string path, byte[] rgb, int w, int h)
    {
        var src = w * 3; var stride = (src + 3) & ~3;   // 24 bpp rows are padded to 4 bytes
        var bgr = new byte[stride * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var s = y * src + x * 3; var d = y * stride + x * 3;
                bgr[d] = rgb[s + 2]; bgr[d + 1] = rgb[s + 1]; bgr[d + 2] = rgb[s];
            }
        var pin = GCHandle.Alloc(bgr, GCHandleType.Pinned);
        try { using (var bmp = new Bitmap(w, h, stride, PixelFormat.Format24bppRgb, pin.AddrOfPinnedObject())) bmp.Save(path, ImageFormat.Png); }
        finally { pin.Free(); }
    }

    // ---- records and the index file ----

    private static void Load()   // under Gate
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var p = Path.Combine(Root(), "screenshots.json");
            if (!File.Exists(p)) return;
            if (!(J.Parse(File.ReadAllText(p)) is System.Collections.IEnumerable list)) return;
            foreach (var e in list)
            {
                var h = (uint)J.U64(e, "Handle"); if (h == 0) continue;
                var s = new Shot
                {
                    Handle = h, AppId = (uint)J.U64(e, "AppId"), Path = J.S(e, "Path"), Thumb = J.S(e, "ThumbnailPath"), VrPath = J.S(e, "VrPath"), VrType = J.I(e, "VrType"),
                    Width = J.I(e, "Width"), Height = J.I(e, "Height"), Created = (long)J.U64(e, "CreatedAtUnix"), Location = J.S(e, "Location"),
                };
                foreach (var u in J.L(e, "TaggedUsers")) if (ulong.TryParse(u.ToString(), out var id)) s.Users.Add(id);
                foreach (var u in J.L(e, "PublishedFiles")) if (ulong.TryParse(u.ToString(), out var id)) s.Files.Add(id);
                Shots[h] = s;
            }
            if (Shots.Count > 0) _next = Shots.Keys.Max() + 1;
        }
        catch (Exception ex) { Log.W("screenshot index load failed: " + ex.Message); }
    }

    private static uint Allocate()
    {
        lock (Gate)
        {
            Load();
            while (_next == 0 || Shots.ContainsKey(_next)) _next++;
            return _next++;
        }
    }

    private static void Add(Shot s) { lock (Gate) { s.AppId = Srv.C.AppId; s.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); Shots[s.Handle] = s; Persist(); } }

    private static bool Edit(uint h, Action<Shot> edit)
    {
        lock (Gate)
        {
            Load();
            if (!Shots.TryGetValue(h, out var s)) return false;
            edit(s); Persist();
            return true;
        }
    }

    private static void Persist() { _writer ??= new CoalescedWriter(Path.Combine(Root(), "screenshots.json"), Render); _writer.MarkDirty(); }

    private static string Render()
    {
        List<object> snapshot;
        lock (Gate)
            snapshot = Shots.Values.OrderBy(s => s.Handle).Select(s => (object)new Dictionary<string, object>
            {
                ["Handle"] = s.Handle, ["AppId"] = s.AppId, ["Path"] = s.Path, ["ThumbnailPath"] = s.Thumb, ["VrPath"] = s.VrPath, ["VrType"] = s.VrType, ["Width"] = s.Width,
                ["Height"] = s.Height, ["CreatedAtUnix"] = s.Created, ["Location"] = s.Location, ["TaggedUsers"] = s.Users.ToList(), ["PublishedFiles"] = s.Files.ToList(),
            }).ToList();
        return J.Dump(snapshot);   // serialised outside the lock
    }
}
