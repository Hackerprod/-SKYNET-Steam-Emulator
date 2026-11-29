using System.Runtime.InteropServices;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamRemotePlay (STEAMREMOTEPLAY_INTERFACE_VERSION001..004). Follows the legacy steam_api SteamRemotePlay (tag legacy-steam-api): there is never a
/// remote play session, so the counts, ids, avatars, invites and input answer 0 / false / "" (the default slots; a CSteamID return is zeroed by the
/// default too). Overridden: BGetSessionClientResolution (writes 0 to both outputs) and CreateMouseCursor (the legacy validation, then a cursor id
/// counting from 1; the legacy also kept the pixels, which nothing ever read). r[0] = this.
/// </summary>
internal static class SteamRemotePlay
{
    private static int _nextCursor;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "BGetSessionClientResolution": return (o, r) => { if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], 0); if (r[3] != 0) Marshal.WriteInt32((IntPtr)r[3], 0); return 0; };
            case "CreateMouseCursor": return (o, r) => CreateCursor((int)r[1], (int)r[2], (int)r[3], (int)r[4], r[5], (int)r[6]);
        }
        return null;
    }

    private static long CreateCursor(int w, int h, int hotX, int hotY, long pixels, int pitch)
    {
        if (w <= 0 || h <= 0 || w > 4096 || h > 4096 || hotX < 0 || hotX >= w || hotY < 0 || hotY >= h || pixels == 0 || pitch < w * 4) return 0;
        if ((long)pitch * h > int.MaxValue) return 0;
        return (uint)Interlocked.Increment(ref _nextCursor);
    }
}
