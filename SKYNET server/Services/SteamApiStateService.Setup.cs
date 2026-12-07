using SKYNET_server.Models;

namespace SKYNET_server.Services;

public enum FirstRunSetupStatus
{
    Success,
    NotPending,
    UsernameTaken,
    InvalidInput,
    StorageFailed
}

public sealed class FirstRunSetupResult
{
    public FirstRunSetupStatus Status { get; init; }
    public string Message { get; init; } = string.Empty;
    public string AccessToken { get; init; } = string.Empty;
    public ApiUser? User { get; init; }
}

public enum FirstRunFinishOutcome
{
    Done,
    /// <summary>Not pending (any more): the caller answers 404.</summary>
    Gone,
    SessionEnded,
    Invalid,
    Failed
}

public sealed class FirstRunFinishRequest
{
    public string? SessionId { get; init; }
    public string Username { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string Confirm { get; init; } = string.Empty;
    /// <summary>True only when the person went through the network step and changed something; otherwise the settings are not touched at all.</summary>
    public bool NetworkChanged { get; init; }
    public string AdvertisedIp { get; init; } = string.Empty;
    public bool DedicatedEnabled { get; init; } = true;
    public string? RemoteIp { get; init; }
}

public sealed class FirstRunFinishResult
{
    public FirstRunFinishOutcome Outcome { get; init; }
    public string Field { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string AccessToken { get; init; } = string.Empty;
}

public sealed partial class SteamApiStateService
{
    // Null in the self-checks (built without a constructor): then nothing is pending and no guard applies. Production sets it at startup.
    private SetupGate? _setupGate;

    // Test seam for the synchronous flush used by the first-run setup; null = the real FlushStateToDatabase.
    internal Action? SetupFlushOverride;

    public void AttachSetupGate(SetupGate gate) => _setupGate = gate;

    /// <summary>True when at least one web account is an administrator. This alone decides whether the install is "set up".</summary>
    public bool HasAdminAccount()
    {
        lock (_sync)
        {
            return _state.WebAccounts.Values.Any(a => a.IsAdmin);
        }
    }

    public bool IsWebUsernameTaken(string? username)
    {
        lock (_sync)
        {
            return _state.WebAccounts.ContainsKey(NormalizeUsername(username ?? string.Empty));
        }
    }

    /// <summary>
    /// Creates the first administrator (the only way an administrator is ever created without another one): user + web account + the
    /// session the wizard logs in with, then a synchronous flush, all under one lock. If the flush fails
    /// everything is taken back and the install stays pending. The caller (the wizard's Finish) holds the gate's Finish lock and
    /// closes the gate afterwards.
    /// </summary>
    public FirstRunSetupResult CompleteFirstRunSetup(string? username, string? password, string? remoteIp)
    {
        var usernameError = SetupRules.ValidateUsername(username);
        var passwordError = usernameError ?? SetupRules.ValidatePassword(password, username);
        if (passwordError != null)
        {
            return new FirstRunSetupResult { Status = FirstRunSetupStatus.InvalidInput, Message = passwordError };
        }

        var trimmed = username!.Trim();
        var key = NormalizeUsername(trimmed);
        lock (_sync)
        {
            if (_setupGate is { Pending: false } || _state.WebAccounts.Values.Any(a => a.IsAdmin))
            {
                return new FirstRunSetupResult { Status = FirstRunSetupStatus.NotPending, Message = "Setup is already complete." };
            }

            if (_state.WebAccounts.ContainsKey(key))
            {
                return new FirstRunSetupResult { Status = FirstRunSetupStatus.UsernameTaken, Message = "That username is already taken." };
            }

            var previousActive = _state.ActiveWebSteamId;
            var user = CreateIndividualUserLocked(trimmed, WebAccountAppId);
            var steamId = user.SteamId;
            var account = new ApiWebAccount
            {
                Username = trimmed,
                PasswordHash = HashPassword(password!),
                SteamId = steamId,
                IsAdmin = true,
                CreatedAt = DateTime.UtcNow,
                LastLoginAt = DateTime.UtcNow
            };

            _state.WebAccounts[key] = account;
            _state.ActiveWebSteamId = steamId;
            var session = CreateSessionLocked(steamId, false, remoteIp);

            try
            {
                (SetupFlushOverride ?? FlushStateToDatabase)();
            }
            catch (Exception ex)
            {
                _state.WebAccounts.Remove(key);
                _state.Users.Remove(steamId);
                _state.Stats.Remove(steamId);
                _state.FriendLinks.Remove(steamId);
                RemoveSessionLocked(session.AccessToken);
                _state.ActiveWebSteamId = previousActive;
                RequestStateFlush(); // the database may hold part of it; let the flusher reconcile it with the state we kept
                _logger.LogError(ex, "First-run setup could not be saved to the database; nothing was created.");
                return new FirstRunSetupResult { Status = FirstRunSetupStatus.StorageFailed, Message = "The database could not be written. Nothing was created; check the disk and try again." };
            }

            return new FirstRunSetupResult
            {
                Status = FirstRunSetupStatus.Success,
                AccessToken = session.AccessToken,
                User = CloneUser(user)
            };
        }
    }

    /// <summary>Field -> message for the administrator step (empty when everything is acceptable). Includes "username already taken".</summary>
    public Dictionary<string, string> ValidateSetupAdmin(string? username, string? password, string? confirm)
    {
        var errors = new Dictionary<string, string>();
        var usernameError = SetupRules.ValidateUsername(username);
        if (usernameError != null)
        {
            errors["username"] = usernameError;
        }
        else if (IsWebUsernameTaken(username))
        {
            errors["username"] = "That username is already taken.";
        }

        var passwordError = SetupRules.ValidatePassword(password, username);
        if (passwordError != null)
        {
            errors["password"] = passwordError;
        }
        else if (!string.Equals(password, confirm, StringComparison.Ordinal))
        {
            errors["confirm"] = "The two passwords do not match.";
        }

        return errors;
    }

    /// <summary>
    /// The whole Finish of the wizard under the gate's single lock: re-check pending and the setup session, validate everything without
    /// side effects, apply the network settings only if the review step changed something (a failed write aborts), create the administrator
    /// (flush last; a failed flush puts the settings back too), then close the gate (the sessions are gone).
    /// A second Finish finds the gate closed and gets <see cref="FirstRunFinishOutcome.Gone"/>.
    /// </summary>
    public async Task<FirstRunFinishResult> FinishFirstRunSetupAsync(FirstRunFinishRequest request, GameServerSettingsService settings, SetupGate gate, CancellationToken cancellationToken = default)
    {
        await gate.FinishLock.WaitAsync(cancellationToken);
        try
        {
            if (!gate.Pending)
            {
                return new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Gone };
            }

            if (!gate.IsSessionValid(request.SessionId))
            {
                return new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.SessionEnded, Message = "The setup session ended. Reload the page and try again." };
            }

            var username = request.Username.Trim();
            var errors = ValidateSetupAdmin(username, request.Password, request.Confirm);
            if (errors.Count > 0)
            {
                var first = errors.First();
                return new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Invalid, Field = first.Key, Message = first.Value };
            }

            GameServerSettings? networkToApply = null;
            var before = settings.Current;
            if (request.NetworkChanged)
            {
                if (!GameServerSettingsService.TryCanonicalAdvertisedIp(request.AdvertisedIp, out var advertised))
                {
                    return new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Invalid, Field = "network", Message = $"'{request.AdvertisedIp.Trim()}' is not a valid IP address (four decimal numbers 0-255, or IPv6)." };
                }

                if (!string.Equals(advertised, before.AdvertisedServerIp, StringComparison.Ordinal) || request.DedicatedEnabled != before.DedicatedEnabled)
                {
                    networkToApply = before with { AdvertisedServerIp = advertised, DedicatedEnabled = request.DedicatedEnabled };
                }
            }

            var fileBefore = networkToApply != null ? settings.CaptureFile() : default;
            if (networkToApply != null)
            {
                var applied = settings.ApplyStrict(networkToApply);
                if (!applied.Success)
                {
                    return new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Failed, Field = "network", Message = applied.Message };
                }
            }

            var result = CompleteFirstRunSetup(username, request.Password, request.RemoteIp);
            if (result.Status != FirstRunSetupStatus.Success)
            {
                if (networkToApply != null)
                {
                    settings.RestoreFile(before, fileBefore); // the exact previous bytes, not just the same values
                }

                return result.Status switch
                {
                    FirstRunSetupStatus.NotPending => new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Gone },
                    FirstRunSetupStatus.UsernameTaken => new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Invalid, Field = "username", Message = result.Message },
                    FirstRunSetupStatus.InvalidInput => new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Invalid, Message = result.Message },
                    _ => new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Failed, Message = result.Message }
                };
            }

            gate.Close();
            return new FirstRunFinishResult { Outcome = FirstRunFinishOutcome.Done, AccessToken = result.AccessToken };
        }
        finally
        {
            gate.FinishLock.Release();
        }
    }
}
