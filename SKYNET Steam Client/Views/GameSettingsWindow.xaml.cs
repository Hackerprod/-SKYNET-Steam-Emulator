using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SKYNET.Client.Models;
using SKYNET.Client.Services;
using SKYNET.Client.Services.Updates;

namespace SKYNET.Client.Views;

public partial class GameSettingsWindow : Window
{
    private readonly GameEntry _game;

    public GameSettingsWindow(GameEntry game)
    {
        InitializeComponent();
        _game = game;
        Closed += (_, _) => { _closed = true; Loc.LanguageChanged -= OnLanguageChanged; try { _checkCts?.Cancel(); } catch { } try { _updateCts?.Cancel(); } catch { } };
        Loc.LanguageChanged += OnLanguageChanged;

        Load();
    }

    private void Load()
    {
        TName.Text = _game.Name;
        TExe.Text = _game.ExecutablePath;
        TAppId.Text = _game.AppId.ToString();
        TArgs.Text = _game.LaunchArguments;

        var s = _game.Ini;
        TServerUrl.Text = s.ServerUrl;
        TLanguage.Text = s.Language;
        CActiveWeb.IsChecked = s.UseActiveWebUser;
        CDiagnose.IsChecked = s.DiagnoseProblems;
        CDiagDump.IsChecked = s.DiagnoseDump;
        ShowUpdatesSection();
        TAppId.TextChanged += (_, _) => ShowUpdatesSection();
        // One directory listing when the window opens: shown whenever a report folder exists for the game, also while the setting is off.
        if (Diag.DiagBundles.NewestFor(_game.Id) != null) BOpenDiag.Visibility = Visibility.Visible;
    }

    private bool Apply()
    {
        _game.Name = string.IsNullOrWhiteSpace(TName.Text) ? _game.Name : TName.Text.Trim();
        _game.ExecutablePath = TExe.Text.Trim();
        _game.LaunchArguments = TArgs.Text.Trim();

        if (uint.TryParse(TAppId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var appId))
            _game.AppId = appId;
        else if (!string.IsNullOrWhiteSpace(TAppId.Text))
        {
            Dialog.Info(this, Loc.T("Settings.InvalidAppId.Title"), Loc.T("Settings.InvalidAppId.Text"));
            return false;
        }

        var s = _game.Ini;
        s.ServerUrl = string.IsNullOrWhiteSpace(TServerUrl.Text) ? s.ServerUrl : TServerUrl.Text.Trim();
        s.Language = string.IsNullOrWhiteSpace(TLanguage.Text) ? s.Language : TLanguage.Text.Trim();
        s.UseActiveWebUser = CActiveWeb.IsChecked == true;
        s.DiagnoseProblems = CDiagnose.IsChecked == true;
        s.DiagnoseDump = CDiagDump.IsChecked == true;
        return true;
    }

    private void ChangeExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("File.SelectExe"),
            Filter = Loc.T("File.ExeFilter"),
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;
        TExe.Text = dlg.FileName;
        _lastStatus = null;
        RefreshUpdateButton();
        _game.IconPng = IconExtractor.ExtractPng(dlg.FileName);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!Apply()) return;
        DialogResult = true;
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCts != null)
        {
            Dialog.Info(this, Loc.T("Settings.UpdateBusy.Title"), Loc.T("Settings.UpdateBusy.Text"));
            return;
        }
        if (!Apply()) return;
        App.Store.Save();

        WebUser? user = null;
        try { user = (await App.Server.ResolveSessionAsync(App.Store.Config, presence: false)).User; }
        catch { }

        var result = await PlayFlow.PlayAsync(this, _game, user);
        if (result == null) return;
        if (!result.Success)
        {
            Dialog.Info(this, Loc.T("Dlg.LaunchFailed"), result.ErrorDisplay ?? Loc.T("Dlg.UnknownError"));
            return;
        }
        DialogResult = true;
    }

    private void OpenDiag_Click(object sender, RoutedEventArgs e)
    {
        var dir = Diag.DiagBundles.NewestFor(_game.Id);
        if (dir != null) try { System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
    }


    // ---- Updates: read-only check against the server's content index ----
    private System.Threading.CancellationTokenSource? _checkCts;

    /// <summary>Game updates from the SKYNET server exist only for these games; every other game's settings have no UPDATES section at all.</summary>
    public static readonly uint[] UpdatableAppIds = { 570 };

    public static bool IsUpdatable(uint appId) => Array.IndexOf(UpdatableAppIds, appId) >= 0;

    // The XAML texts follow the language by themselves ({loc:T}); the status and detail lines are set from code, so each is kept as a renderer
    // that runs again when the language changes (and the UPDATE tooltip is recomputed). Raised under Loc's lock on any thread: only queue.
    private Func<string>? _statusText, _detailText;

    private void OnLanguageChanged()
    {
        var d = Dispatcher;
        if (d == null || d.HasShutdownStarted) return;
        try { d.BeginInvoke(new Action(RelabelUpdates)); } catch (Exception) { /* shutting down */ }
    }

    private void RelabelUpdates()
    {
        if (_closed) return;
        if (_statusText != null) TUpdateStatus.Text = _statusText();
        if (_detailText != null) TUpdateDetail.Text = _detailText();
        RefreshUpdateButton();
    }

    private void SetStatus(Func<string> text) { _statusText = text; TUpdateStatus.Text = text(); }

    private void SetStatus(string key, params object[] args) => SetStatus(() => Loc.T(key, args));

    private void SetDetail(Func<string>? text) { _detailText = text; TUpdateDetail.Text = text == null ? "" : text(); }

    private void ShowUpdatesSection()
    {
        var ok = uint.TryParse(TAppId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && IsUpdatable(id);
        PUpdates.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Check_Click(object sender, RoutedEventArgs e) => _ = RunCheckAsync(false);

    private void CheckFull_Click(object sender, RoutedEventArgs e) => _ = RunCheckAsync(true);

    private void CheckCancel_Click(object sender, RoutedEventArgs e)
    {
        try { _checkCts?.Cancel(); } catch { }
    }

    private async Task RunCheckAsync(bool full)
    {
        if (_checkCts != null || PUpdates.Visibility != Visibility.Visible) return;
        var cts = _checkCts = new System.Threading.CancellationTokenSource();
        BCheck.IsEnabled = false;
        BCheckFull.IsEnabled = false;
        BCheckCancel.Visibility = Visibility.Visible;
        PUpdate.Value = 0;
        PUpdate.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
        SetStatus(full ? "Upd.ReadingFiles" : "Upd.Checking");
        try
        {
            var req = new UpdateCheckRequest { ExePath = TExe.Text.Trim(), BaseUrl = App.Server.BaseUrl, FullCheck = full };
            if (!uint.TryParse(TAppId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var appId)) appId = _game.AppId;
            req.AppId = appId;
            Action<long, long> progress = (done, total) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (total > 0) PUpdate.Value = Math.Min(1.0, (double)done / total);
            }));
            var status = await UpdateChecker.CheckAsync(req, SessionTokenAsync, progress, cts.Token);
            _lastStatus = status;
            SetStatus(() => status.Headline);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Upd.CheckCancelled");
        }
        catch (Exception ex)
        {
            SetStatus("Upd.CheckFailed", ex.Message);
        }
        finally
        {
            _checkCts = null;
            cts.Dispose();
            BCheck.IsEnabled = true;
            BCheckFull.IsEnabled = true;
            BCheckCancel.Visibility = Visibility.Collapsed;
            PUpdate.Visibility = Visibility.Collapsed;
            RefreshUpdateButton();
        }
    }

    // ---- Updates: apply the server's version (a Steam install only where its state file can be recorded, never to an older version) ----
    private System.Threading.CancellationTokenSource? _updateCts;
    private UpdateStatus? _lastStatus;

    private void RefreshUpdateButton()
    {
        var can = UpdateGate.CanUpdate(_lastStatus, out var reason);
        BUpdate.IsEnabled = can && _updateCts == null && _checkCts == null;
        BUpdate.ToolTip = can ? Loc.T("Upd.Update.Tip") : reason;
    }

    private void UpdateCancel_Click(object sender, RoutedEventArgs e)
    {
        BUpdateCancel.IsEnabled = false;
        SetStatus("Upd.Stopping");
        try { _updateCts?.Cancel(); } catch { }
    }

    private bool _preparingUpdate;
    private bool _closed;

    internal static string CloseSteamText => Loc.T("Upd.CloseSteam.Text");

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCts != null || _checkCts != null || _preparingUpdate || PUpdates.Visibility != Visibility.Visible) return;
        // an async void must never throw (closing the window while the pre-checks run, a dialog that cannot open)
        try { await UpdateFlowAsync(); }
        catch (Exception ex)
        {
            try { _preparingUpdate = false; if (!_closed) { SetStatus("Upd.UpdateFailed", ex.Message); } } catch { }
        }
    }

    private async Task UpdateFlowAsync()
    {
        // A Steam install with Steam running: ask first (modal, nothing changes on Cancel), and never when the game itself is running or the layout is unsupported.
        var closeSteam = false;
        if (_lastStatus?.ManagedBySteam == true)
        {
            _preparingUpdate = true;
            BUpdate.IsEnabled = false;
            BCheck.IsEnabled = false;
            BCheckFull.IsEnabled = false;
            var proceed = false;
            try
            {
                var exe = TExe.Text.Trim();
                (bool running, string? busy) = await Task.Run(() =>
                {
                    var r = SteamCloser.NeedsClose(true, SteamProbe.IsRunning());
                    var root = r ? SKYNET.Client.Services.Updates.UpdateLayout.FindRoot(exe) : null;
                    return (r && root != null, root == null ? null : GameBusyGuard.FindBusy(root, GameBusyGuard.Real()));
                });
                if (_closed || _updateCts != null || _checkCts != null) return;
                if (running && busy != null)
                {
                    SetStatus("Upd.GameRunning", busy);
                    return;
                }
                if (running)
                {
                    bool ok;
                    try { ok = Dialog.Confirm(this, Loc.T("Upd.CloseSteam.Title"), CloseSteamText, Loc.T("Upd.CloseSteam.Button"), cancelIsDefault: true); }
                    catch (InvalidOperationException) { return; }
                    if (!ok || _closed || _updateCts != null || _checkCts != null) return;
                    closeSteam = true;
                }
                proceed = true;
            }
            finally
            {
                _preparingUpdate = false;
                if (!proceed && !_closed) { BCheck.IsEnabled = true; BCheckFull.IsEnabled = true; RefreshUpdateButton(); }
            }
        }
        var cts = _updateCts = new System.Threading.CancellationTokenSource();
        BUpdate.IsEnabled = false;
        BCheck.IsEnabled = false;
        BCheckFull.IsEnabled = false;
        BUpdateCancel.IsEnabled = true;
        BUpdateCancel.Visibility = Visibility.Visible;
        PUpdate.Value = 0;
        PUpdate.Visibility = Visibility.Visible;
        SetDetail(null);
        TUpdateDetail.Visibility = Visibility.Collapsed;
        SetStatus("Upd.Starting");
        try
        {
            if (!uint.TryParse(TAppId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var appId)) appId = _game.AppId;
            // the last check found differing files: compare even when the version says "already current"; after a full check do not let the record vouch for any file
            var last = _lastStatus;
            var foundDiffs = last != null && last.State == UpdateState.UpdateAvailable && last.ChangedFiles > 0;
            var req = new ApplyRequest
            {
                ForceCompare = foundDiffs && (last!.Verified || last.ExactByRecord), TrustRecord = !(foundDiffs && last!.Verified),
                ExePath = TExe.Text.Trim(), AppId = appId, BaseUrl = App.Server.BaseUrl, Token = SessionTokenAsync,
                EnsureSteamClosed = closeSteam ? (ct => SteamCloser.CloseAsync(new SteamCloseDeps(), ct, sec => Dispatcher.BeginInvoke(new Action(() => ShowClosingSteam(sec))))) : null,
                Progress = p => Dispatcher.BeginInvoke(new Action(() => ShowApplyProgress(p))),
                Log = App.LogToFile
            };
            var result = await Task.Run(() => UpdateApplier.ApplyAsync(req, cts.Token));
            SetStatus(() => result.Display);
            TUpdateDetail.Visibility = Visibility.Collapsed;
            if (result.Ok) { UpdateChecker.ForgetCache(); _lastStatus = null; }
        }
        catch (Exception ex)
        {
            SetStatus("Upd.UpdateFailed", ex.Message);
        }
        finally
        {
            _updateCts = null;
            cts.Dispose();
            BCheck.IsEnabled = true;
            BCheckFull.IsEnabled = true;
            BUpdateCancel.Visibility = Visibility.Collapsed;
            PUpdate.Visibility = Visibility.Collapsed;
            RefreshUpdateButton();
        }
    }

    private void ShowClosingSteam(int seconds)
    {
        if (_updateCts == null || !BUpdateCancel.IsEnabled) return;
        SetStatus("Upd.Closing", seconds, SteamCloser.TimeoutSeconds);
        TUpdateDetail.Visibility = Visibility.Collapsed;
    }

    private void ShowApplyProgress(ApplyProgress p)
    {
        if (_updateCts == null || !BUpdateCancel.IsEnabled) return;
        if (p.BytesTotal > 0) PUpdate.Value = Math.Min(1.0, (double)p.BytesDone / p.BytesTotal);
        if (p.Phase == ApplyPhase.Comparing)
        {
            SetStatus("Upd.Comparing");
            var notice = p;
            SetDetail(() => notice.NoticeDisplay);
            TUpdateDetail.Visibility = p.Notice.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        SetStatus("Upd.FileOf", p.FileIndex, p.FileCount);
        long done = p.BytesDone, total = p.BytesTotal, perSecond = (long)p.BytesPerSecond;
        var showSpeed = p.BytesPerSecond > 1024;
        var file = ShortName(p.CurrentFile);
        SetDetail(() => Loc.T("Upd.Bytes", UpdateStatus.Size(done), UpdateStatus.Size(total), showSpeed ? Loc.T("Upd.Speed", UpdateStatus.Size(perSecond)) : "") + "\n" + file);
        TUpdateDetail.Visibility = Visibility.Visible;
    }

    /// <summary>Self-check and renders only: puts the UPDATES block in a state without a server (the last check, the two lines through the same renderers the real flows use, a running update's bar and buttons).</summary>
    internal void ShowDesignState(UpdateStatus? last, Func<string>? status, Func<string>? detail, bool busy)
    {
        _lastStatus = last;
        if (status != null) SetStatus(status);
        SetDetail(detail);
        TUpdateDetail.Visibility = detail == null ? Visibility.Collapsed : Visibility.Visible;
        PUpdate.Value = 0.42;
        PUpdate.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BCheck.IsEnabled = BCheckFull.IsEnabled = !busy;
        BUpdateCancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RefreshUpdateButton();
    }

    private static string ShortName(string rel) => rel.Length <= 60 ? rel : "..." + rel.Substring(rel.Length - 57);

    // The launcher's own session token; without one, a probe session (identity only, no presence) is opened.
    private static async Task<string?> SessionTokenAsync(System.Threading.CancellationToken ct)
    {
        var token = App.Server.CurrentToken;
        if (!string.IsNullOrEmpty(token)) return token;
        var result = await App.Server.ResolveSessionAsync(App.Store.Config, presence: false);
        return result.Status == SessionStatus.Authenticated ? result.AccessToken : null;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Bar_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
