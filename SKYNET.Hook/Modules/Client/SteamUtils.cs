using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>ISteamUtils overrides for the avatar images and the overlay notification settings (the other Utils overrides still live inline in Overrides.cs).</summary>
internal static class SteamUtils
{
    /// <summary>void SetOverlayNotificationPosition(ENotificationPosition): 0-3 corners, other values ignored (as the legacy).</summary>
    public static long SetOverlayNotificationPosition(long[] r) { var p = (int)r[1]; if (p >= 0 && p <= 3) OverlayHost.NotificationPosition = p; return 0; }

    /// <summary>void SetOverlayNotificationInset(int nHorizontalInset, int nVerticalInset)</summary>
    public static long SetOverlayNotificationInset(long[] r) { OverlayHost.InsetX = Math.Max(0, (int)r[1]); OverlayHost.InsetY = Math.Max(0, (int)r[2]); return 0; }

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
