using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamInput (SteamInput001..007), every override of the interface in one place. Follows the legacy steam_api SteamInput
/// (tag legacy-steam-api): Init and Shutdown answer true (the legacy kept an "initialized" flag and polled XInput pads on a timer; a game
/// only needs the call to succeed: a game that treats a failed SteamInput()->Init as fatal exits otherwise). The rest of the interface stays
/// default slots (no controller connected, action handles 0), which is what the legacy answered for a machine without pads.
/// GetDigitalActionData / GetAnalogActionData / GetMotionData return their struct (InputDigitalActionData_t 2 bytes, InputAnalogActionData_t 13 bytes, both
/// pack 1; InputMotionData_t 40 bytes) through a hidden pointer the game passes in r[1]: the default slot leaves that caller local uninitialised, and the game then
/// reads garbage as "button pressed" (the screen then closes on its own). They write a zeroed struct and return the pointer.
/// r[0] = this.
/// </summary>
internal static class SteamInput
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var method = row.Name;
        switch (method)
        {
            case "Init": return (o, r) => 1;
            case "Shutdown": return (o, r) => 1;
            case "GetDigitalActionData": return (o, r) => N.OnCallerStack(r[1]) ? N.Zeroed(r[1], 2) : 0;
            case "GetAnalogActionData": return (o, r) => N.Zeroed(r[1], 13);
            case "GetMotionData": return (o, r) => N.Zeroed(r[1], 40);
        }
        return null;
    }
}
