namespace SKYNET_server.Services;

public sealed partial class SteamApiStateService
{
    /// <summary>
    /// Same session rules as the Workshop (a launched game client, not a web login, not the hosted-items pseudo owner), but the session
    /// must belong to the app whose files are asked for.
    /// </summary>
    public WorkshopAccess ResolveContentClient(string token, uint appId, out ulong steamId)
    {
        steamId = 0;
        lock (_sync)
        {
            if (!TryGetSession(token, out var session) || session.SteamId == 0)
            {
                return WorkshopAccess.Unauthorized;
            }

            // A game process must belong to the game it asks about; the launcher (or its probe) has no game and asks on behalf of the game it shows.
            var launcherLevel = IsLauncherLevelRole(session.ProcessRole);
            var roleOk = launcherLevel || (string.Equals(session.ProcessRole, "client", StringComparison.Ordinal) && session.AppId == appId);
            if (!roleOk || session.WebSession || IsWorkshopPseudoOwner(session.SteamId))
            {
                return WorkshopAccess.Forbidden;
            }

            steamId = session.SteamId;
            return WorkshopAccess.Ok;
        }
    }
}
