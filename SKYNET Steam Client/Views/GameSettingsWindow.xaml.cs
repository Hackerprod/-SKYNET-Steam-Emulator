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
        Closed += (_, _) => { _closed = true; try { _checkCts?.Cancel(); } catch { } try { _updateCts?.Cancel(); } catch { } };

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
            Dialog.Info(this, "Invalid App ID", "App ID must be a number.");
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
            Title = "Select the game executable",
            Filter = "Game executable (*.exe)|*.exe|All files (*.*)|*.*",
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
            Dialog.Info(this, "Update in progress", "Wait for the update to finish, or cancel it, before starting the game.");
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
            Dialog.Info(this, "Launch failed", result.Error ?? "Unknown error");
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
        TUpdateStatus.Text = full ? "Reading files..." : "Checking...";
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
            TUpdateStatus.Text = status.Headline;
        }
        catch (OperationCanceledException)
        {
            TUpdateStatus.Text = "Check cancelled.";
        }
        catch (Exception ex)
        {
            TUpdateStatus.Text = "The check failed: " + ex.Message;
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
        BUpdate.ToolTip = can ? "Downloads only the files that differ from the server, checks every piece and replaces files one by one." : reason;
    }

    private void UpdateCancel_Click(object sender, RoutedEventArgs e)
    {
        BUpdateCancel.IsEnabled = false;
        TUpdateStatus.Text = "Stopping...";
        try { _updateCts?.Cancel(); } catch { }
    }

    private bool _preparingUpdate;
    private bool _closed;

    internal const string CloseSteamText = "Steam is running. To update this game SKYNET asks Steam to close, once the update is ready to change files; if the update stops before that, Steam stays open. "
        + "Downloads in progress in Steam are paused and resume when you open it again; a game started from Steam must be closed first. Save anything open in Steam. "
        + "SKYNET waits up to 60 seconds, never forces Steam to close and does not open it again.";

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCts != null || _checkCts != null || _preparingUpdate || PUpdates.Visibility != Visibility.Visible) return;
        // an async void must never throw (closing the window while the pre-checks run, a dialog that cannot open)
        try { await UpdateFlowAsync(); }
        catch (Exception ex)
        {
            try { _preparingUpdate = false; if (!_closed) { TUpdateStatus.Text = "The update failed: " + ex.Message; } } catch { }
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
                    TUpdateStatus.Text = "Close the game or the dedicated server first (" + busy + " is running). Steam was not closed.";
                    return;
                }
                if (running)
                {
                    bool ok;
                    try { ok = Dialog.Confirm(this, "Close Steam", CloseSteamText, "CLOSE STEAM", cancelIsDefault: true); }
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
        TUpdateDetail.Text = "";
        TUpdateDetail.Visibility = Visibility.Collapsed;
        TUpdateStatus.Text = "Starting the update...";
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
            TUpdateStatus.Text = result.Message;
            TUpdateDetail.Visibility = Visibility.Collapsed;
            if (result.Ok) { UpdateChecker.ForgetCache(); _lastStatus = null; }
        }
        catch (Exception ex)
        {
            TUpdateStatus.Text = "The update failed: " + ex.Message;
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
        TUpdateStatus.Text = "Closing Steam... " + seconds + " s of up to " + SteamCloser.TimeoutSeconds + " s.";
        TUpdateDetail.Visibility = Visibility.Collapsed;
    }

    private void ShowApplyProgress(ApplyProgress p)
    {
        if (_updateCts == null || !BUpdateCancel.IsEnabled) return;
        if (p.BytesTotal > 0) PUpdate.Value = Math.Min(1.0, (double)p.BytesDone / p.BytesTotal);
        if (p.Phase == ApplyPhase.Comparing)
        {
            TUpdateStatus.Text = "Comparing your files with the server's...";
            TUpdateDetail.Text = p.Notice;
            TUpdateDetail.Visibility = p.Notice.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        TUpdateStatus.Text = "Updating: file " + p.FileIndex + " of " + p.FileCount + ".";
        var speed = p.BytesPerSecond > 1024 ? "  -  " + UpdateStatus.Size((long)p.BytesPerSecond) + "/s" : "";
        TUpdateDetail.Text = UpdateStatus.Size(p.BytesDone) + " of " + UpdateStatus.Size(p.BytesTotal) + speed + "\n" + ShortName(p.CurrentFile);
        TUpdateDetail.Visibility = Visibility.Visible;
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
