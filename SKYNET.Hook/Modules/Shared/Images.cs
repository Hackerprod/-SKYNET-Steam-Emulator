using System.Collections.Concurrent;

namespace SKYNET.Hook;

/// <summary>
/// Process-wide registry of RGBA images behind the int handles of ISteamFriends avatars and ISteamUserStats achievement icons;
/// ISteamUtils GetImageSize/GetImageRGBA read it. One counter, so a handle never means two images; 0 and -1 are never allocated.
/// </summary>
internal static class Images
{
    private sealed class Img { public int W, H; public byte[] Rgba = null!; }

    private static readonly ConcurrentDictionary<int, Img> ByHandle = new ConcurrentDictionary<int, Img>();
    private static int _next;

    public static int Alloc(int w, int h, byte[] rgba)
    {
        var h2 = Interlocked.Increment(ref _next);
        ByHandle[h2] = new Img { W = w, H = h, Rgba = rgba };
        return h2;
    }

    /// <summary>Replace the pixels behind an existing handle (an avatar that changed keeps its handles).</summary>
    public static void Replace(int handle, int w, int h, byte[] rgba) => ByHandle[handle] = new Img { W = w, H = h, Rgba = rgba };

    public static bool TryGet(int handle, out int w, out int h, out byte[] rgba)
    {
        if (ByHandle.TryGetValue(handle, out var i)) { w = i.W; h = i.H; rgba = i.Rgba; return true; }
        w = h = 0; rgba = new byte[0];
        return false;
    }
}
