using System.Globalization;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Platform;
using SKYNET.Aether.Client.Services.Config;
using SKYNET.Aether.Client.Ui;
using SKYNET.Aether.Client.Screens.Library;
namespace SKYNET.Aether.Client.Dialogs.GameSettings;

/// <summary>The fields of the settings form (the ones the launcher's game settings window shows), as one comparable value.</summary>
internal sealed record GameValues(string Name, string Exe, string Args, uint AppId, string Url, string Lang, bool Active, bool Diag, bool Dump)
{
    public static GameValues From(GameEntry g) => new(g.Name ?? "", g.ExecutablePath ?? "", g.LaunchArguments ?? "", g.AppId, g.Ini?.ServerUrl ?? "", g.Ini?.Language ?? "",
        g.Ini?.UseActiveWebUser ?? true, g.Ini?.DiagnoseProblems ?? false, g.Ini?.DiagnoseDump ?? false);

    /// <summary>The text fields trimmed, as Apply trims them.</summary>
    public GameValues Trimmed() => this with { Name = Name.Trim(), Exe = Exe.Trim(), Args = Args.Trim(), Url = Url.Trim(), Lang = Lang.Trim() };

    /// <summary>The same values, with a URL that differs only as the launcher normalises it (IniWriter adds the trailing slash on every launch) counted equal.</summary>
    public bool SameAs(GameValues o) => this with { Url = UrlKey(Url) } == o with { Url = UrlKey(o.Url) };

    private static string UrlKey(string u)
    {
        var t = u.Trim();
        return t.Length == 0 || t.EndsWith('/') ? t : t + "/";
    }
}

/// <summary>
/// The game settings screen's logic (the markup is in GameScreen.cs; no engine types here): the launcher's game settings window as a screen. The form holds its own copy of the game as the
/// library last read it (<see cref="Open"/>): reloads and the config poll never touch it, a warn line says when the file's version differs. The apply rules are the window's own: a blank
/// name, URL or language keeps the old value, a blank AppId keeps the old one, a non-blank AppId that is not a number is an info dialog and nothing is saved, texts are trimmed, the server URL
/// is not normalised (the launcher does that at launch) and Dump keeps its value while Diagnose is off. SAVE and LAUNCH NOW write ONLY the fields that differ from what the form opened with,
/// as absolute values on a fresh copy of the file, so a stale form never undoes what the launcher wrote meanwhile (every launch rewrites <c>Ini.ServerUrl</c>); nothing differs = no write.
/// The icon of a CHANGE is held until SAVE (the launcher stores it at once, in memory; Cancel then still kept it until some later save). Changing the executable or the AppId of a game
/// that is being updated or played is refused. Every outside thing is a seam. UI thread; <c>_gen</c> ends the continuations of a screen that was left.
/// </summary>
internal sealed class GameForm
{
    private const string Owner = "gamesettings";

    private readonly ConfigWriter _writer;
    private readonly Modals _modals;
    private readonly PickGate _gate;
    private readonly Func<string, byte[]?> _extractIcon;       // pool
    private readonly Func<string, bool> _gameBusy;              // the game's update or a run of it is active
    private readonly Func<string, bool> _updateActive;          // the game's update is active (LAUNCH NOW refuses)
    private readonly Action<string> _updatesOpen;               // the updates block goes back to "not checked" (the exe changed)
    private readonly Func<string, GameEntry?> _gameById;
    private readonly Func<Task> _reloadNow;
    private readonly Func<GameEntry, Task<bool>> _play;
    private readonly Action<LocText?, bool> _setStatus;
    private readonly Action _leave;
    private readonly Action _invalidate;
    private readonly Func<int, Task> _delay;

    private bool _open;
    private int _gen;
    private GameValues _base = new("", "", "", 0, "", "", true, false, false);
    private Task<byte[]?>? _iconJob;   // the newest CHANGE's extraction
    private bool _saving, _launching, _said;

    public GameForm(ConfigWriter writer, Modals modals, PickGate gate, Func<string, byte[]?> extractIcon, Func<string, bool> gameBusy, Func<string, bool> updateActive, Action<string> updatesOpen,
        Func<string, GameEntry?> gameById, Func<Task> reloadNow, Func<GameEntry, Task<bool>> play, Action<LocText?, bool> setStatus, Action leave, Action invalidate, Func<int, Task> delay)
    {
        _writer = writer;
        _modals = modals;
        _gate = gate;
        _extractIcon = extractIcon;
        _gameBusy = gameBusy;
        _updateActive = updateActive;
        _updatesOpen = updatesOpen;
        _gameById = gameById;
        _reloadNow = reloadNow;
        _play = play;
        _setStatus = setStatus;
        _leave = leave;
        _invalidate = invalidate;
        _delay = delay;
    }

    public bool IsOpen => _open;
    public string Id { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Exe { get; private set; } = "";
    public string AppIdText { get; private set; } = "";
    public string Args { get; private set; } = "";
    public string Url { get; private set; } = "";
    public string Lang { get; private set; } = "";
    public bool Active { get; private set; }
    public bool Diag { get; private set; }
    public bool Dump { get; private set; }

    /// <summary>A write or a launch is running: SAVE and LAUNCH NOW are dimmed.</summary>
    public bool Working => _saving || _launching;
    public bool PickerBusy => _gate.Busy;

    /// <summary>The AppId as typed, or null when it is not a number.</summary>
    public uint? TypedAppId => TryParseAppId(AppIdText, out var v) ? v : null;

    /// <summary>What CHECK and UPDATE use: the typed AppId, else the one the form opened with.</summary>
    public uint EffectiveAppId => TypedAppId ?? _base.AppId;

    /// <summary>The settings screen opened for this game as the library last read it. UI thread.</summary>
    public void Open(GameEntry g)
    {
        _gen++;
        _open = true;
        _base = GameValues.From(g);
        Id = g.Id;
        Name = _base.Name;
        Exe = _base.Exe;
        AppIdText = g.AppId.ToString(CultureInfo.InvariantCulture);
        Args = _base.Args;
        Url = _base.Url;
        Lang = _base.Lang;
        Active = _base.Active;
        Diag = _base.Diag;
        Dump = _base.Dump;
        _iconJob = null;
        _saving = false;
        _launching = false;
        Say(null, false);
    }

    /// <summary>The screen was left, by any way: continuations of this screen end unseen, its dialogs are answered "cancel". An open OS file dialog stays (the gate's flag is the dialog's). UI thread.</summary>
    public void Closed()
    {
        if (!_open) return;
        _open = false;
        _gen++;
        _iconJob = null;
        _saving = false;
        _launching = false;
        _modals.CancelOwner(Owner);
        Say(null, false);
    }

    // ---- fields (the inputs write them; no re-render per keystroke)
    public void SetName(string? v) => Name = v ?? "";
    public void SetAppId(string? v) => AppIdText = v ?? "";
    public void SetArgs(string? v) => Args = v ?? "";
    public void SetUrl(string? v) => Url = v ?? "";
    public void SetLang(string? v) => Lang = v ?? "";
    public void ToggleActive() { Active = !Active; _invalidate(); }
    public void ToggleDiag() { Diag = !Diag; _invalidate(); }
    /// <summary>Dump can be changed only while Diagnose is on; it keeps its value while Diagnose is off.</summary>
    public void ToggleDump() { if (!Diag) return; Dump = !Dump; _invalidate(); }

    /// <summary>The window's AppId rule: invariant culture, <see cref="NumberStyles.Integer"/>, trimmed.</summary>
    internal static bool TryParseAppId(string? text, out uint value) => uint.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    /// <summary>The window's Apply: the values the form means, or null when the AppId is not a number (the dialog is asked, nothing is saved).</summary>
    internal GameValues? Validate()
    {
        uint appId;
        if (TryParseAppId(AppIdText, out var typed)) appId = typed;
        else if (string.IsNullOrWhiteSpace(AppIdText)) appId = _base.AppId;
        else
        {
            _ = _modals.AskAsync(Owner, Modals.Info("Settings.InvalidAppId.Title", () => Loc.T("Settings.InvalidAppId.Text")));
            return null;
        }
        var bt = _base.Trimmed();
        return new GameValues(string.IsNullOrWhiteSpace(Name) ? bt.Name : Name.Trim(), Exe.Trim(), Args.Trim(), appId,
            string.IsNullOrWhiteSpace(Url) ? bt.Url : Url.Trim(), string.IsNullOrWhiteSpace(Lang) ? bt.Lang : Lang.Trim(), Active, Diag, Dump);
    }

    /// <summary>The write: absolute values, only the fields that differ from the form's baseline, on whatever game the fresh file holds under this id (a missing game changes nothing).</summary>
    internal static Action<AppConfig> Mutation(string id, GameValues b, GameValues v, bool setIcon, byte[]? icon) => c =>
    {
        var g = c.Games.FirstOrDefault(x => x.Id == id);
        if (g is null) return;
        if (v.Name != b.Name) g.Name = v.Name;
        if (v.Exe != b.Exe) g.ExecutablePath = v.Exe;
        if (v.Args != b.Args) g.LaunchArguments = v.Args;
        if (v.AppId != b.AppId) g.AppId = v.AppId;
        g.Ini ??= new GameIniSettings();
        if (v.Url != b.Url) g.Ini.ServerUrl = v.Url;
        if (v.Lang != b.Lang) g.Ini.Language = v.Lang;
        if (v.Active != b.Active) g.Ini.UseActiveWebUser = v.Active;
        if (v.Diag != b.Diag) g.Ini.DiagnoseProblems = v.Diag;
        if (v.Dump != b.Dump) g.Ini.DiagnoseDump = v.Dump;
        if (setIcon) g.IconPng = icon;
    };

    /// <summary>True when the file's version of the game (as the library last read it) differs from what the form opened with, in a field the form edits (the icon, the last-played time and a URL that differs only by its normalisation do not count).</summary>
    public bool ChangedOnDisk(GameEntry? library) => _open && library is not null && !GameValues.From(library).SameAs(_base);

    private void Say(LocText? text, bool error)
    {
        if (text is null && !_said) return;
        _said = text is not null;
        _setStatus(text, error);
    }

    // ---- CHANGE
    /// <summary>CHANGE: the OS dialog (one at a time, shared with ADD GAME); the path goes into the field, the updates block goes back to "not checked" and the icon is extracted off the UI thread (the newest pick wins, a failure is "no icon").</summary>
    public async Task ChangeExeAsync()
    {
        if (!_open || Working || _gate.Busy) return;
        if (_gameBusy(Id)) { Say(new LocText("Client.Settings.GameBusy"), true); _invalidate(); return; }
        var gen = _gen;
        var pick = await _gate.PickAsync("File.SelectExe", "File.ExeFilter");
        if (!pick.Started || gen != _gen) return;   // the screen was left while the dialog was open: the answer is dropped
        if (pick.Error is not null) { Say(new LocText("Client.File.PickerFailed", pick.Error), true); _invalidate(); return; }
        if (string.IsNullOrEmpty(pick.Path)) return;
        Exe = pick.Path;
        _updatesOpen(Id);
        _iconJob = IconJobs.Start(_extractIcon, pick.Path);
        _invalidate();
    }

    // ---- SAVE and LAUNCH NOW
    private enum Commit { Invalid, Refused, Abandoned, Failed, Nothing, Written }

    /// <summary>
    /// Validates and writes what changed. The icon of a CHANGE is waited for a few seconds at most (a dead share must not hang SAVE): after that the save goes on without it and says so. Leaving
    /// the screen during the wait or the write ends it unseen (the write already queued still happens).
    /// </summary>
    private async Task<(Commit Result, bool IconSkipped)> CommitAsync()
    {
        var gen = _gen;
        var v = Validate();
        if (v is null) return (Commit.Invalid, false);
        var b = _base.Trimmed();   // a stored value with edge spaces equals its trimmed form: an untouched form writes nothing
        var job = _iconJob;
        var differs = v != b;
        if (!differs && job is null) return (Commit.Nothing, false);
        if ((v.Exe != b.Exe || v.AppId != b.AppId) && _gameBusy(Id))
        {
            Say(new LocText("Client.Settings.GameBusy"), true);
            _invalidate();
            return (Commit.Refused, false);
        }
        _saving = true;
        _invalidate();
        try
        {
            byte[]? png = null;
            var setIcon = false;
            var skipped = false;
            if (job is not null)
            {
                var (done, p) = await IconJobs.WaitAsync(job, IconJobs.WaitMs, _delay);
                if (done) { setIcon = true; png = p; } else skipped = true;
            }
            if (gen != _gen) return (Commit.Abandoned, skipped);
            if (!differs && !setIcon) return (Commit.Nothing, skipped);
            var id = Id;
            var found = false;
            var inner = Mutation(id, b, v, setIcon, png);
            var outcome = await _writer.WriteAsync(c => { found = c.Games.Any(x => x.Id == id); inner(c); });
            if (!outcome.Ok) return (Commit.Failed, skipped);
            if (!found)
            {
                // The game left config.json meanwhile (removed in the launcher or by hand): nothing was saved, and it is said.
                if (gen == _gen) { Say(new LocText("Client.Settings.GameGone"), true); _invalidate(); }
                return (Commit.Failed, skipped);
            }
            if (gen == _gen)
            {
                _base = v;
                if (setIcon) _iconJob = null;
            }
            return (Commit.Written, skipped);
        }
        finally
        {
            if (gen == _gen) { _saving = false; _invalidate(); }
        }
    }

    /// <summary>SAVE: back to the library when the write worked (or nothing differed); a refused or failed write keeps the form (the shell's notice says why).</summary>
    public async Task SaveAsync()
    {
        if (!_open || Working) return;
        var gen = _gen;
        var (result, skipped) = await CommitAsync();
        if (gen != _gen) return;
        if (result is Commit.Written or Commit.Nothing)
        {
            Say(null, false);
            _leave();   // leaving ends this screen (Closed); the note is set AFTER it, on the library's own status line, so it survives the exit
            if (skipped) _setStatus(new LocText("Client.Settings.IconSkipped"), false);
        }
        else _invalidate();
    }

    /// <summary>
    /// LAUNCH NOW: refused with a dialog while this game's update runs; then Apply and save (only what differs; a pristine form writes nothing and still launches), the library re-reads the
    /// file, and the PLAY flow starts the saved game (the launcher reads the saved config.json). Started = back to the library; a failure shows on the shared status line and the form stays.
    /// </summary>
    public async Task LaunchNowAsync()
    {
        if (!_open || Working) return;
        if (_updateActive(Id)) { _ = _modals.AskAsync(Owner, Modals.UpdateBusy); return; }
        var gen = _gen;
        var id = Id;
        _launching = true;
        _invalidate();
        try
        {
            var (result, _) = await CommitAsync();
            if (result is not (Commit.Written or Commit.Nothing) || gen != _gen) return;
            if (result == Commit.Written) await _reloadNow();
            if (gen != _gen) return;
            var game = _gameById(id);
            if (game is null) return;
            var started = await _play(game);
            if (gen != _gen) return;
            if (started) { Say(null, false); _leave(); }
        }
        finally
        {
            if (gen == _gen) { _launching = false; _invalidate(); }
        }
    }
}
