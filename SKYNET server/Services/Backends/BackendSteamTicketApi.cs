using SKYNET_server.Services.HostApi;
using SKYNET_server.Services;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// What a module runtime may know about ticket identity: whether its manifest opted in, the apps it serves and where the keys are.
/// The module never receives a key; only the host function reads it.
/// </summary>
internal sealed record BackendTicketSettings(IReadOnlyList<uint> AppIds, Func<uint, byte[]?> KeyOf)
{
    /// <summary>Null (no ticket identity) unless the manifest sets <c>encryptedAppTickets</c>. A flagged module without a key store gets settings that refuse every ticket, never the guest rule.</summary>
    public static BackendTicketSettings? For(BackendDefinition definition, EncryptedAppTicketKeyStore? keys)
    {
        if (!definition.EncryptedAppTickets)
        {
            return null;
        }

        if (keys == null)
        {
            return new BackendTicketSettings(definition.AppIds, _ => null);
        }

        // A missing key is created on demand; if that fails the module still refuses every ticket (it never falls back to guests).
        return new BackendTicketSettings(definition.AppIds, appId => keys.EnsureKey(appId) && keys.TryGetKey(appId, out var key) ? key : null);
    }
}

/// <summary>
/// <c>beSteamTicketsEnabled</c> says whether the module opted in (the manifest flag, nothing else); <c>beSteamTicket</c> verifies a
/// posted encrypted app ticket (base64) for one of the module's apps and returns the owner, or null for anything invalid.
/// The SteamID64 is returned as a decimal string and never as a number.
/// </summary>
internal sealed class BackendSteamTicketApi : IBackendHostApi
{
    private readonly BackendTicketSettings? _settings;

    public BackendSteamTicketApi(BackendTicketSettings? settings)
    {
        _settings = settings;
    }

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beSteamTicketsEnabled", _ => TsValue.FromBool(Enabled()));
        yield return ("beSteamTicket", a => Verify(BackendArgs.Int(a, 0, "beSteamTicket.appId"), BackendArgs.String(a, 1, "beSteamTicket.ticketBase64")));
    }

    // The manifest flag alone: with the flag on and no readable key every ticket is refused, never accepted as a guest.
    private bool Enabled() => _settings != null;

    private TsValue Verify(int appId, string ticketBase64)
    {
        if (_settings == null || appId <= 0 || !_settings.AppIds.Contains((uint)appId) || _settings.KeyOf((uint)appId) is not { } key)
        {
            return TsValue.Null;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!SteamTicketVerifier.TryVerify(ticketBase64, (uint)appId, key, now, out var ticket))
        {
            return TsValue.Null;
        }

        return Describe(ticket);
    }

    /// <summary>The result object; seconds past Int32 go out as Float64 (exact for these sizes), never as Int64.</summary>
    internal static TsValue Describe(DecodedAppTicket ticket)
    {
        var result = new TsObject("Object");
        result.SetField("steamId", TsValue.FromString(ticket.SteamId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        result.SetField("appId", Seconds(ticket.AppId));
        result.SetField("issuedAt", Seconds(ticket.IssueTime));
        result.SetField("validUntil", Seconds(ticket.ValidUntil));
        result.SetField("ticketId", TsValue.FromString(ticket.TicketId));
        return TsValue.FromObject(result);
    }

    private static TsValue Seconds(uint value) => value <= int.MaxValue ? TsValue.FromInt32((int)value) : TsValue.FromFloat64(value);
}
