using System.Runtime.InteropServices;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamController (SteamController001..008 and the old STEAMCONTROLLER_INTERFACE_VERSION), every override of the interface in one place. Follows the
/// legacy steam_api SteamController (tag legacy-steam-api), which only kept constants: no controller is ever connected, every action handle is 0 and
/// every other method answers 0 / "" / void (what the default slot does), so those stay default slots.
///  - Init / Shutdown / ShowBindingPanel = true (legacy constants).
///  - GetControllerBindingRevision writes 0 to both outputs and returns false.
///  - GetDigitalActionData (2 bytes), GetAnalogActionData (13 bytes) and GetMotionData (40 bytes) return their struct through a hidden pointer in r[1]
///    that a default slot would leave uninitialised: they write a zeroed struct (the digital one, small enough to come back in RAX, only when r[1] is
///    really a caller local, the same rule as ISteamInput).
/// r[0] = this.
/// </summary>
internal static class SteamController
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "Init": case "Shutdown": case "ShowBindingPanel": return (o, r) => 1;
            case "GetControllerBindingRevision": return (o, r) => { if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], 0); if (r[3] != 0) Marshal.WriteInt32((IntPtr)r[3], 0); return 0; };
            case "GetDigitalActionData": return (o, r) => N.OnCallerStack(r[1]) ? N.Zeroed(r[1], 2) : 0;
            case "GetAnalogActionData": return (o, r) => N.Zeroed(r[1], 13);
            case "GetMotionData": return (o, r) => N.Zeroed(r[1], 40);
        }
        return null;
    }
}
