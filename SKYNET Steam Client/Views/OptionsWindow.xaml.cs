using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Client.Views;

public partial class OptionsWindow : Window
{
    private readonly AppConfig _config;
    private readonly string _originalLanguage = Loc.Language;
    private bool _saved;
    private string? _detectKey; private object? _detectArg;

    public OptionsWindow(AppConfig config)
    {
        InitializeComponent();
        _config = config;
        TServerUrl.Text = config.ServerUrl;
        TDiscoveryPort.Text = config.DiscoveryPort.ToString();
        CAutoDiscover.IsChecked = config.AutoDiscoverServer;
        CCloseToTray.IsChecked = config.CloseMinimizesToTray;

        // Interface language: each language under its own name (never translated). Choosing one previews it at once; SAVE keeps it, CANCEL restores the previous one.
        foreach (var code in Loc.Languages)
            CUiLanguage.Items.Add(new ComboBoxItem { Content = Loc.NativeName(code), Tag = code });
        CUiLanguage.SelectedIndex = Math.Max(0, Loc.Languages.ToList().IndexOf(Loc.Language));
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (!_saved) Loc.SetLanguage(_originalLanguage);
    }

    private void UiLanguage_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CUiLanguage.SelectedItem is ComboBoxItem { Tag: string code } && Loc.SetLanguage(code)) ShowDetectStatus(_detectKey, _detectArg);
    }

    // The status line is set from code, so it is re-rendered when the language changes under it.
    private void ShowDetectStatus(string? key, object? arg)
    {
        _detectKey = key; _detectArg = arg;
        DetectStatus.Text = key == null ? "" : arg == null ? Loc.T(key) : Loc.T(key, arg);
    }

    private async void Detect_Click(object sender, RoutedEventArgs e)
    {
        DetectBtn.IsEnabled = false;
        ShowDetectStatus("Options.Searching", null);

        int port = int.TryParse(TDiscoveryPort.Text.Trim(), out var p) ? p : 27081;
        var found = await Task.Run(() => ServerDiscovery.Discover(port));

        if (!string.IsNullOrWhiteSpace(found))
        {
            TServerUrl.Text = found;
            ShowDetectStatus("Options.Found", found);
        }
        else
        {
            ShowDetectStatus("Options.NoServer", null);
        }
        DetectBtn.IsEnabled = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var url = TServerUrl.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            Dialog.Info(this, Loc.T("Options.InvalidUrl.Title"), Loc.T("Options.InvalidUrl.Text"));
            return;
        }
        if (!url.StartsWith("http://", System.StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", System.StringComparison.OrdinalIgnoreCase))
            url = "http://" + url;
        if (!url.EndsWith("/")) url += "/";

        _config.ServerUrl = url;
        if (int.TryParse(TDiscoveryPort.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
            _config.DiscoveryPort = port;
        _config.AutoDiscoverServer = CAutoDiscover.IsChecked == true;
        _config.CloseMinimizesToTray = CCloseToTray.IsChecked == true;
        if (CUiLanguage.SelectedItem is ComboBoxItem { Tag: string code }) { _config.UiLanguage = code; Loc.SetLanguage(code); }
        _saved = true;

        App.Store.Save();
        App.Server.Configure(_config.ServerUrl);
        DialogResult = true;
    }

    private void ResetClient_Click(object sender, RoutedEventArgs e)
    {
        if (!Dialog.Confirm(this, Loc.T("Options.Reset.Title"), Loc.T("Options.Reset.Text"), Loc.T("Options.ResetClient")))
            return;

        var removeConfiguration = Dialog.Confirm(this, Loc.T("Options.RemoveSettings.Title"), Loc.T("Options.RemoveSettings.Text"), Loc.T("Options.RemoveSettings.Button"));
        var report = App.ResetClientData(removeConfiguration);
        Dialog.Info(this, Loc.T("Options.ResetDone.Title"), report);
        App.ShutdownClient();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Bar_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
