using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>ISteamUtils overrides for the avatar images (the other Utils overrides still live inline in Overrides.cs).</summary>
internal static class SteamUtils
{
    /// <summary>bool GetImageSize(int iImage, uint32* pnWidth, uint32* pnHeight)</summary>
    public static long GetImageSize(long[] r)
    {
        var d = Avatars.Side((int)r[1]);
        if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], d);
        if (r[3] != 0) Marshal.WriteInt32((IntPtr)r[3], d);
        return d > 0 ? 1 : 0;
    }

    /// <summary>bool GetImageRGBA(int iImage, uint8* pubDest, int nDestBufferSize): fails when the buffer is smaller than w*h*4.</summary>
    public static long GetImageRGBA(long[] r)
    {
        var b = Avatars.Rgba((int)r[1]);
        if (b == null || r[2] == 0 || (int)r[3] < b.Length) return 0;
        Marshal.Copy(b, 0, (IntPtr)r[2], b.Length);
        return 1;
    }
}
