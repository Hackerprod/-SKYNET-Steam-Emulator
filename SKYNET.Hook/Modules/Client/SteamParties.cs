using System.Runtime.InteropServices;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamParties (SteamParties002): there are no party beacons, so every call keeps its default answer (0 / false / no call result) except the two that write an
/// out parameter before returning false, as the legacy steam_api does (tag legacy-steam-api): GetBeaconDetails clears the beacon owner, GetNumAvailableBeaconLocations
/// writes a count of 0. No callbacks (BeaconLocationsUpdated / ActiveBeaconsUpdated are never posted). Client side only.
/// </summary>
internal static class SteamParties
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;
        switch (row.Name)
        {
            case "GetBeaconDetails": return (o, r) => { if (r[2] != 0) Marshal.WriteInt64((IntPtr)r[2], 0); return 0; };               // (beacon, CSteamID* owner, location*, metadata*, size)
            case "GetNumAvailableBeaconLocations": return (o, r) => { if (r[1] != 0) Marshal.WriteInt32((IntPtr)r[1], 0); return 0; };   // (uint32* count)
        }
        return null;
    }
}
