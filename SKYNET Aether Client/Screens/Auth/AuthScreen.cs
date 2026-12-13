using System.Net;
using AetherUI.Events;
using AetherUI.Runtime;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Account;
using SKYNET.Aether.Client.Ui;
namespace SKYNET.Aether.Client.Screens.Auth;

/// <summary>
/// The in-app login/register screen (plan-A20): a dedicated Screen (<c>ShellView.Screen.Login</c>), not a modal, ported from
/// the real <c>Login.cshtml</c>/<c>Register.cshtml</c> markup and their <c>auth-*</c> CSS classes (<c>wwwroot/css/pages/auth.css</c>),
/// with one mode toggle mirroring how the two web pages cross-link each other. Submits through the new bearer-token
/// endpoints via <see cref="Account.LoginAsync"/>/<see cref="Account.RegisterAsync"/>; a failure reason code from the server
/// (never shown raw) is mapped to a client-only Loc key here. On success this screen does not touch the signed-in state
/// itself - that is <see cref="Account.Apply"/>'s job, reached through the same path the browser-login/presence-resolve
/// flow already uses - it only calls the <c>onSignedIn</c> callback the constructor was given so the shell switches back
/// to the library.
/// <para>Ids: auth-username, auth-password, auth-confirm, auth-remember, auth-submit, auth-toggle, auth-error. UI thread only.</para>
/// </summary>
internal sealed class AuthScreen
{
    private enum AuthMode { Login, Register }

    private readonly Account _account;
    private readonly Action _invalidate;
    private readonly Action _onPress;
    private readonly Action _onSignedIn;

    private AuthMode _mode = AuthMode.Login;
    private string _username = "";
    private string _password = "";
    private string _confirmPassword = "";
    private bool _rememberMe;
    private bool _busy;
    private LocText? _error;
    private int _gen;   // bumped by Reset/mode switch so a stale in-flight submit cannot apply its result after the form moved on

    public AuthScreen(Account account, Action invalidate, Action onPress, Action onSignedIn)
    {
        _account = account;
        _invalidate = invalidate;
        _onPress = onPress;
        _onSignedIn = onSignedIn;
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>Back to the login mode with empty fields; called by the shell whenever the screen is shown.</summary>
    public void Reset()
    {
        _gen++;
        _account.InvalidateAuth();
        _mode = AuthMode.Login;
        _username = "";
        _password = "";
        _confirmPassword = "";
        _rememberMe = false;
        _busy = false;
        _error = null;
    }

    private void SetMode(AuthMode mode)
    {
        if (_mode == mode) return;
        _gen++;
        _account.InvalidateAuth();
        _mode = mode;
        _password = "";
        _confirmPassword = "";
        _busy = false;
        _error = null;
        _invalidate();
    }

    public void SubmitLogin()
    {
        if (_busy) return;
        _ = SubmitLoginAsync();
    }

    public void SubmitRegister()
    {
        if (_busy) return;
        _ = SubmitRegisterAsync();
    }

    private async Task SubmitLoginAsync()
    {
        var gen = _gen;
        _error = null;
        _busy = true;
        _invalidate();
        try
        {
            var reason = await _account.LoginAsync(_username, _password, _rememberMe);
            if (gen != _gen) return;   // the form moved on (Reset/mode switch) while this call was in flight
            if (reason is not null) { _error = new LocText(ReasonKey(reason, AuthMode.Login)); return; }
            _onSignedIn();
        }
        finally
        {
            if (gen == _gen) { _busy = false; _invalidate(); }
        }
    }

    private async Task SubmitRegisterAsync()
    {
        var gen = _gen;
        _error = null;
        _busy = true;
        _invalidate();
        try
        {
            var reason = await _account.RegisterAsync(_username, _password, _confirmPassword);
            if (gen != _gen) return;
            if (reason is not null) { _error = new LocText(ReasonKey(reason, AuthMode.Register)); return; }
            _onSignedIn();
        }
        finally
        {
            if (gen == _gen) { _busy = false; _invalidate(); }
        }
    }

    /// <summary>
    /// Maps a server reason code (plan-A20 §5: machine-readable, never localized text) to a client-only Loc key. An
    /// unrecognised code falls back to the current mode's own generic failure key, so a future server-side code never
    /// surfaces raw text here.
    /// </summary>
    private static string ReasonKey(string reason, AuthMode mode) => reason switch
    {
        "invalid_credentials" => "Auth.Login.InvalidCredentials",
        "passwords_differ" => "Auth.Register.PasswordsDiffer",
        "registration_failed" => "Auth.Register.CreateFailed",
        "state_unavailable" => "Client.SessionPolicy.Error",
        _ => mode == AuthMode.Login ? "Auth.Login.InvalidCredentials" : "Auth.Register.CreateFailed"
    };

    public void Render(MarkupWriter w)
    {
        w.WriteLiteral("<div class=\"ui-auth-backdrop\"><div class=\"auth-box\">");
        w.WriteLiteral("<div class=\"auth-row\"><img src=\"" + AssetImages.Scheme + "skynet-logo.png\" alt=\"SKYNET\" class=\"auth-img\">");
        w.WriteLiteral("<div class=\"auth-box-2\"><h1 class=\"auth-heading\">SKYNET<span class=\"auth-label\">EMU</span></h1></div></div>");

        w.WriteLiteral("<div class=\"ui-auth-card\">");
        if (_mode == AuthMode.Login) RenderLogin(w); else RenderRegister(w);
        w.WriteLiteral("</div></div></div>");
    }

    private void RenderLogin(MarkupWriter w)
    {
        w.WriteLiteral("<h2 class=\"auth-title\">" + E(Loc.T("Auth.Login.Title")) + "</h2>");
        if (_error is { } err) w.WriteLiteral("<div id=\"auth-error\" class=\"ui-alert ui-alert--danger\">" + E(err.Display) + "</div>");

        w.WriteLiteral("<div class=\"auth-form\"><div><label class=\"ui-label\">" + E(Loc.T("Auth.Login.Username")) + "</label>");
        w.WriteLiteral("<input id=\"auth-username\" type=\"text\" autocomplete=\"username\" class=\"ui-input ui-input--md\" value=\"" + E(_username) + "\"");
        w.WriteEventAttribute("oninput", (UiEventHandler)(e => _username = e.Value ?? ""));
        w.WriteLiteral("></div><div><label class=\"ui-label\">" + E(Loc.T("Auth.Login.Password")) + "</label>");
        w.WriteLiteral("<input id=\"auth-password\" type=\"password\" autocomplete=\"current-password\" class=\"ui-input ui-input--md\" value=\"" + E(_password) + "\"");
        w.WriteEventAttribute("oninput", (UiEventHandler)(e => _password = e.Value ?? ""));
        w.WriteLiteral("></div>");

        w.WriteLiteral("<label class=\"auth-label-2\"><input id=\"auth-remember\" type=\"checkbox\" class=\"auth-field\"" + (_rememberMe ? " checked" : "") + "");
        w.WriteEventAttribute("onclick", (Action)(() => _rememberMe = !_rememberMe));
        w.WriteLiteral("><span class=\"ui-hint\">" + E(Loc.T("Auth.Login.Remember")) + "</span></label>");

        var canSubmit = !_busy;
        w.WriteLiteral("<button id=\"auth-submit\" class=\"auth-title-2" + (canSubmit ? "\"" : " ui-btn--dims\" disabled"));
        if (canSubmit) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); SubmitLogin(); }));
        w.WriteLiteral(">" + E(Loc.T("Auth.Login.Title")) + "</button></div>");

        w.WriteLiteral("<div class=\"ui-auth-footer\"><p class=\"ui-note\">" + E(Loc.T("Auth.Login.NoAccount")) + " ");
        w.WriteLiteral("<a id=\"auth-toggle\" class=\"auth-sign-up\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); SetMode(AuthMode.Register); }));
        w.WriteLiteral(">" + E(Loc.T("Auth.Login.SignUp")) + "</a></p></div>");
    }

    private void RenderRegister(MarkupWriter w)
    {
        w.WriteLiteral("<h2 class=\"auth-title\">" + E(Loc.T("Auth.Register.Title")) + "</h2>");
        if (_error is { } err) w.WriteLiteral("<div id=\"auth-error\" class=\"ui-alert ui-alert--danger\">" + E(err.Display) + "</div>");

        w.WriteLiteral("<div class=\"auth-form\"><div><label class=\"ui-label\">" + E(Loc.T("Auth.Login.Username")) + "</label>");
        w.WriteLiteral("<input id=\"auth-username\" type=\"text\" autocomplete=\"username\" class=\"ui-input ui-input--md\" value=\"" + E(_username) + "\"");
        w.WriteEventAttribute("oninput", (UiEventHandler)(e => _username = e.Value ?? ""));
        w.WriteLiteral("></div><div><label class=\"ui-label\">" + E(Loc.T("Auth.Login.Password")) + "</label>");
        w.WriteLiteral("<input id=\"auth-password\" type=\"password\" autocomplete=\"new-password\" class=\"ui-input ui-input--md\" value=\"" + E(_password) + "\"");
        w.WriteEventAttribute("oninput", (UiEventHandler)(e => _password = e.Value ?? ""));
        w.WriteLiteral("></div><div><label class=\"ui-label\">" + E(Loc.T("Auth.Register.Confirm")) + "</label>");
        w.WriteLiteral("<input id=\"auth-confirm\" type=\"password\" autocomplete=\"new-password\" class=\"ui-input ui-input--md\" value=\"" + E(_confirmPassword) + "\"");
        w.WriteEventAttribute("oninput", (UiEventHandler)(e => _confirmPassword = e.Value ?? ""));
        w.WriteLiteral("></div>");

        var canSubmit = !_busy;
        w.WriteLiteral("<button id=\"auth-submit\" class=\"auth-title-3" + (canSubmit ? "\"" : " ui-btn--dims\" disabled"));
        if (canSubmit) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); SubmitRegister(); }));
        w.WriteLiteral(">" + E(Loc.T("Auth.Register.Title")) + "</button></div>");

        w.WriteLiteral("<div class=\"ui-auth-footer\"><p class=\"ui-note\">" + E(Loc.T("Auth.Register.HaveAccount")) + " ");
        w.WriteLiteral("<a id=\"auth-toggle\" class=\"auth-sign-up\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); SetMode(AuthMode.Login); }));
        w.WriteLiteral(">" + E(Loc.T("Auth.Register.SignIn")) + "</a></p></div>");
    }
}
