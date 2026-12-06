using System.Collections.Concurrent;
using SKYNET_server.Models;

namespace SKYNET_server.Services;

/// <summary>
/// Issues Valve-compatible encrypted application tickets on the trusted server.
/// The wire format is consumed by the official sdkencryptedappticket library.
/// </summary>
public sealed class EncryptedAppTicketService
{
    private const int MaximumUserDataLength = 64 * 1024;
    private const int TicketLifetimeSeconds = 21 * 24 * 60 * 60;
    private static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(60);

    private readonly EncryptedAppTicketKeyStore _keys;
    private readonly Func<uint, bool> _tagged;
    private readonly ConcurrentDictionary<(ulong SteamId, uint AppId), long> _lastIssued =
        new();

    /// <param name="keys">The per-app keys.</param>
    /// <param name="tagged">Apps of backend modules with encryptedAppTickets: their tickets carry a keyed tag and never any client user data.</param>
    public EncryptedAppTicketService(EncryptedAppTicketKeyStore keys, Func<uint, bool>? tagged = null)
    {
        _keys = keys;
        _tagged = tagged ?? (_ => false);
    }

    public ApiEncryptedAppTicketResponse Issue(ulong steamId, uint appId, ReadOnlySpan<byte> userData)
    {
        if (steamId == 0 || appId == 0 || userData.Length > MaximumUserDataLength)
        {
            return Failure(EResult.InvalidParam);
        }

        if (!_keys.TryGetKey(appId, out var key))
        {
            return Failure(EResult.AccessDenied);
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var requestKey = (steamId, appId);
        if (_lastIssued.TryGetValue(requestKey, out var lastIssued) &&
            now - lastIssued < RequestLimit.TotalSeconds)
        {
            return Failure(EResult.LimitExceeded);
        }

        // A client must not shape the plaintext of a ticket a backend module trusts: its user data is dropped and a keyed tag is added.
        var tagged = _tagged(appId);
        var ticket = EncryptedAppTicketCodec.Create(
            steamId,
            appId,
            tagged ? ReadOnlySpan<byte>.Empty : userData,
            key,
            checked((uint)now),
            checked((uint)(now + TicketLifetimeSeconds)),
            tagged);
        _lastIssued[requestKey] = now;

        return new ApiEncryptedAppTicketResponse
        {
            Result = (int)EResult.OK,
            TicketBase64 = Convert.ToBase64String(ticket)
        };
    }

    private static ApiEncryptedAppTicketResponse Failure(EResult result) => new()
    {
        Result = (int)result
    };

    private enum EResult
    {
        OK = 1,
        InvalidParam = 8,
        AccessDenied = 15,
        LimitExceeded = 25
    }
}
