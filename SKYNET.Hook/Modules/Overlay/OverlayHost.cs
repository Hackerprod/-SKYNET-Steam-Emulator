using System.Diagnostics;
using System.Windows.Forms;
using Overlay.Core;

namespace SKYNET.Hook;

/// <summary>
/// The in-game overlay: a WinForms window (Overlay/Core, STA thread "Overlay.UI") that follows the game window. Port of the legacy OverlayManager
/// parts that draw what ISteamFriends::ActivateGameOverlay* and the invite events ask for; data comes from the hook's own friends model.
/// Every entry point returns at once (the window is created and filled on the thread pool): the game thread never waits for it.
/// </summary>
internal static class OverlayHost
{
    private static readonly object Sync = new object();
    private static OverlayService? _svc;
    private static bool _failed;
    public static int NotificationPosition = 3, InsetX, InsetY;   // stored as the legacy did (SetOverlayNotificationPosition/Inset); the window does not read them

    // ---- ISteamFriends::ActivateGameOverlay* ----

    /// <summary>ActivateGameOverlay(dialog): the legacy OpenOverlayDialog.</summary>
    public static void Dialog(string dialog)
    {
        var d = (dialog ?? "").Trim().ToLowerInvariant();
        switch (d)
        {
            case "friends": case "players": case "chatroomgroup": ShowPeople(); break;
            case "settings": Run(() => new OverlayRequest { Kind = OverlayKind.Settings, Title = "Settings", User = Self(), Metadata = SettingsInfo() }); break;
            case "stats": case "achievements": ShowUser(d, Srv.SelfId); break;
            default: if (d.StartsWith("chatroomgroup/", StringComparison.Ordinal)) ShowPeople(); else ShowHome(); break;   // community, officialgamegroup, unknown
        }
    }

    /// <summary>ActivateGameOverlayToUser(dialog, id) for everything but the four friend dialogs.</summary>
    public static void UserDialog(string dialog, ulong id) => ShowUser(dialog == "chat" || dialog == "stats" || dialog == "achievements" ? dialog : "profile", id);

    public static void ShowHome() => Run(() => new OverlayRequest
    {
        Kind = OverlayKind.Home, Title = "SKYNETEMU", User = Self(), Users = People(),
        Summary = new List<OverlaySummaryItem>
        {
            new OverlaySummaryItem { Label = "AppID", Value = Srv.C.ReportedAppId == 0 ? "Unknown" : Srv.C.ReportedAppId.ToString(), Tone = "accent" },
            new OverlaySummaryItem { Label = "Friends", Value = Social.Matching(0x04).Count.ToString(), Tone = Social.Matching(0x04).Count > 0 ? "success" : "warning" },
        },
        Activities = People().Where(u => !u.IsSelf).Take(6).Select(u => new OverlayActivityItem { Title = u.PersonaName.Length > 0 ? u.PersonaName : u.SteamId.ToString(), Detail = u.Status, Timestamp = DateTime.UtcNow }).ToList(),
    });

    public static void ShowPeople() { Social.QueueRefresh(); Run(() => new OverlayRequest { Kind = OverlayKind.People, Title = "People", User = Self(), Users = People() }); }

    public static void ShowUser(string dialog, ulong id)
    {
        if (id == 0) id = Srv.SelfId;
        var kind = dialog == "chat" ? OverlayKind.UserChat : dialog == "stats" ? OverlayKind.UserStats : dialog == "achievements" ? OverlayKind.UserAchievements : OverlayKind.UserProfile;
        var title = dialog == "chat" ? "Chat" : dialog == "stats" ? "Stats" : dialog == "achievements" ? "Achievements" : "User Profile";
        Run(() =>
        {
            var user = User(id);
            return new OverlayRequest
            {
                Kind = kind, Title = string.IsNullOrWhiteSpace(user?.PersonaName) ? title : user!.PersonaName, UserId = id, AppId = Srv.C.ReportedAppId, User = user,
                Metadata = new Dictionary<string, string> { ["dialog"] = dialog, ["steamId"] = id.ToString() },
            };
        });
    }

    public static void ShowWebPage(string url)
    {
        var u = (url ?? "").Trim(); if (u.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) u = "https://" + u;
        Run(() => new OverlayRequest { Kind = OverlayKind.WebPage, Title = "Web Page", Url = Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri.ToString() : u, User = Self() });
    }

    public static void ShowStore(uint appId)
    {
        var app = appId == 0 ? Srv.C.ReportedAppId : appId;
        Run(() => new OverlayRequest { Kind = OverlayKind.Store, Title = app == 0 ? "Store" : "Store - App " + app, AppId = app == 0 ? (uint?)null : app, User = Self(), StoreItems = new List<OverlayStoreItem>() });
    }

    /// <summary>Invite dialog of a lobby or of a connect string: friends to pick, the invite goes to the server.</summary>
    public static void ShowInvite(ulong lobby, string? connect)
    {
        Social.QueueRefresh();
        var hasConnect = !string.IsNullOrWhiteSpace(connect);
        Run(() => new OverlayRequest
        {
            Kind = OverlayKind.Invite, Title = "Invite Friends", SessionId = lobby != 0 ? lobby : (ulong?)null, Message = hasConnect ? connect : null, User = Self(),
            Users = People().Where(u => u.HasFriend).ToList(),
            InviteUserAction = lobby != 0 || hasConnect ? (friend, complete) => Invite(lobby, friend, connect, complete) : null,
            Metadata = new Dictionary<string, string> { ["connect"] = connect ?? "" },
        });
    }

    private static void Invite(ulong lobby, OverlayUser friend, string? connect, Action<bool> complete) => ThreadPool.QueueUserWorkItem(_ =>
    {
        var ok = false;
        try
        {
            if (friend != null && friend.SteamId != 0 && Srv.EnsureSession())
            {
                Srv.Send("POST", lobby != 0 ? "api/lobbies/" + lobby + "/invites" : "api/game-invites",
                    lobby != 0 ? new Dictionary<string, object> { ["InviteeSteamId"] = friend.SteamId } : new Dictionary<string, object> { ["InviteeSteamId"] = friend.SteamId, ["ConnectString"] = connect ?? "" }, 8000, out var st);
                ok = st / 100 == 2; Log.W("overlay invite " + (lobby != 0 ? "lobby=" + lobby : "game") + " friend=" + friend.SteamId + " status=" + st);
            }
        }
        catch (Exception ex) { Log.W("overlay invite failed: " + ex.Message); }
        finally { complete?.Invoke(ok); }
    });

    /// <summary>ISteamTimeline::OpenOverlayToGamePhase / OpenOverlayToTimelineEvent: a panel with a title, a message, summary values and a list of activities.</summary>
    public static void ShowTimeline(string title, string message, List<OverlaySummaryItem> summary, List<OverlayActivityItem> activities) =>
        Run(() => new OverlayRequest { Kind = OverlayKind.Timeline, Title = title, Message = message, Summary = summary, Activities = activities });

    // ---- ISteamUtils::ShowGamepadTextInput ----

    /// <summary>Shows the overlay text box; completed(submitted, text) runs when it closes. False in a dedicated server process (no window).</summary>
    public static bool TextInput(string description, uint maxLength, string existing, bool multiline, bool password, Action<bool, string> completed)
    {
        if (Srv.Dedicated) return false;
        Run(() => new OverlayRequest
        {
            Kind = OverlayKind.TextInput, Title = "Text Input", Message = description, InitialText = existing, TextInputMaxLength = maxLength,
            TextInputMultiline = multiline, TextInputPassword = password, TextInputCompleted = completed, User = Self(),
        });
        return true;
    }

    public static bool DismissTextInput() => _svc?.DismissTextInput() ?? false;

    // ---- server events lobby_invite / game_invite ----

    /// <summary>The event loop (not the replay batch): LobbyInvite_t (503) plus the "Lobby Invitation" / "Game Invitation" toast; Join posts 333 / 337 so the game decides how to join.</summary>
    public static void OnInvite(string type, object? e)
    {
        var from = J.U64(e, "SteamId"); var name = J.S(e, "PersonaName"); var game = J.S(e, "GameName");
        if (from == 0) return;
        if (type == "lobby_invite")
        {
            var lobby = J.U64(e, "LobbyId"); if (lobby == 0) return;
            var b = new byte[24]; BitConverter.GetBytes(from).CopyTo(b, 0); BitConverter.GetBytes(lobby).CopyTo(b, 8); BitConverter.GetBytes((ulong)(J.U64(e, "AppId") & 0xFFFFFF) | (1UL << 24)).CopyTo(b, 16);
            Hub.Post(503, b);
            Toast("Lobby Invitation", "Join Lobby", from, name, game, () =>
            {
                var d = new byte[16]; BitConverter.GetBytes(lobby).CopyTo(d, 0); BitConverter.GetBytes(from).CopyTo(d, 8); Hub.Post(333, d);
                Log.W("accepted lobby invite lobby=" + lobby + " inviter=" + from);
            });
        }
        else
        {
            string connect;
            try { connect = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(J.S(e, "PayloadBase64"))); } catch (FormatException) { Log.W("discarded game invite with invalid connect-string payload"); return; }
            if (string.IsNullOrWhiteSpace(connect)) return;
            Toast("Game Invitation", "Join Game", from, name, game, () =>
            {
                var d = new byte[264]; BitConverter.GetBytes(from).CopyTo(d, 0); var c = System.Text.Encoding.UTF8.GetBytes(connect); Array.Copy(c, 0, d, 8, Math.Min(c.Length, 255)); Hub.Post(337, d);
                Log.W("accepted game invite inviter=" + from);
            });
        }
    }

    private static void Toast(string title, string join, ulong from, string name, string game, Action accept)
    {
        Social.QueueRefresh();
        Run(() =>
        {
            var sender = User(from) ?? new OverlayUser { SteamId = from };
            if (!string.IsNullOrWhiteSpace(name)) sender.PersonaName = name;
            return new OverlayRequest
            {
                Kind = OverlayKind.ConfirmAction, Title = title, User = sender,
                Message = (string.IsNullOrWhiteSpace(sender.PersonaName) ? "A friend" : sender.PersonaName) + " invited you to play " + (string.IsNullOrWhiteSpace(game) ? "a game" : game) + ".",
                PrimaryActionText = join, PrimaryAction = accept, SecondaryActionText = "Dismiss", SecondaryAction = () => Log.W("dismissed " + title + " from " + from),
            };
        });
    }

    // ---- window ----

    /// <summary>Builds the request and shows it on the thread pool; never throws, never blocks the caller.</summary>
    private static void Run(Func<OverlayRequest> build) => ThreadPool.QueueUserWorkItem(_ =>
    {
        if (Srv.Dedicated) return;   // no WinForms window in a dedicated server process
        try { var r = build(); if (EnsureInitialized()) { _svc!.Show(r); Log.W("overlay show " + r.Kind + " title=" + (r.Title ?? "")); } }
        catch (Exception ex) { Log.W("overlay show failed: " + ex); }
    });

    private static bool EnsureInitialized()
    {
        lock (Sync)
        {
            if (_svc != null) return true;
            if (_failed) return false;
            try
            {
                // An unhandled exception on the overlay thread would pop the WinForms exception dialog inside the game.
                try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); } catch (Exception ex) { Log.W("overlay exception mode: " + ex.Message); }
                Application.ThreadException += (s, e) => Log.W("overlay thread exception: " + e.Exception);
                var target = Target();
                var svc = new OverlayService();
                svc.OverlayActivated += OnActivated;
                svc.Initialize(new OverlayOptions { TargetWindowHandle = target, FollowTargetWindow = target != IntPtr.Zero, TopMost = true, DimBackground = true, Margin = 48 });
                _svc = svc;
                Log.W("overlay initialized target=0x" + target.ToInt64().ToString("X"));
                return true;
            }
            catch (Exception ex) { _failed = true; Log.W("overlay initialization failed: " + ex); return false; }
        }
    }

    /// <summary>GameOverlayActivated_t (331): { bool active, bool userInitiated, AppId, overlay pid }.</summary>
    private static void OnActivated(object? sender, OverlayActivatedEventArgs e)
    {
        var b = new byte[12]; b[0] = (byte)(e.Active ? 1 : 0); b[1] = (byte)(e.UserInitiated ? 1 : 0);
        BitConverter.GetBytes(Srv.C.ReportedAppId).CopyTo(b, 4); BitConverter.GetBytes((uint)Process.GetCurrentProcess().Id).CopyTo(b, 8);
        Hub.Post(331, b);
        Log.W("GameOverlayActivated Active=" + (e.Active ? 1 : 0));
    }

    private static IntPtr Target()
    {
        try
        {
            var p = Process.GetCurrentProcess();
            for (var i = 0; i < 20; i++) { p.Refresh(); if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle; Thread.Sleep(50); }
            return NativeMethods.GetForegroundWindow();
        }
        catch { return IntPtr.Zero; }
    }

    // ---- data from the friends model ----

    private static OverlayUser? Self() => Srv.SelfId == 0 ? null : User(Srv.SelfId);

    private static List<OverlayUser> People()
    {
        var l = Social.All().Where(u => u.Relationship != 0).Select(Map).OrderByDescending(u => u.PersonaState != 0).ThenBy(u => u.PersonaName).ThenBy(u => u.SteamId).ToList();
        var self = Self(); if (self != null && l.All(u => u.SteamId != self.SteamId)) l.Insert(0, self);
        return l;
    }

    private static OverlayUser? User(ulong id) => id == 0 ? null : Map(Social.Find(id)!);

    private static OverlayUser Map(SUser u)
    {
        var self = u.Id == Srv.SelfId;
        var app = self ? Srv.C.ReportedAppId : u.App;
        string status;
        if (u.Rich.TryGetValue("status", out var rs) && !string.IsNullOrWhiteSpace(rs)) status = rs;
        else if (u.Rich.TryGetValue("steam_display", out var sd) && !string.IsNullOrWhiteSpace(sd)) status = sd;
        else if (app != 0) status = (app == Srv.C.ReportedAppId ? "In game" : "Playing App " + app) + (u.Lobby != 0 ? " - Lobby " + u.Lobby : "");
        else status = new[] { "Offline", "Online", "Busy", "Away", "Snooze", "Looking to trade", "Looking to play", "Invisible" }[Math.Max(0, Math.Min(7, u.State))];
        return new OverlayUser
        {
            SteamId = u.Id, AccountId = (uint)(u.Id & 0xFFFFFFFF), PersonaName = u.Name ?? "", AppId = app, LobbyId = u.Lobby, PersonaState = u.State, HasFriend = u.HasFriend,
            FriendRelationship = u.Relationship, IsSelf = self, AvatarPng = Avatars.Png(u.Id) ?? new byte[0], RichPresence = new Dictionary<string, string>(u.Rich), Status = status,
        };
    }

    private static Dictionary<string, string> SettingsInfo() => new Dictionary<string, string>
    {
        ["AppID"] = Srv.C.ReportedAppId.ToString(), ["SteamID"] = Srv.SelfId.ToString(), ["Persona"] = Srv.SelfName, ["Language"] = Srv.C.Language, ["Server URL"] = Srv.C.Server,
    };
}
