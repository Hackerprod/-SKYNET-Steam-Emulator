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

            if (!string.Equals(session.ProcessRole, "client", StringComparison.Ordinal) || session.WebSession || session.AppId != appId || IsWorkshopPseudoOwner(session.SteamId))
            {
                return WorkshopAccess.Forbidden;
            }

            steamId = session.SteamId;
            return WorkshopAccess.Ok;
        }
    }
}
