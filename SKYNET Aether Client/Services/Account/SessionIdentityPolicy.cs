namespace SKYNET.Aether.Client.Services.Account;

/// <summary>Pure comparison used to prevent an IP-resolved presence from replacing the identity just authenticated in-app.</summary>
internal static class SessionIdentityPolicy
{
    public static bool Matches(ulong? authenticatedSteamId, ulong resolvedSteamId) => authenticatedSteamId is null || authenticatedSteamId.Value == resolvedSteamId;
}
