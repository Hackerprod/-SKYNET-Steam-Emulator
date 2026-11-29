using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamInput (SteamInput001..007), every override of the interface in one place. Follows the legacy steam_api SteamInput
/// (tag legacy-steam-api): Init and Shutdown answer true (the legacy kept an "initialized" flag and polled XInput pads on a timer; a game
/// only needs the call to succeed: Spacewar shows "SteamInput()->Init failed" and exits otherwise). The rest of the interface stays
/// default slots (no controller connected, action handles 0), which is what the legacy answered for a machine without pads.
/// GetDigitalActionData / GetAnalogActionData return their struct (InputDigitalActionData_t 2 bytes, InputAnalogActionData_t 13 bytes, both
/// pack 1) through a hidden pointer the game passes in r[1]: the default slot leaves that caller local uninitialised, and the game then
/// reads garbage as "button pressed" (Spacewar's stats screen bounced to the menu on its own). They write a zeroed struct and return the pointer.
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
            case "GetDigitalActionData": return (o, r) => OnCallerStack(r[1]) ? Zeroed(r[1], 2) : 0;
            case "GetAnalogActionData": return (o, r) => Zeroed(r[1], 13);
        }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern void GetCurrentThreadStackLimits(out UIntPtr low, out UIntPtr high);

    /// <summary>The 2-byte InputDigitalActionData_t is returned in RAX by callers that follow the plain x64 rule (r[1] is then the controller handle) and
    /// through a hidden pointer by the ones that do not (Spacewar: r[1] is a caller local): only a pointer inside this thread's stack is written to.</summary>
    private static bool OnCallerStack(long p)
    {
        GetCurrentThreadStackLimits(out var low, out var high);
        return (ulong)p >= (ulong)low && (ulong)p < (ulong)high;
    }

    /// <summary>Zero size bytes at the hidden return pointer and hand it back (an RAX-returned struct would have no pointer here: answer 0 = zeroed).</summary>
    internal static long Zeroed(long p, int size)
    {
        if (p < 0x10000) return 0;
        for (var i = 0; i < size; i++) System.Runtime.InteropServices.Marshal.WriteByte((IntPtr)p, i, 0);
        return p;
    }
}
