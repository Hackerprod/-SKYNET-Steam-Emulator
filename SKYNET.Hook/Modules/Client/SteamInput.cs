namespace SKYNET.Hook;

/// <summary>
/// ISteamInput (SteamInput001..007), every override of the interface in one place. Follows the legacy steam_api SteamInput
/// (tag legacy-steam-api): Init and Shutdown answer true (the legacy kept an "initialized" flag and polled XInput pads on a timer; a game
/// only needs the call to succeed: Spacewar shows "SteamInput()->Init failed" and exits otherwise). The rest of the interface stays
/// default slots (no controller connected, action handles 0), which is what the legacy answered for a machine without pads.
/// r[0] = this.
/// </summary>
internal static class SteamInput
{
    public static Func<IfaceObj, long[], long>? Find(string method)
    {
        switch (method)
        {
            case "Init": return (o, r) => 1;
            case "Shutdown": return (o, r) => 1;
        }
        return null;
    }
}
