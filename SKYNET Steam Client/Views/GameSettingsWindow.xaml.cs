using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Client.Views;

public partial class GameSettingsWindow : Window
{
    private readonly GameEntry _game;

    public GameSettingsWindow(GameEntry game)
    {
        InitializeComponent();
        _game = game;

        Load();
        Loaded += async (_, _) => await ShowBackendSettingAsync();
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
    }

    /// <summary>
    /// Shows the Backend emulation setting only when the server reports an enabled backend module for the game; the query runs off the UI thread and gives up after one second,
    /// and the control stays hidden when the server is unreachable or has no module.
    /// </summary>
    private async Task ShowBackendSettingAsync()
    {
        var appId = GameLauncher.ResolveAppId(_game);
        if (appId == 0 && !uint.TryParse(TAppId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out appId)) return;
        var url = IniWriter.ResolveServerUrl(_game.Ini, App.Store.Config);
        BackendsForApp? modules;
        try { modules = await Task.Run(() => App.Server.GetBackendsForAppAsync(url, appId)); }
        catch { return; }
        if (modules == null || modules.Modules.Count == 0) return;
        CBackend.IsChecked = _game.BackendEmulation;
        CBackend.Visibility = Visibility.Visible;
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
        if (CBackend.Visibility == Visibility.Visible) _game.BackendEmulation = CBackend.IsChecked == true;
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

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Bar_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
