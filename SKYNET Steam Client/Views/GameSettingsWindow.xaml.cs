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
        Closed += (_, _) => { try { _checkCts?.Cancel(); } catch { } };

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
        _game.IconPng = IconExtractor.ExtractPng(dlg.FileName);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!Apply()) return;
        DialogResult = true;
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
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

    private void Check_Click(object sender, RoutedEventArgs e) => _ = RunCheckAsync(false);

    private void CheckFull_Click(object sender, RoutedEventArgs e) => _ = RunCheckAsync(true);

    private void CheckCancel_Click(object sender, RoutedEventArgs e)
    {
        try { _checkCts?.Cancel(); } catch { }
    }

    private async Task RunCheckAsync(bool full)
    {
        if (_checkCts != null) return;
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
        }
    }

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
