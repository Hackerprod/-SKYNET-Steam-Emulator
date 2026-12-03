using SKYNET_server.Models;

namespace SKYNET_server.Services;

public sealed partial class SteamApiStateService
{
    public List<ApiUser> GetWebUsersWithRelationships(string token)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return new List<ApiUser>();
            }

            foreach (var account in _state.WebAccounts.Values)
            {
                if (!_state.Users.ContainsKey(account.SteamId))
                {
                    CreateUserLocked(account.SteamId, SteamIdToAccountId(account.SteamId), WebAccountAppId, account.Username);
                }
            }

            return _state.Users.Values
                .Where(u => !IsWorkshopPseudoOwner(u.SteamId))
                .OrderBy(u => u.PersonaName)
                .Select(user =>
                {
                    var clone = CloneUserForViewerLocked(user, session!.SteamId);
                    clone.Presence = GetPresenceLevelLocked(user.SteamId);
                    return clone;
                })
                .ToList();
        }
    }

    public ApiUserProfile? GetWebUserProfile(string token, ulong steamId)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session) || !_state.Users.TryGetValue(steamId, out var user))
            {
                return null;
            }

            if (!_state.Stats.TryGetValue(steamId, out var stats))
            {
                stats = new ApiStatsEnvelope { SteamId = steamId, CurrentPlayers = 1 };
                _state.Stats[steamId] = stats;
            }

            return new ApiUserProfile
            {
                User = CloneUserForViewerLocked(user, session!.SteamId),
                Stats = CloneStats(stats),
                FriendRelationship = GetRelationshipLocked(session.SteamId, steamId),
                IsSelf = session.SteamId == steamId,
                IncomingRequest = FindPendingRequestLocked(steamId, session.SteamId) is { } incoming ? CloneFriendRequestViewLocked(incoming) : null,
                OutgoingRequest = FindPendingRequestLocked(session.SteamId, steamId) is { } outgoing ? CloneFriendRequestViewLocked(outgoing) : null
            };
        }
    }

    public List<ApiFriendRequestView> GetIncomingFriendRequests(string token)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return new List<ApiFriendRequestView>();
            }

            return _state.FriendRequests
                .Where(request => IsPending(request) && request.ToSteamId == session!.SteamId)
                .OrderByDescending(request => request.CreatedAt)
                .Select(CloneFriendRequestViewLocked)
                .ToList();
        }
    }

    public List<ApiFriendRequestView> GetOutgoingFriendRequests(string token)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return new List<ApiFriendRequestView>();
            }

            return _state.FriendRequests
                .Where(request => IsPending(request) && request.FromSteamId == session!.SteamId)
                .OrderByDescending(request => request.CreatedAt)
                .Select(CloneFriendRequestViewLocked)
                .ToList();
        }
    }

    public bool SendFriendRequest(string token, ulong targetSteamId)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return false;
            }

            return SendFriendRequestLocked(session!.SteamId, targetSteamId);
        }
    }

    public bool SendFriendRequest(string token, string target)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session) || !TryResolveUserLocked(target, out var targetUser))
            {
                return false;
            }

            return SendFriendRequestLocked(session!.SteamId, targetUser.SteamId);
        }
    }

    public bool AcceptFriendRequest(string token, string requestId)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return false;
            }

            var request = _state.FriendRequests.FirstOrDefault(r =>
                IsPending(r) &&
                r.Id.Equals(requestId ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                r.ToSteamId == session!.SteamId);

            return request != null && AcceptFriendRequestLocked(request);
        }
    }

    public bool AcceptFriendRequestFrom(string token, ulong fromSteamId)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return false;
            }

            var request = FindPendingRequestLocked(fromSteamId, session!.SteamId);
            return request != null && AcceptFriendRequestLocked(request);
        }
    }

    public bool DeclineFriendRequest(string token, string requestId)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return false;
            }

            var request = _state.FriendRequests.FirstOrDefault(r =>
                IsPending(r) &&
                r.Id.Equals(requestId ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                r.ToSteamId == session!.SteamId);

            return request != null && CloseFriendRequestLocked(request, "declined");
        }
    }

    public bool CancelFriendRequest(string token, string requestId)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return false;
            }

            var request = _state.FriendRequests.FirstOrDefault(r =>
                IsPending(r) &&
                r.Id.Equals(requestId ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                r.FromSteamId == session!.SteamId);

            return request != null && CloseFriendRequestLocked(request, "cancelled");
        }
    }

    public bool RemoveFriendOrRequest(string token, ulong otherSteamId)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return false;
            }

            return RemoveFriendOrRequestLocked(session!.SteamId, otherSteamId);
        }
    }

    /// <summary>Result of a web friend action: the viewer's resulting relationship comes from the server so the UI never guesses.</summary>
    public sealed record WebFriendActionResult(bool Success, int? Relationship, string Message, int Status);

    public WebFriendActionResult WebFriendAction(string token, ulong targetSteamId, string action)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return new WebFriendActionResult(false, null, "Session expired. Sign in again.", 401);
            }

            return WebFriendActionLocked(session!.SteamId, targetSteamId, action);
        }
    }

    // Relationship of the viewer towards every other user, for the cheap UI poll (null = no valid session).
    public Dictionary<string, int>? GetWebRelationships(string token)
    {
        lock (_sync)
        {
            if (!TryGetSession(token, out var session))
            {
                return null;
            }

            var result = new Dictionary<string, int>();
            foreach (var steamId in _state.Users.Keys)
            {
                if (steamId != session!.SteamId && !IsWorkshopPseudoOwner(steamId))
                {
                    result[steamId.ToString()] = GetRelationshipLocked(session.SteamId, steamId);
                }
            }

            return result;
        }
    }

    // Runs one web action and reports the relationship AFTER it, plus a message that matches what really happened
    // (a no-op or a refusal is never reported as success).
    private WebFriendActionResult WebFriendActionLocked(ulong viewerSteamId, ulong targetSteamId, string action)
    {
        if (viewerSteamId == targetSteamId || !_state.Users.ContainsKey(targetSteamId))
        {
            return new WebFriendActionResult(false, null, "User not found.", 404);
        }

        var before = GetRelationshipLocked(viewerSteamId, targetSteamId);
        bool ok;
        string message;
        string failure;
        switch (action)
        {
            case "request":
                failure = before == FriendRelationshipFriend ? "You are already friends."
                    : before == FriendRelationshipRequestInitiator ? "A request was already sent."
                    : "Could not send the request.";
                ok = before != FriendRelationshipFriend && before != FriendRelationshipRequestInitiator &&
                     SendFriendRequestLocked(viewerSteamId, targetSteamId);
                // A crossing request is accepted by the server, so the result can be a friendship.
                message = before == FriendRelationshipRequestRecipient ? "Request accepted." : "Request sent.";
                break;
            case "accept":
                var pending = FindPendingRequestLocked(targetSteamId, viewerSteamId);
                failure = "There is no pending request from this user.";
                ok = pending != null && AcceptFriendRequestLocked(pending);
                message = "Request accepted.";
                break;
            case "remove":
                failure = "There is nothing to remove.";
                ok = RemoveFriendOrRequestLocked(viewerSteamId, targetSteamId);
                message = before == FriendRelationshipFriend ? "Friend removed."
                    : before == FriendRelationshipRequestInitiator ? "Request cancelled."
                    : "Request declined.";
                break;
            default:
                return new WebFriendActionResult(false, null, "Unknown action.", 400);
        }

        var after = GetRelationshipLocked(viewerSteamId, targetSteamId);
        return new WebFriendActionResult(ok, after, ok ? message : failure, ok ? 200 : 409);
    }

    private bool SendFriendRequestLocked(ulong fromSteamId, ulong targetSteamId)
    {
        if (fromSteamId == targetSteamId || IsWorkshopPseudoOwner(fromSteamId) || IsWorkshopPseudoOwner(targetSteamId) || !_state.Users.ContainsKey(fromSteamId) || !_state.Users.ContainsKey(targetSteamId))
        {
            return false;
        }

        if (AreFriendsLocked(fromSteamId, targetSteamId))
        {
            return true;
        }

        var reverseRequest = FindPendingRequestLocked(targetSteamId, fromSteamId);
        if (reverseRequest != null)
        {
            return AcceptFriendRequestLocked(reverseRequest);
        }

        var existing = FindPendingRequestLocked(fromSteamId, targetSteamId);
        if (existing != null)
        {
            return true;
        }

        var request = new ApiFriendRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            FromSteamId = fromSteamId,
            ToSteamId = targetSteamId,
            Status = "pending",
            CreatedAt = DateTime.UtcNow
        };

        _state.FriendRequests.Add(request);
        SaveState();
        EnqueueRelationshipEventLocked(targetSteamId, fromSteamId, "friend_request_received", FriendRelationshipRequestRecipient, request.Id);
        EnqueueRelationshipEventLocked(fromSteamId, targetSteamId, "friend_request_sent", FriendRelationshipRequestInitiator, request.Id);
        return true;
    }

    private bool AcceptFriendRequestLocked(ApiFriendRequest request)
    {
        if (!IsPending(request) || !_state.Users.ContainsKey(request.FromSteamId) || !_state.Users.ContainsKey(request.ToSteamId))
        {
            return false;
        }

        request.Status = "accepted";
        request.RespondedAt = DateTime.UtcNow;
        LinkFriendsLocked(request.FromSteamId, request.ToSteamId);
        SaveState();
        EnqueueRelationshipEventLocked(request.FromSteamId, request.ToSteamId, "friend_added", FriendRelationshipFriend, request.Id);
        EnqueueRelationshipEventLocked(request.ToSteamId, request.FromSteamId, "friend_added", FriendRelationshipFriend, request.Id);
        return true;
    }

    private bool CloseFriendRequestLocked(ApiFriendRequest request, string status)
    {
        if (!IsPending(request))
        {
            return false;
        }

        request.Status = status;
        request.RespondedAt = DateTime.UtcNow;
        SaveState();
        EnqueueRelationshipEventLocked(request.FromSteamId, request.ToSteamId, "friend_removed", FriendRelationshipNone, request.Id);
        EnqueueRelationshipEventLocked(request.ToSteamId, request.FromSteamId, "friend_removed", FriendRelationshipNone, request.Id);
        return true;
    }

    private bool RemoveFriendOrRequestLocked(ulong steamId, ulong otherSteamId)
    {
        if (steamId == otherSteamId || !_state.Users.ContainsKey(otherSteamId))
        {
            return false;
        }

        var changed = false;
        if (AreFriendsLocked(steamId, otherSteamId))
        {
            UnlinkFriendsLocked(steamId, otherSteamId);
            changed = true;
        }

        foreach (var request in _state.FriendRequests.Where(request =>
                     IsPending(request) &&
                     ((request.FromSteamId == steamId && request.ToSteamId == otherSteamId) ||
                      (request.FromSteamId == otherSteamId && request.ToSteamId == steamId))))
        {
            request.Status = request.FromSteamId == steamId ? "cancelled" : "declined";
            request.RespondedAt = DateTime.UtcNow;
            changed = true;
        }

        if (!changed)
        {
            return false;
        }

        SaveState();
        EnqueueRelationshipEventLocked(steamId, otherSteamId, "friend_removed", FriendRelationshipNone, string.Empty);
        EnqueueRelationshipEventLocked(otherSteamId, steamId, "friend_removed", FriendRelationshipNone, string.Empty);
        return true;
    }

    private List<ApiUser> GetKnownSocialUsersLocked(ulong steamId)
    {
        var result = new Dictionary<ulong, ApiUser>();

        if (_state.FriendLinks.TryGetValue(steamId, out var friendLinks))
        {
            foreach (var friendSteamId in friendLinks.Where(id => id != steamId && !IsWorkshopPseudoOwner(id) && _state.Users.ContainsKey(id)))
            {
                result[friendSteamId] = CloneUserForViewerLocked(_state.Users[friendSteamId], steamId);
            }
        }

        // Pending requests in both directions are part of the list too (with their explicit relationship 2/4).
        // Leaving them out made the client's snapshot demote every pending entry to None on each refresh.
        // A confirmed friend already in the result wins.
        foreach (var request in _state.FriendRequests)
        {
            if (!IsPending(request))
            {
                continue;
            }

            var other = request.FromSteamId == steamId ? request.ToSteamId
                : request.ToSteamId == steamId ? request.FromSteamId
                : 0UL;
            if (other == 0 || other == steamId || IsWorkshopPseudoOwner(other) || result.ContainsKey(other) || !_state.Users.TryGetValue(other, out var otherUser))
            {
                continue;
            }

            result[other] = CloneUserForViewerLocked(otherUser, steamId);
        }

        return result.Values.OrderBy(user => user.PersonaName).ToList();
    }

    private ApiUser CloneUserForViewerLocked(ApiUser user, ulong viewerSteamId)
    {
        var clone = CloneUser(user);
        clone.FriendRelationship = GetRelationshipLocked(viewerSteamId, user.SteamId);
        clone.HasFriend = clone.FriendRelationship == FriendRelationshipFriend;
        ApplyDerivedPresenceLocked(clone);
        return clone;
    }

    // Fills the viewer-facing GameState/HeroId from live presence + active match,
    // so friends see "in match (hero X)" / "in menu" / "offline" instead of a
    // bare online flag with stale rich presence.
    private void ApplyDerivedPresenceLocked(ApiUser clone)
    {
        if (!IsUserOnlineLocked(clone.SteamId))
        {
            // No game running: report no game/lobby/rich presence so friends never
            // show the user as "In game". GetFriendGamePlayed on the client is
            // driven by AppId, so it must be zeroed here. A user whose launcher is
            // open is still ONLINE (as in the real Steam client), just not playing.
            var launcherOnline = IsLauncherOnlineLocked(clone.SteamId);
            clone.PersonaState = launcherOnline ? 1 : 0;
            clone.GameState = launcherOnline ? "online" : "offline";
            clone.HeroId = 0;
            clone.AppId = 0;
            clone.LobbyId = 0;
            clone.GameServerSteamId = 0;
            clone.GameServerIp = 0;
            clone.GameServerPort = 0;
            clone.RichPresence.Clear();
            return;
        }

        clone.PersonaState = 1;
        clone.HeroId = 0;
        clone.GameState = "menu";

        var now = DateTime.UtcNow;
        foreach (var match in _state.DotaMatches.Values)
        {
            if ((now - match.UpdatedAt).TotalMinutes > 5)
            {
                continue;
            }

            var player = match.Players.FirstOrDefault(p => p.SteamId == clone.SteamId);
            if (player != null)
            {
                clone.GameState = "in_match";
                clone.HeroId = player.HeroId;
                break;
            }
        }
    }

    private int GetRelationshipLocked(ulong viewerSteamId, ulong otherSteamId)
    {
        if (viewerSteamId == otherSteamId)
        {
            return FriendRelationshipFriend;
        }

        if (AreFriendsLocked(viewerSteamId, otherSteamId))
        {
            return FriendRelationshipFriend;
        }

        if (FindPendingRequestLocked(otherSteamId, viewerSteamId) != null)
        {
            return FriendRelationshipRequestRecipient;
        }

        if (FindPendingRequestLocked(viewerSteamId, otherSteamId) != null)
        {
            return FriendRelationshipRequestInitiator;
        }

        return FriendRelationshipNone;
    }

    private bool AreFriendsLocked(ulong leftSteamId, ulong rightSteamId)
    {
        return _state.FriendLinks.TryGetValue(leftSteamId, out var links) && links.Contains(rightSteamId);
    }

    private ApiFriendRequest? FindPendingRequestLocked(ulong fromSteamId, ulong toSteamId)
    {
        return _state.FriendRequests.FirstOrDefault(request =>
            IsPending(request) &&
            request.FromSteamId == fromSteamId &&
            request.ToSteamId == toSteamId);
    }

    private ApiFriendRequestView CloneFriendRequestViewLocked(ApiFriendRequest request)
    {
        _state.Users.TryGetValue(request.FromSteamId, out var fromUser);
        _state.Users.TryGetValue(request.ToSteamId, out var toUser);

        return new ApiFriendRequestView
        {
            Id = request.Id,
            FromUser = fromUser == null ? new ApiUser { SteamId = request.FromSteamId } : CloneUserForViewerLocked(fromUser, request.ToSteamId),
            ToUser = toUser == null ? new ApiUser { SteamId = request.ToSteamId } : CloneUserForViewerLocked(toUser, request.FromSteamId),
            Status = request.Status,
            CreatedAt = request.CreatedAt
        };
    }

    private void EnqueueRelationshipEventLocked(ulong recipientSteamId, ulong relatedSteamId, string type, int relationship, string requestId)
    {
        if (!_state.Users.TryGetValue(relatedSteamId, out var relatedUser))
        {
            return;
        }

        var gameOnline = IsUserOnlineLocked(relatedSteamId) ? 1 : 0;
        var online = IsUserVisiblyOnlineLocked(relatedSteamId) ? 1 : 0;
        _logger.LogInformation("friends: enqueue {Type} to={Recipient} about={Related} rel={Relationship} seq={Sequence}",
            type, recipientSteamId, relatedSteamId, relationship, _nextEventSequence);
        EnqueueEvent(recipientSteamId, new ApiEvent
        {
            Type = type,
            SteamId = relatedUser.SteamId,
            AccountId = relatedUser.AccountId,
            PersonaName = relatedUser.PersonaName,
            AppId = gameOnline == 1 ? relatedUser.AppId : 0,
            LobbyId = gameOnline == 1 ? relatedUser.LobbyId : 0,
            PersonaState = online,
            ChangeFlags = PersonaChangeRelationship,
            RichPresence = gameOnline == 1
                ? new Dictionary<string, string>(relatedUser.RichPresence)
                : new Dictionary<string, string>(),
            FriendRelationship = relationship,
            RequestId = requestId ?? string.Empty
        });
    }

    private static bool IsPending(ApiFriendRequest request)
    {
        return request.Status.Equals("pending", StringComparison.OrdinalIgnoreCase);
    }
}
