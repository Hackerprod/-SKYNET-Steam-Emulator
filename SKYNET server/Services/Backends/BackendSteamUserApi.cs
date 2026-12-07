using SKYNET_server.Services.HostApi;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// <c>beSteamUserName</c>: the display name of the SKYNET user that owns a SteamID64 (decimal text), or null when the id is not a
/// valid SteamID64 or no such user is known. Name only (never a token, address or other field), and only for modules whose manifest
/// opted into ticket identity: a module with no verified Steam identity has no business asking.
/// </summary>
internal sealed class BackendSteamUserApi : IBackendHostApi
{
    private readonly Func<ulong, string?>? _nameOf;
    private readonly bool _enabled;

    public BackendSteamUserApi(Func<ulong, string?>? nameOf, bool enabled)
    {
        _nameOf = nameOf;
        _enabled = enabled;
    }

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beSteamUserName", a => Lookup(BackendArgs.String(a, 0, "beSteamUserName.steamId")));
    }

    private TsValue Lookup(string steamId)
    {
        if (!_enabled || _nameOf == null || steamId.Length is 0 or > 20 || !ulong.TryParse(steamId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id == 0)
        {
            return TsValue.Null;
        }

        var name = _nameOf(id);
        return string.IsNullOrWhiteSpace(name) ? TsValue.Null : TsValue.FromString(name);
    }
}
