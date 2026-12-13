using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Play;
using SKYNET.Aether.Client.Ui;
using SKYNET.Aether.Client.Platform;
using SKYNET.Aether.Client.Shell;
namespace SKYNET.Aether.Client.Services.Account;

/// <summary>
/// The client's own presence session on the server and what hangs off it: the signed-in user, the Users list and the Admin overview.
/// It is a port of the launcher's presence loop (resolve the active web user, long-poll the event stream, re-resolve when the token is
/// rejected) with its own <see cref="ServerClient"/>, and a client instance id of its own (the config's id plus "-aether"), because a second
/// launcher session with the same id would replace the WPF launcher's. It does not write the config (writes are <see cref="ConfigWriter"/>'s).
/// <para>
/// Threading: every field is touched on the UI thread only. The loop is an async method started on the UI thread, so each continuation
/// resumes there (the engine installs its synchronization context for the window thread); every I/O call runs in <c>Task.Run</c>.
/// </para>
/// </summary>
internal sealed class Account : IAccountView
{
    private const int RetryMs = 5000;           // no session / server unavailable (the launcher's presence behaviour)
    private const int AfterRejectMs = 1000;     // the launcher's pause after a rejected token
    private const int UsersMinGapMs = 2000;
    private const int UsersRefreshMs = 30000;

    private readonly ServerClient _client = new();
    private readonly AvatarImages _avatars;
    private readonly SemaphoreSlim _resolveGate = new(1, 1);
    private Action _invalidate = () => { };
    private CancellationTokenSource _wake = new();   // cancelled to cut a pending poll or wait short; replaced each time
    private bool _loopRunning;
    private bool _discoverNext = true;   // the first resolve may broadcast-discover the server; later ones never do (it blocks while the server is down)
    private bool _forceResolve;
    private bool _paused;                // the user signed out here: nothing may re-create a session until an explicit action
    private bool _markerError;
    private bool _markerUnreadable;
    private long _generation;
    private string? _webToken;
    private string? _webTokenUrl;
    private ulong? _expectedAuthSteamId;
    private bool _identityMismatch;
    private string? _sessionUrl;
    private bool _shutdown;
    private bool _resolvedOnce;
    private string? _lastUrl;            // the config's server URL at the last resolve (a discovered URL is not overwritten on every resolve)
    private bool _usersBusy;
    private long _usersAt = long.MinValue / 2;
    private bool _adminBusy;
    private string? _staleToken;         // the session of the server the user just moved away from: taken offline there before the new URL is configured

    public Account(AvatarImages avatars) { _avatars = avatars; }

    /// <summary>Seam (bound by the shell to a silent write): a resolve that found another server by discovery reports (the URL its config copy had, the URL found). Null = the URL is not kept.</summary>
    public Action<string, string>? PersistUrl { get; set; }

    /// <summary>The write of <see cref="PersistUrl"/>: the found URL replaces the stored one only while the file still holds the one the resolve started with (a URL saved in Options meanwhile is never overwritten).</summary>
    internal static Action<AppConfig> UrlCas(string before, string after) => c => { if (c.ServerUrl == before) c.ServerUrl = after; };

    /// <summary>The launcher's server client of this client's session: the PLAY flow and the capture card reach the server through it (<see cref="PlayServer"/>), with <see cref="BaseUrl"/>.</summary>
    public ServerClient Server => _client;

    public SessionKind Session { get; private set; } = SessionKind.Checking;
    public WebUser? User { get; private set; }
    public bool IsAdmin { get; private set; }
    /// <summary>A user is known: a transient server error (Unavailable) keeps the header, profile and Admin entry; NotLoggedIn and sign-out clear the user.</summary>
    public bool IsSignedIn => Session == SessionKind.SignedIn && User is not null;
    public bool SignOutMarkerError => _markerError;
    public bool SignOutMarkerUnreadable => _markerUnreadable;
    public bool SignInIdentityMismatch => _identityMismatch;
    public bool IsLoginHeld => _paused;

    /// <summary>The server's base URL once a resolve has configured it (never the client's built-in default), else null.</summary>
    public string? BaseUrl => _resolvedOnce ? _client.BaseUrl : null;

    /// <summary>The Users screen is shown: the list is refreshed after presence events and every 30 s.</summary>
    public bool UsersVisible { get; set; }
    public IReadOnlyList<WebUser> Users { get; private set; } = Array.Empty<WebUser>();
    public bool UsersLoaded { get; private set; }
    public bool UsersFailed { get; private set; }

    public AdminOverview? Admin { get; private set; }
    public bool AdminLoaded { get; private set; }

    /// <summary>Called once by the shell when the window exists: the re-render hook, then the loop starts.</summary>
    public void Start(Action invalidate)
    {
        _invalidate = invalidate;
        ConfigureClientFromConfig();
        try { _paused = SignOutMarker.IsSet(); if (_paused) Session = SessionKind.NotLoggedIn; }
        catch { _paused = true; _markerError = _markerUnreadable = true; Session = SessionKind.NotLoggedIn; }
        EnsureLoop();
    }

    /// <summary>Schedules a normal session resolve unless an explicit sign-out or a confirmed missing session is holding adoption.</summary>
    public void Refresh()
    {
        if (_shutdown) return;
        if (_paused) return;
        _forceResolve = true;
        Wake();
        EnsureLoop();
    }

    /// <summary>
    /// Options saved a server setting: the session is resolved once now, WITH discovery (as the launcher's RefreshSessionAsync: an unreachable saved URL and auto-discover on broadcast for
    /// the server). When the URL changed, the old session does not stay: its token is dropped and the resolve first sends "offline" to the OLD server with the OLD token (on the pool; the new
    /// URL is configured only after that), so neither does the old server keep this client online until its timeout nor does the old token travel to the new server. UI thread.
    /// </summary>
    public void ServerSettingsSaved(bool urlChanged)
    {
        if (_shutdown) return;
        if (_paused) { ConfigureClientFromConfig(); _discoverNext = true; return; }
        if (urlChanged && !string.IsNullOrEmpty(_client.CurrentToken)) _staleToken = _client.CurrentToken;
        _discoverNext = true;
        Refresh();
    }

    /// <summary>Opens the server's login page in the browser and resolves again; the retry loop notices the login.</summary>
    public void Login(string? fallbackUrl)
    {
        long epoch;
        try { epoch = SignOutMarker.Epoch(); } catch { _markerError = _markerUnreadable = true; return; }
        var baseUrl = BaseUrl;
        Browser.Open(baseUrl is null ? fallbackUrl : baseUrl + "login");
        try { _markerError = !SignOutMarker.TryClear(epoch); _markerUnreadable = false; } catch { _markerError = _markerUnreadable = true; }
        _paused = false;
        Refresh();
    }

    /// <summary>Invalidates an in-flight in-app authentication when its form is reset or changed.</summary>
    public void InvalidateAuth() => ++_generation;

    /// <summary>
    /// The in-app login form's submit (plan-A20, <c>AuthScreen</c>): POSTs the new bearer-token endpoint and, on success, routes
    /// through <see cref="Apply"/> exactly as the browser-login/presence-resolve path already does - every existing consumer
    /// (header, drawer, Admin nav, avatar cache) updates the same way. Returns null on success, a machine-readable reason code
    /// on failure (never a localized string - the screen maps it to a client-only Loc key).
    /// </summary>
    public async Task<string?> LoginAsync(string username, string password, bool rememberMe)
    {
        var generation = ++_generation;
        RevokeOwnedWebToken();
        DropPresenceToken();
        _paused = true;
        Wake();
        long markerEpoch;
        try { markerEpoch = SignOutMarker.Epoch(); } catch { _markerError = _markerUnreadable = true; return "state_unavailable"; }
        var authUrl = _client.BaseUrl;
        var result = await Task.Run(() => _client.LoginWebAsync(username, password, rememberMe, setCurrentToken: false, baseUrl: authUrl));
        if (!result.Ok || result.User is null) return result.Reason ?? "invalid_credentials";
        if (generation != _generation || _shutdown) { _ = _client.LogoutWebAsync(result.Token, authUrl); return "invalid_credentials"; }
        try { if (!SignOutMarker.TryClear(markerEpoch)) { _markerError = true; _ = _client.LogoutWebAsync(result.Token, authUrl); return "state_unavailable"; } _markerError = _markerUnreadable = false; }
        catch { _markerError = _markerUnreadable = true; _ = _client.LogoutWebAsync(result.Token, authUrl); return "state_unavailable"; }
        _paused = false; _identityMismatch = false; _expectedAuthSteamId = result.User.SteamId; _webToken = result.Token; _webTokenUrl = authUrl; _client.AcceptToken(null);
        Apply(SessionResult.Ok(result.User, result.Token));
        _forceResolve = true; EnsureLoop();
        return null;
    }

    /// <summary>The in-app register form's submit (plan-A20, <c>AuthScreen</c>); same success path as <see cref="LoginAsync"/>.</summary>
    public async Task<string?> RegisterAsync(string username, string password, string confirmPassword)
    {
        var generation = ++_generation;
        RevokeOwnedWebToken();
        DropPresenceToken();
        _paused = true;
        Wake();
        long markerEpoch;
        try { markerEpoch = SignOutMarker.Epoch(); } catch { _markerError = _markerUnreadable = true; return "state_unavailable"; }
        var authUrl = _client.BaseUrl;
        var result = await Task.Run(() => _client.RegisterWebAsync(username, password, confirmPassword, setCurrentToken: false, baseUrl: authUrl));
        if (!result.Ok || result.User is null) return result.Reason ?? "registration_failed";
        if (generation != _generation || _shutdown) { _ = _client.LogoutWebAsync(result.Token, authUrl); return "registration_failed"; }
        try { if (!SignOutMarker.TryClear(markerEpoch)) { _markerError = true; _ = _client.LogoutWebAsync(result.Token, authUrl); return "state_unavailable"; } _markerError = _markerUnreadable = false; }
        catch { _markerError = _markerUnreadable = true; _ = _client.LogoutWebAsync(result.Token, authUrl); return "state_unavailable"; }
        _paused = false; _identityMismatch = false; _expectedAuthSteamId = result.User.SteamId; _webToken = result.Token; _webTokenUrl = authUrl; _client.AcceptToken(null);
        Apply(SessionResult.Ok(result.User, result.Token));
        _forceResolve = true; EnsureLoop();
        return null;
    }

    /// <summary>
    /// Persists the local no-adoption hold before network I/O, drops the local user immediately and closes only tokens Aether owns.
    /// </summary>
    public void SignOut()
    {
        ++_generation;
        _paused = true;
        try { SignOutMarker.Set(true); _markerError = _markerUnreadable = false; } catch { _markerError = _markerUnreadable = true; }
        Wake();
        var offlineToken = _client.CurrentToken;   // the session of this press, not whatever exists when the pool runs the call
        var webToken = _webToken;
        var sessionUrl = _sessionUrl ?? _webTokenUrl ?? _client.BaseUrl;
        _webToken = null;
        _webTokenUrl = null;
        _expectedAuthSteamId = null;
        _identityMismatch = false;
        _sessionUrl = null;
        Session = SessionKind.NotLoggedIn;
        User = null;
        IsAdmin = false;
        Users = Array.Empty<WebUser>();
        UsersLoaded = false;
        UsersFailed = false;
        Admin = null;
        AdminLoaded = false;
        _ = Task.Run(async () =>
        {
            _client.GoOffline(offlineToken, sessionUrl);
            await _client.LogoutWebAsync(webToken, sessionUrl);
        });
        _invalidate();
    }

    /// <summary>After the window closed: ends the loop and tells the server this launcher session is gone (bounded to 2 s by the client).</summary>
    public void Shutdown()
    {
        _shutdown = true;
        Wake();
        _client.GoOffline();
    }

    private void Wake()
    {
        var old = _wake;
        _wake = new CancellationTokenSource();
        old.Cancel();
        old.Dispose();
    }

    private void EnsureLoop()
    {
        if (_loopRunning) return;
        _loopRunning = true;
        _ = RunLoopAsync();
    }

    private async Task RunLoopAsync()
    {
        var failed = false;
        try { await LoopAsync(); }
        catch (Exception) { failed = true; }
        finally
        {
            _loopRunning = false;
            if (!_paused && !_shutdown)
            {
                if (failed) _ = RestartLoopAfterDelayAsync();
                else EnsureLoop();
            }
        }
    }

    private async Task RestartLoopAfterDelayAsync()
    {
        await Task.Delay(RetryMs);
        if (!_paused && !_shutdown) EnsureLoop();
    }

    private async Task LoopAsync()
    {
        string? cursor = null;
        while (!_shutdown && !_paused)
        {
            if (_forceResolve || string.IsNullOrEmpty(_client.CurrentToken))
            {
                _forceResolve = false;
                await ResolveAsync();
                cursor = null;
                if (_shutdown || _paused) break;
                if (string.IsNullOrEmpty(_client.CurrentToken))
                {
                    if (_forceResolve) continue;   // a Refresh arrived while this resolve ran: honour it now, not after the retry delay
                    await DelayAsync(RetryMs);
                    continue;
                }
                if (UsersVisible) _ = LoadUsersAsync();
            }

            var token = _client.CurrentToken;
            var wake = _wake.Token;
            EventPollResult r;
            try { r = await Task.Run(() => _client.PollEventsAsync(token, cursor, cursor == null ? 0 : 20000, wake)); }
            catch (OperationCanceledException) { continue; }   // woken: the flags are looked at again at the top
            if (_shutdown || _paused) break;

            switch (r.Status)
            {
                case HeartbeatResult.Ok:
                    cursor = r.Cursor;
                    if (Session == SessionKind.Unavailable && User is not null) { Session = SessionKind.SignedIn; _invalidate(); }
                    MaybeLoadUsers(r.PresenceChanged);
                    break;
                case HeartbeatResult.Unauthorized:
                    // Only the current token may start a re-resolve (a newer session may already exist), then the launcher's short pause.
                    if (_client.CurrentToken == token) await ResolveAsync();
                    cursor = null;
                    await DelayAsync(AfterRejectMs);
                    break;
                default:
                    if (Session == SessionKind.SignedIn) { Session = SessionKind.Unavailable; _invalidate(); }
                    await DelayAsync(RetryMs);
                    break;
            }
        }
    }

    private async Task DelayAsync(int ms)
    {
        try { await Task.Delay(ms, _wake.Token); }
        catch (OperationCanceledException) { }
    }

    private sealed record ConfigRead(AppConfig? Config);

    /// <summary>
    /// AppConfig.ClientInstanceId is a NEW guid on every deserialization, so a config without the field (or no config at all) would open a new
    /// launcher session on every resolve and leave the old ones ONLINE until the presence timeout. One id per process instead; the file's own id wins.
    /// </summary>
    private static readonly string FallbackInstanceId = Guid.NewGuid().ToString("N");

    private static ConfigRead LoadConfig()
    {
        try
        {
            var path = Path.Combine(ConfigStore.RootDir, "config.json");
            AppConfig cfg;
            var fileId = false;
            if (File.Exists(path))
            {
                cfg = ConfigFile.Load(path);
                fileId = FileHasInstanceId(path);
            }
            else cfg = new AppConfig();
            if (!fileId) cfg.ClientInstanceId = FallbackInstanceId;
            return new ConfigRead(cfg);
        }
        catch { return new ConfigRead(null); }
    }

    private void ConfigureClientFromConfig()
    {
        var cfg = LoadConfig().Config;
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.ServerUrl)) return;
        _client.Configure(cfg.ServerUrl);
        _lastUrl = cfg.ServerUrl;
        _resolvedOnce = true;
    }

    /// <summary>True when the JSON root has a non-empty string <c>clientInstanceId</c>.</summary>
    private static bool FileHasInstanceId(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var doc = System.Text.Json.JsonDocument.Parse(fs);
        return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
            && doc.RootElement.TryGetProperty("clientInstanceId", out var p)
            && p.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrEmpty(p.GetString());
    }

    /// <summary>Resolves the active web user and opens (or replaces) this client's launcher session. UI thread; does nothing while signed out here.</summary>
    private async Task ResolveAsync()
    {
        var generation = _generation;
        await _resolveGate.WaitAsync();
        try
        {
            if (_paused || _shutdown || generation != _generation) return;
            long markerEpoch;
            try
            {
                var marker = SignOutMarker.Snapshot();
                if (marker.SignedOut) { HoldForSharedMarker(); return; }
                markerEpoch = marker.Epoch;
                _markerError = _markerUnreadable = false;
            }
            catch { _markerError = _markerUnreadable = true; HoldForSharedMarker(); return; }
            var discover = _discoverNext;
            _discoverNext = false;
            var stale = _staleToken;
            _staleToken = null;
            if (!string.IsNullOrEmpty(stale)) await Task.Run(() => _client.GoOffline(stale));   // still configured for the old server here; also drops the cached token

            var cfg = (await Task.Run(LoadConfig)).Config;
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.ServerUrl)) { Apply(SessionResult.Unavailable()); return; }
            cfg.ClientInstanceId += "-aether";   // the in-memory copy only
            if (!discover && cfg.ServerUrl != _lastUrl) _client.Configure(cfg.ServerUrl);
            _lastUrl = cfg.ServerUrl;
            _resolvedOnce = true;
            var before = cfg.ServerUrl;   // this resolve's own copy: the value discovery may replace

            var result = await Task.Run(() => _client.ResolveSessionAsync(cfg, presence: true, discover: discover, setCurrentToken: false));
            try
            {
                var marker = SignOutMarker.Snapshot();
                if (marker.SignedOut || marker.Epoch != markerEpoch)
                {
                    if (result.Status == SessionStatus.Authenticated) await Task.Run(() => _client.GoOffline(result.AccessToken, cfg.ServerUrl));
                    HoldForSharedMarker();
                    return;
                }
            }
            catch
            {
                _markerError = _markerUnreadable = true;
                if (result.Status == SessionStatus.Authenticated) await Task.Run(() => _client.GoOffline(result.AccessToken, cfg.ServerUrl));
                HoldForSharedMarker();
                return;
            }
            if (!string.Equals(cfg.ServerUrl, before, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(cfg.ServerUrl)) PersistUrl?.Invoke(before, cfg.ServerUrl);   // a server found by discovery is kept, as the launcher does
            if (_paused || _shutdown || generation != _generation)
            {
                // Signed out while the resolve ran: the session it just made must not stay.
                if (result.Status == SessionStatus.Authenticated) await Task.Run(() => _client.GoOffline(result.AccessToken, cfg.ServerUrl));
                return;
            }
            if (result.Status == SessionStatus.Authenticated && result.User is not null
                && !SessionIdentityPolicy.Matches(_expectedAuthSteamId, result.User.SteamId))
            {
                _identityMismatch = true;
                try { SignOutMarker.Set(true); _markerError = _markerUnreadable = false; }
                catch { _markerError = _markerUnreadable = true; }
                await Task.Run(() => _client.GoOffline(result.AccessToken, cfg.ServerUrl));
                HoldForSharedMarker();
                return;
            }
            if (result.Status == SessionStatus.Authenticated) _expectedAuthSteamId = null;
            if (result.Status == SessionStatus.NotLoggedIn) RevokeOwnedWebToken();
            if (result.Status == SessionStatus.Authenticated) { _client.AcceptToken(result.AccessToken); _sessionUrl = cfg.ServerUrl; }
            else if (result.Status == SessionStatus.NotLoggedIn) _client.AcceptToken(null);
            Apply(result);
            if (result.Status == SessionStatus.NotLoggedIn) _paused = true;
        }
        finally { _resolveGate.Release(); }
    }

    private void HoldForSharedMarker()
    {
        ++_generation;
        _paused = true;
        var token = _client.CurrentToken;
        var webToken = _webToken;
        var url = _sessionUrl ?? _webTokenUrl ?? _client.BaseUrl;
        _webToken = null;
        _webTokenUrl = null;
        _expectedAuthSteamId = null;
        _sessionUrl = null;
        _client.AcceptToken(null);
        User = null;
        IsAdmin = false;
        Session = SessionKind.NotLoggedIn;
        Users = Array.Empty<WebUser>();
        UsersLoaded = UsersFailed = false;
        Admin = null;
        AdminLoaded = false;
        _ = Task.Run(async () =>
        {
            _client.GoOffline(token, url);
            await _client.LogoutWebAsync(webToken, url);
        });
        _invalidate();
    }

    private void RevokeOwnedWebToken()
    {
        var token = _webToken;
        var url = _webTokenUrl;
        _webToken = null;
        _webTokenUrl = null;
        _expectedAuthSteamId = null;
        if (!string.IsNullOrWhiteSpace(token)) _ = _client.LogoutWebAsync(token, url ?? _client.BaseUrl);
    }

    private void DropPresenceToken()
    {
        var token = _client.CurrentToken;
        var url = _sessionUrl ?? _client.BaseUrl;
        _client.AcceptToken(null);
        _sessionUrl = null;
        if (!string.IsNullOrWhiteSpace(token)) _ = Task.Run(() => _client.GoOffline(token, url));
    }

    /// <summary>
    /// The server base URL and a session token for a game update, as the launcher's settings window gets them: the presence session's token, else a probe session (identity
    /// only, never presence). A null token means no signed-in user; the update code then reports "not signed in" itself. UI thread.
    /// </summary>
    public async Task<(string? BaseUrl, string? Token)> UpdateAccessAsync(CancellationToken ct)
    {
        if (_paused) return (BaseUrl, null);
        var token = _client.CurrentToken;
        if (string.IsNullOrEmpty(token))
        {
            var cfg = (await Task.Run(LoadConfig, ct)).Config;
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.ServerUrl)) return (null, null);
            cfg.ClientInstanceId += "-aether";
            if (!_resolvedOnce) _client.Configure(cfg.ServerUrl);   // no resolve yet: the probe goes to the configured URL
            var result = await Task.Run(() => _client.ResolveSessionAsync(cfg, presence: false, discover: false), ct);
            token = result.Status == SessionStatus.Authenticated ? result.AccessToken : null;
        }
        return (_client.BaseUrl, string.IsNullOrEmpty(token) ? null : token);
    }

    private void Apply(SessionResult r)
    {
        switch (r.Status)
        {
            case SessionStatus.Authenticated when r.User is not null:
                if (r.User.SteamId != User?.SteamId)
                {
                    // A different web user: nothing of the previous one may stay on screen.
                    Users = Array.Empty<WebUser>();
                    UsersLoaded = false;
                    UsersFailed = false;
                    Admin = null;
                    AdminLoaded = false;
                }
                User = r.User;
                IsAdmin = r.User.IsAdmin;
                Session = SessionKind.SignedIn;
                _avatars.Set(r.User.SteamId, r.User.AvatarPng);
                break;
            case SessionStatus.NotLoggedIn:
                User = null;
                IsAdmin = false;
                Session = SessionKind.NotLoggedIn;
                Users = Array.Empty<WebUser>();
                UsersLoaded = false;
                UsersFailed = false;
                Admin = null;
                AdminLoaded = false;
                break;
            default:
                Session = SessionKind.Unavailable;
                break;
        }
        _invalidate();
    }

    /// <summary>
    /// A successful self-edit of persona and/or avatar (the profile modal's own Save, already confirmed by the server): mutates the cached
    /// <see cref="WebUser"/> in place (the same instance the header and drawer already read) and the avatar cache, then re-renders at once,
    /// the same idiom <see cref="Apply"/> uses on sign-in. Either argument may be null (that part did not change). UI thread.
    /// </summary>
    public void ApplySelfProfile(string? newName, byte[]? newAvatarPng)
    {
        if (User is not { } u) return;
        if (newName is not null) u.DisplayName = newName;
        if (newAvatarPng is not null)
        {
            u.AvatarPng = newAvatarPng;
            _avatars.Set(u.SteamId, newAvatarPng);
        }
        _invalidate();
    }

    // ---- Users ----

    /// <summary>The Users screen opened or closed (called by the shell); opening loads the list.</summary>
    public void ShowUsers(bool visible)
    {
        UsersVisible = visible;
        if (visible && IsSignedIn) _ = LoadUsersAsync();
    }

    private void MaybeLoadUsers(bool presenceChanged)
    {
        if (!UsersVisible || _usersBusy) return;
        var since = Environment.TickCount64 - _usersAt;
        if ((presenceChanged && since >= UsersMinGapMs) || since >= UsersRefreshMs) _ = LoadUsersAsync();
    }

    /// <summary>
    /// /api/users lists every user including the caller, and the client returns an empty list for any failure, so a raw-empty list is a
    /// failure or a stale token, never "a one-user server": re-resolve once and retry once; still empty keeps the previous list and flags it.
    /// Only then is the caller removed from the list.
    /// </summary>
    private async Task LoadUsersAsync()
    {
        if (_usersBusy) return;
        _usersBusy = true;
        try
        {
            var token = _client.CurrentToken;
            if (string.IsNullOrEmpty(token) || _paused) return;
            var list = await Task.Run(() => _client.GetUsersAsync(token));
            if (list.Count == 0 && !_paused && !_shutdown)
            {
                await ResolveAsync();
                token = _client.CurrentToken;
                list = string.IsNullOrEmpty(token) ? new List<WebUser>() : await Task.Run(() => _client.GetUsersAsync(token));
            }
            if (_paused || _shutdown) return;
            _usersAt = Environment.TickCount64;
            UsersLoaded = true;
            if (list.Count == 0) UsersFailed = true;
            else
            {
                UsersFailed = false;
                foreach (var u in list) _avatars.Set(u.SteamId, u.AvatarPng);
                var self = User?.SteamId ?? 0;
                Users = list.Where(u => u.SteamId != self).ToList();
            }
            _invalidate();
        }
        finally { _usersBusy = false; }
    }

    // ---- Admin ----

    /// <summary>Loads the overview (opening the Admin screen, REFRESH). No timer.</summary>
    public async void LoadAdmin()
    {
        if (_adminBusy) return;
        _adminBusy = true;
        try
        {
            var token = _client.CurrentToken;
            var overview = string.IsNullOrEmpty(token) ? null : await Task.Run(() => _client.GetAdminOverviewAsync(token));
            if (_paused || _shutdown) return;
            Admin = overview;
            AdminLoaded = true;
            _invalidate();
            if (overview is null) return;

            // The overview carries no avatars; they are fetched by account id (the client caches them for 5 minutes).
            var users = overview.Users.Where(u => u.AccountId != 0).ToList();
            await Task.Run(() => Task.WhenAll(users.Select(async u =>
            {
                var png = await _client.FetchAvatarAsync(u.AccountId).ConfigureAwait(false);
                if (png is { Length: > 0 }) _avatars.Set(u.SteamId, png);
            })));
            if (!_paused && !_shutdown && ReferenceEquals(Admin, overview)) _invalidate();
        }
        catch (Exception) { /* a failed load shows as the empty state */ }
        finally { _adminBusy = false; }
    }
}
