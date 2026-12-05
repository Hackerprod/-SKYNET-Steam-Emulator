using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SKYNET.Client.Models;
using SKYNET.Client.Services;
using SKYNET.Client.ViewModels;

namespace SKYNET.Client;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<GameCardVm> _cards = new();
    private readonly ICollectionView _cardsView;
    private string _search = "";
    private SessionResult? _session;
    private bool _loadingSortUi;
    private readonly System.Threading.CancellationTokenSource _presenceCts = new();
    private readonly bool _offline;
    private AdminOverview? _adminOverview;
    private List<UserItemVm> _userCards = new();
    private int? _usersCount;

    /// <summary>Self-check only: the game cards as the dashboard shows them.</summary>
    internal IEnumerable<GameCardVm> Cards => _cards;

    // How long the server may hold one event poll. Must stay well under the server's
    // presence timeout (90s by default): every poll refreshes the launcher session.
    private const int PresencePollWaitMs = 20000;
    private static readonly TimeSpan UsersRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UsersRefreshMinGap = TimeSpan.FromSeconds(2);

    public MainWindow() : this(false) { }

    /// <summary>
    /// <paramref name="offline"/>: no capture timer, no session and presence loop, nothing sent to the server or written to the config; the window shows only what the caller
    /// feeds it (<see cref="ShowDesignData"/>). Used by the self-check, which renders and switches the language of the real window without a server.
    /// </summary>
    internal MainWindow(bool offline)
    {
        InitializeComponent();
        _offline = offline;
        _cardsView = CollectionViewSource.GetDefaultView(_cards);
        _cardsView.Filter = FilterCard;
        GamesItems.ItemsSource = _cardsView;
        App.Launcher.GameExited += OnGameExited;
        App.Launcher.DiagStatusChanged += OnDiagStatus;
        App.Launcher.DiagFinished += OnDiagFinished;
        StateChanged += (_, _) => UpdateMaximizeGlyph();
        UpdateMaximizeGlyph();
        // Texts set in code (counts, banner, status lines, card labels) are produced again when the language changes; XAML texts follow by binding. The window is never rebuilt.
        Loc.LanguageChanged += OnLanguageChanged;

        // The capture service outlives view switches; its status is refreshed while the admin view is open or a capture is running.
        App.RealCapture.Exited += () => Dispatcher.BeginInvoke(new Action(RefreshCaptureUi));
        if (!offline)
        {
            var captureTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            captureTimer.Tick += (_, _) => { if (AdminView.Visibility == Visibility.Visible || App.RealCapture.IsBusy) RefreshCaptureUi(); };
            captureTimer.Start();
        }

        InitSortUi();
        LoadGames();
        if (!offline) Loaded += async (_, _) =>
        {
            await RefreshSessionAsync();
            // Keeps running while hidden to tray, like the Steam client.
            _ = PresenceLoopAsync(_presenceCts.Token);
        };
    }

    /// <summary>
    /// Presence channel: a continuous long-poll on the server's event stream. A pending poll
    /// keeps the launcher session alive (so we keep showing ONLINE) and delivers friend /
    /// presence changes as they happen, instead of waiting for a timer. When the token is
    /// gone (server restart, expiry, not logged in) the session is re-resolved and the
    /// stream restarts from the server's current cursor.
    /// </summary>
    private async Task PresenceLoopAsync(System.Threading.CancellationToken ct)
    {
        string? cursor = null;
        var lastUsersRefresh = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var token = App.Server.CurrentToken;
                if (string.IsNullOrEmpty(token) || _session?.Status != SessionStatus.Authenticated)
                {
                    // No server discovery on background refreshes: it blocks while the server is down.
                    await RefreshSessionAsync(discover: false);
                    cursor = null;
                    token = App.Server.CurrentToken;
                    if (string.IsNullOrEmpty(token) || _session?.Status != SessionStatus.Authenticated)
                    {
                        await Task.Delay(5000, ct);
                        continue;
                    }
                }

                var first = cursor == null;
                var poll = await App.Server.PollEventsAsync(token, cursor, first ? 0 : PresencePollWaitMs, ct);

                if (poll.Status == HeartbeatResult.Unauthorized)
                {
                    // A refresh started elsewhere may already have replaced the token.
                    if (token == App.Server.CurrentToken)
                        await RefreshSessionAsync(discover: false);
                    cursor = null;
                    await Task.Delay(1000, ct);
                    continue;
                }

                if (poll.Status == HeartbeatResult.Unavailable)
                {
                    await Task.Delay(5000, ct);
                    continue;
                }

                cursor = poll.Cursor;

                // Friend / presence events refresh the list right away. Non-friend users
                // produce no events, so an open Users view also refreshes on a slow timer.
                if (UsersView.Visibility == Visibility.Visible && _session?.Status == SessionStatus.Authenticated)
                {
                    var sinceRefresh = DateTime.UtcNow - lastUsersRefresh;
                    var due = !first && poll.PresenceChanged && sinceRefresh >= UsersRefreshMinGap;
                    if (due || sinceRefresh >= UsersRefreshInterval)
                    {
                        lastUsersRefresh = DateTime.UtcNow;
                        await LoadUsersAsync();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Retry shortly; the loop never dies while the launcher is open.
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private string? ResolveGameName(uint appId) =>
        App.Store.Config.Games.FirstOrDefault(g => g.AppId == appId)?.Name;

    // ================= views =================

    private void Nav_Click(object sender, MouseButtonEventArgs e)
    {
        // Handle here so the click does not bubble to the header's DragMove, which
        // would otherwise swallow the interaction and block navigation.
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is string view) SwitchView(view);
    }

    private void SwitchView(string view)
    {
        DashboardView.Visibility = view == "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
        UsersView.Visibility = view == "Users" ? Visibility.Visible : Visibility.Collapsed;
        StatsView.Visibility = view == "Stats" ? Visibility.Visible : Visibility.Collapsed;
        AdminView.Visibility = view == "Admin" ? Visibility.Visible : Visibility.Collapsed;

        var accent = (Brush)FindResource("SkynetAccent");
        var muted = (Brush)FindResource("SkynetMuted");
        NavDashboard.Foreground = view == "Dashboard" ? accent : muted;
        NavUsers.Foreground = view == "Users" ? accent : muted;
        NavStats.Foreground = view == "Stats" ? accent : muted;
        NavAdmin.Foreground = view == "Admin" ? accent : muted;

        if (view == "Users") _ = LoadUsersAsync();
        if (view == "Admin") { _ = LoadAdminAsync(); RefreshCaptureUi(); }
    }

    private async Task LoadUsersAsync()
    {
        // The session token (resolved at startup) can go stale by the time the user
        // opens this view, which made the list intermittently come back empty. Make
        // sure we hold a fresh session, and retry once with a refreshed token if the
        // first fetch returns nothing.
        if (_session?.Status != SessionStatus.Authenticated || string.IsNullOrEmpty(_session?.AccessToken))
            await RefreshSessionAsync();

        var users = await App.Server.GetUsersAsync(_session?.AccessToken);
        if (users.Count == 0 && _session?.Status == SessionStatus.Authenticated)
        {
            await RefreshSessionAsync();
            users = await App.Server.GetUsersAsync(_session?.AccessToken);
        }

        // Like the web Users page, list everyone except the signed-in user.
        var selfSteamId = _session?.User?.SteamId ?? 0;
        if (selfSteamId != 0)
            users = users.Where(u => u.SteamId != selfSteamId).ToList();

        ShowUsers(users);
    }

    private void ShowUsers(IReadOnlyList<WebUser> users)
    {
        _userCards = users.Select(u => new UserItemVm(u, ResolveGameName)).ToList();
        UsersItems.ItemsSource = _userCards;
        _usersCount = users.Count;
        ShowUsersCount();
        UsersEmpty.Visibility = users.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowUsersCount()
    {
        if (_usersCount is int n) UsersCount.Text = Loc.N("Users.Count.one", "Users.Count.other", n);
    }

    private async Task LoadAdminAsync()
    {
        if (_session?.Status != SessionStatus.Authenticated || string.IsNullOrEmpty(_session?.AccessToken))
            await RefreshSessionAsync();

        var overview = await App.Server.GetAdminOverviewAsync(_session?.AccessToken);
        if (overview == null)
        {
            AdminDataPanel.Visibility = Visibility.Collapsed;
            AdminEmpty.Visibility = Visibility.Visible;
            return;
        }

        ShowAdmin(overview);
    }

    private void ShowAdmin(AdminOverview overview)
    {
        _adminOverview = overview;
        AdminDataPanel.DataContext = new AdminOverviewVm(overview);
        AdminDataPanel.Visibility = Visibility.Visible;
        AdminEmpty.Visibility = Visibility.Collapsed;
    }

    /// <summary>The language changed: every text this window sets in code is produced again (XAML texts follow by binding). Queued to the UI thread; never blocks the switch.</summary>
    private void OnLanguageChanged()
    {
        var d = Dispatcher;
        if (d.HasShutdownStarted) return;
        try { d.BeginInvoke(new Action(RelabelAll)); } catch (Exception) { /* shutting down */ }
    }

    private void RelabelAll()
    {
        UpdateMaximizeGlyph();
        SaveAndRefreshCounts();
        foreach (var c in _cards) c.RefreshLanguage();
        ShowUsersCount();
        foreach (var u in _userCards) u.RefreshLanguage();
        if (_session != null) BuildUserPanel(_session);
        if (_adminOverview != null) AdminDataPanel.DataContext = new AdminOverviewVm(_adminOverview);
        RefreshCaptureUi();
    }

    /// <summary>Self-check only: puts the given session, users and admin overview on screen as if the server had answered.</summary>
    internal void ShowDesignData(SessionResult session, IReadOnlyList<WebUser> users, AdminOverview? overview)
    {
        _session = session;
        BuildUserPanel(session);
        NavAdmin.Visibility = session.User?.IsAdmin == true ? Visibility.Visible : Visibility.Collapsed;
        ShowUsers(users);
        if (overview != null) ShowAdmin(overview);
    }

    private void AdminRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadAdminAsync();

    private void AdminOpenPanel_Click(object sender, RoutedEventArgs e) => OpenWeb("admin");

    // ---- capture toggles (admin card). The check below is client side only: it hides a developer tool from other accounts, it is not a security boundary. ----

    private bool CaptureAllowed => _session?.User?.IsAdmin == true;

    // State of the server's net relay as last asked (refreshed in the background every 10 s while the network capture is on).
    private NetRelayInfo? _relayInfo;
    private bool _relayAsked;
    private DateTime _relayAskedUtc = DateTime.MinValue;
    private int _relayBusy;
    private bool _syncingToggles;

    internal void RefreshCaptureUi()
    {
        var cfg = App.Store.Config;
        _syncingToggles = true;
        ToggleEmulation.IsChecked = cfg.Emulation;
        ToggleGc.IsChecked = cfg.GcCapture;
        ToggleNet.IsChecked = cfg.NetworkCapture;
        _syncingToggles = false;

        var svc = App.RealCapture;
        CaptureStatus.Text = svc.Status();
        CaptureFolderText.Text = svc.Session is { } session ? Loc.T("Capture.SavedOnServer", session) : "";
        RefreshNetworkUi();
    }

    private void Emulation_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingToggles) return;
        if (CaptureAllowed)
        {
            App.Store.Config.Emulation = ToggleEmulation.IsChecked == true;
            App.Store.Save();
        }
        RefreshCaptureUi();
    }

    private void Gc_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingToggles) return;
        if (CaptureAllowed)
        {
            App.Store.Config.GcCapture = ToggleGc.IsChecked == true;
            App.Store.Save();
        }
        RefreshCaptureUi();
    }

    private void RefreshNetworkUi()
    {
        if (!App.Store.Config.NetworkCapture) { NetworkStatus.Text = Loc.T("Capture.Net.Off"); return; }

        if (!_offline && DateTime.UtcNow - _relayAskedUtc > TimeSpan.FromSeconds(10) && System.Threading.Interlocked.CompareExchange(ref _relayBusy, 1, 0) == 0)
        {
            _relayAskedUtc = DateTime.UtcNow;
            var url = App.Server.BaseUrl;
            _ = Task.Run(async () =>
            {
                try
                {
                    var info = await App.Server.GetNetRelayInfoAsync(url).ConfigureAwait(false);
                    _ = Dispatcher.BeginInvoke(new Action(() => { _relayInfo = info; _relayAsked = true; RefreshNetworkUi(); }));
                }
                finally { System.Threading.Volatile.Write(ref _relayBusy, 0); }
            });
        }

        var text = Loc.T("Capture.Net.On");
        if (_relayAsked && _relayInfo == null) text = Loc.T("Capture.Net.NoAnswer");
        else if (_relayInfo is { Listening: true })
            text += " " + Loc.T(NetRelayCa.IsInstalled(_relayInfo.CaThumbprint) ? "Capture.Net.ListeningTrusted" : "Capture.Net.ListeningUntrusted", _relayInfo.Port);
        else if (_relayAsked) text += " " + Loc.T("Capture.Net.NotListening");
        NetworkStatus.Text = text;
    }

    private async void Net_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingToggles || !ToggleNet.IsEnabled) return;
        ToggleNet.IsEnabled = false; // no second click while the dialogs and the certificate download of this one are open
        try { await NetToggleAsync(); }
        finally { ToggleNet.IsEnabled = true; }
    }

    private async Task NetToggleAsync()
    {
        if (!CaptureAllowed) { RefreshCaptureUi(); return; }
        var turnOn = ToggleNet.IsChecked == true;
        var url = App.Server.BaseUrl;
        if (turnOn)
        {
            if (!Views.Dialog.Confirm(this, Loc.T("CaptureDlg.Title"), Loc.T("CaptureDlg.Confirm"), Loc.T("CaptureDlg.Enable"), cancelIsDefault: true)) { RefreshCaptureUi(); return; }

            var problem = "";
            var info = await App.Server.GetNetRelayInfoAsync(url);
            if (info == null) problem = Loc.T("CaptureDlg.NoAnswer");
            else if (info.CaThumbprint.Length > 0 && !NetRelayCa.IsInstalled(info.CaThumbprint))
            {
                var der = await App.Server.GetNetRelayCaAsync(url);
                if (der == null) problem = Loc.T("CaptureDlg.NoDownload");
                else if (!string.Equals(NetRelayCa.Thumbprint(der), info.CaThumbprint, StringComparison.OrdinalIgnoreCase)) problem = Loc.T("CaptureDlg.Mismatch");
                else
                {
                    try { NetRelayCa.Install(der); }
                    catch (Exception ex) { problem = Loc.T("CaptureDlg.NotInstalled", ex.Message); }
                }
            }
            if (problem.Length > 0) Views.Dialog.Info(this, Loc.T("CaptureDlg.Title"), problem + "\n\n" + Loc.T("CaptureDlg.ProblemTail"));
        }
        else if (NetRelayCa.AnyInstalled() &&
                 Views.Dialog.Confirm(this, Loc.T("CaptureDlg.Title"), Loc.T("CaptureDlg.RemoveText"), Loc.T("Common.Remove"), cancelIsDefault: true))
        {
            try { NetRelayCa.RemoveAll(); }
            catch (Exception ex) { Views.Dialog.Info(this, Loc.T("CaptureDlg.Title"), Loc.T("CaptureDlg.NotRemoved", ex.Message)); }
        }
        App.Store.Config.NetworkCapture = turnOn;
        App.Store.Save();
        _relayAskedUtc = DateTime.MinValue;
        RefreshCaptureUi();
    }

    // ================= data =================

    private void LoadGames()
    {
        _cards.Clear();
        foreach (var g in SortGames(App.Store.Config.Games))
            _cards.Add(new GameCardVm(g));
        SaveAndRefreshCounts();
    }

    private static IEnumerable<GameEntry> SortGames(IEnumerable<GameEntry> games)
    {
        var descending = App.Store.Config.LibrarySortDescending;
        return App.Store.Config.LibrarySortMode switch
        {
            "Name" => descending
                ? games.OrderByDescending(g => g.Name, StringComparer.OrdinalIgnoreCase)
                : games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase),
            "DateAdded" => descending
                ? games.OrderByDescending(g => g.AddedUtc)
                : games.OrderBy(g => g.AddedUtc),
            "AppId" => descending
                ? games.OrderByDescending(g => g.AppId)
                : games.OrderBy(g => g.AppId),
            _ => descending
                ? games.OrderByDescending(g => g.LastPlayedUtc ?? g.AddedUtc)
                : games.OrderBy(g => g.LastPlayedUtc ?? g.AddedUtc)
        };
    }

    private void InitSortUi()
    {
        _loadingSortUi = true;
        var mode = App.Store.Config.LibrarySortMode;
        foreach (ComboBoxItem item in SortModeCombo.Items)
        {
            if (Equals(item.Tag, mode))
            {
                SortModeCombo.SelectedItem = item;
                break;
            }
        }
        SortModeCombo.SelectedItem ??= SortModeCombo.Items[0];
        SortDirectionButton.Content = App.Store.Config.LibrarySortDescending ? "↓" : "↑";
        _loadingSortUi = false;
    }

    private void SortModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSortUi || SortModeCombo.SelectedItem is not ComboBoxItem item) return;
        App.Store.Config.LibrarySortMode = (string)item.Tag;
        App.Store.Save();
        ReorderCards();
    }

    private void SortDirection_Click(object sender, RoutedEventArgs e)
    {
        App.Store.Config.LibrarySortDescending = !App.Store.Config.LibrarySortDescending;
        SortDirectionButton.Content = App.Store.Config.LibrarySortDescending ? "↓" : "↑";
        App.Store.Save();
        ReorderCards();
    }

    /// <summary>Re-sorts the existing card view models in place instead of rebuilding
    /// them from config, so in-memory-only state (IsRunning/RunningProcess) survives
    /// a sort change instead of resetting every card to "not running".</summary>
    private void ReorderCards()
    {
        var byId = _cards.ToDictionary(c => c.Game.Id);
        var orderedIds = SortGames(_cards.Select(c => c.Game)).Select(g => g.Id).ToList();
        _cards.Clear();
        foreach (var id in orderedIds)
            _cards.Add(byId[id]);
    }

    private void SaveAndRefreshCounts()
    {
        LibraryCount.Text = Loc.N("Library.Count.one", "Library.Count.other", _cards.Count);
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (_cards.Count == 0)
        {
            EmptyState.Text = Loc.T("Library.Empty");
            EmptyState.Visibility = Visibility.Visible;
        }
        else if (_cardsView.IsEmpty)
        {
            EmptyState.Text = Loc.T("Library.NoMatch");
            EmptyState.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyState.Visibility = Visibility.Collapsed;
        }
    }

    private bool FilterCard(object o) =>
        string.IsNullOrEmpty(_search) || o is not GameCardVm vm ||
        vm.Name.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0 ||
        vm.Game.AppId.ToString().IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0;

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _search = SearchBox.Text.Trim();
        _cardsView.Refresh();
        UpdateEmptyState();
    }

    private void OnGameExited(GameEntry game)
    {
        Dispatcher.Invoke(() =>
        {
            var vm = _cards.FirstOrDefault(c => c.Game.Id == game.Id);
            if (vm != null) { vm.IsRunning = false; vm.RunningProcess = null; vm.DiagStatus = ""; }
        });
    }

    private async Task RefreshSessionAsync(bool discover = true)
    {
        _session = await App.Server.ResolveSessionAsync(App.Store.Config, presence: true, discover: discover);
        // Persist a server URL that discovery may have updated.
        App.Store.Save();
        BuildUserPanel(_session);
        var isAdmin = _session.User?.IsAdmin == true;
        NavAdmin.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        if (!isAdmin && AdminView.Visibility == Visibility.Visible) SwitchView("Dashboard");
    }

    private void Options_Click(object sender, RoutedEventArgs e)
    {
        var win = new Views.OptionsWindow(App.Store.Config) { Owner = this };
        if (win.ShowDialog() == true)
        {
            _ = RefreshSessionAsync();
        }
    }

    private void BuildUserPanel(SessionResult session)
    {
        if (session.Status == SessionStatus.Authenticated && session.User != null)
        {
            LoginBanner.Visibility = Visibility.Collapsed;
            PopulateProfileCard(session.User);
            return;
        }

        PlayerProfileCard.Visibility = Visibility.Collapsed;
        LoginBanner.Visibility = Visibility.Visible;
        if (session.Status == SessionStatus.ServerUnavailable)
        {
            BannerTitle.Text = Loc.T("Banner.Unavailable.Title");
            BannerText.Text = Loc.T("Banner.Unavailable.Text", App.Store.Config.ServerUrl);
            BannerButton.Content = Loc.T("Banner.ServerOptions");
        }
        else
        {
            BannerTitle.Text = Loc.T("Banner.NotSignedIn.Title");
            BannerText.Text = Loc.T("Banner.NotSignedIn.Text");
            BannerButton.Content = Loc.T("Banner.OpenLogin");
        }
    }

    private void PopulateProfileCard(WebUser user)
    {
        PlayerProfileCard.Visibility = Visibility.Visible;
        ProfileDisplayName.Text = user.DisplayName;

        var isOnline = user.Online;
        ProfileStatusText.Text = Loc.T(isOnline ? "Status.Online" : "Status.Offline");
        ProfileStatusText.Foreground = (Brush)FindResource(isOnline ? "SkynetAccent" : "SkynetMuted");
        ProfileStatusDot.Fill = (Brush)FindResource(isOnline ? "SkynetAccent" : "SkynetMuted");

        var avatarSrc = Images.FromBytes(user.AvatarPng);
        if (avatarSrc != null)
        {
            ProfileAvatarBorder.Background = new ImageBrush(avatarSrc)
            {
                Stretch = Stretch.UniformToFill
            };
            ProfileAvatarInitial.Visibility = Visibility.Collapsed;
        }
        else
        {
            ProfileAvatarBorder.Background = (Brush)FindResource("SkynetDark");
            ProfileAvatarInitial.Text = string.IsNullOrEmpty(user.DisplayName)
                ? "?"
                : user.DisplayName.Substring(0, 1).ToUpperInvariant();
            ProfileAvatarInitial.Visibility = Visibility.Visible;
        }
    }

    // ================= window chrome =================

    private void Header_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed) return;

        if (WindowState == WindowState.Maximized)
        {
            // DragMove() on a maximized borderless window doesn't drag it like native
            // chrome does -- it was left stuck maximized with no way to get it back.
            // Restore first, repositioned so the window stays under the cursor, then drag.
            var ratioX = e.GetPosition(this).X / ActualWidth;
            var screenPoint = PointToScreen(e.GetPosition(this));

            WindowState = WindowState.Normal;

            Left = screenPoint.X - (Width * ratioX);
            Top = screenPoint.Y - 10;
        }

        DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeRestore_Click(object sender, RoutedEventArgs e) => ToggleMaximizeRestore();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void UpdateMaximizeGlyph()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeRestoreButton.Content = maximized ? "❐" : "□";
        MaximizeRestoreButton.ToolTip = Loc.T(maximized ? "Main.Restore" : "Main.Maximize");
    }

    protected override void OnClosed(EventArgs e)
    {
        Loc.LanguageChanged -= OnLanguageChanged;
        _presenceCts.Cancel();
        base.OnClosed(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (App.Store.Config.CloseMinimizesToTray && !App.IsExiting)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void Login_Click(object sender, RoutedEventArgs e)
    {
        // Server unreachable -> open options so the user can set/detect the address.
        if (_session?.Status == SessionStatus.ServerUnavailable)
        {
            Options_Click(sender, e);
            return;
        }
        OpenWeb("login");
        _ = RecheckAfterDelay();
    }

    private async Task RecheckAfterDelay()
    {
        await Task.Delay(4000);
        await RefreshSessionAsync();
    }

    private void OpenWeb(string relative)
    {
        try
        {
            var baseUrl = App.Store.Config.ServerUrl.EndsWith("/") ? App.Store.Config.ServerUrl : App.Store.Config.ServerUrl + "/";
            Process.Start(new ProcessStartInfo(baseUrl + relative) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Views.Dialog.Info(this, Loc.T("Dlg.OpenWeb"), ex.Message);
        }
    }

    // ================= library actions =================

    private void AddGame_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("File.SelectExe"),
            Filter = Loc.T("File.ExeFilter"),
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;

        var path = dlg.FileName;
        var game = new GameEntry
        {
            Name = Path.GetFileNameWithoutExtension(path),
            ExecutablePath = path,
            AppId = GameLauncher.ReadSteamAppId(Path.GetDirectoryName(path)),
            IconPng = IconExtractor.ExtractPng(path)
        };

        App.Store.Config.Games.Add(game);
        App.Store.Save();
        LoadGames();
        OpenSettings(game);
    }

    private async void PlayStop_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GameCardVm vm) return;

        // Running -> STOP: terminate the process. Its Exited event restores the DLL
        // and flips the card back to PLAY (via OnGameExited).
        if (vm.IsRunning)
        {
            try
            {
                var p = vm.RunningProcess;
                if (p != null && !p.HasExited)
                {
                    p.CloseMainWindow();
                    if (!p.WaitForExit(1500)) p.Kill();
                }
            }
            catch { /* already gone */ }
            return;
        }

        await RefreshSessionAsync();
        var result = await Views.PlayFlow.PlayAsync(this, vm.Game, _session?.User);
        App.Store.Save();
        if (result == null) { RefreshCaptureUi(); return; }
        if (!result.Success)
        {
            Views.Dialog.Info(this, Loc.T("Dlg.LaunchFailed"), result.ErrorDisplay ?? Loc.T("Dlg.UnknownError"));
            return;
        }
        vm.RunningProcess = result.Process;
        vm.IsRunning = true;
        if (GameLauncher.DiagnosisEnabled(vm.Game, new LaunchOptions())) vm.SetDiagStatus(() => Loc.T("Card.Diagnosing"));
    }

    /// <summary>A diagnosed game changed state: the muted line under the running game (never a popup while the game has the focus).</summary>
    internal void OnDiagStatus(GameEntry game, Diag.VerdictResult v)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var vm = _cards.FirstOrDefault(c => c.Game.Id == game.Id);
            if (vm == null || !vm.IsRunning) return;
            // The verdict sentence renders from its code, so the line follows the language like the wrapper around it.
            vm.SetDiagStatus(() => v.State == Diag.VerdictState.Ok ? Loc.T("Card.DiagnosingOk") : v.Confidence.Length > 0 ? Loc.T("Card.DiagHypothesis", v.SummaryDisplay, ConfidenceWord(v.Confidence)) : v.SummaryDisplay);
        }));
    }

    /// <summary>After a diagnosed run that showed a problem: one dialog with the verdict and a button for the report folder.</summary>
    private void OnDiagFinished(Diag.RunReport report)
    {
        // The dialog only for a verdict of medium or high confidence: a "not-responding (may be loading)" or "stalled" of low confidence stays on the card line and in the report.
        if (report.Verdict.State == Diag.VerdictState.Ok || report.Verdict.Confidence == "low") return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsVisible) return;
            var text = ProblemText(report.Verdict, report.Game.Name, report.WorstWasEarlier);
            if (report.BundleDir == null) { Views.Dialog.Info(this, Loc.T("Problem.Title"), text); return; }
            if (Views.Dialog.Confirm(this, Loc.T("Problem.Title"), text + "\n" + Loc.T("Problem.Saved"), Loc.T("Problem.Open"), cancelText: Loc.T("Common.Close")))
            {
                try { System.Diagnostics.Process.Start("explorer.exe", "\"" + report.BundleDir + "\""); } catch { }
            }
        }));
    }

    /// <summary>
    /// The body of the "Problem detected" dialog. The verdict summary and its evidence lines render from their codes in the interface language (verdict.json keeps
    /// the English text); free text such as log lines stays as logged.
    /// </summary>
    internal static string ProblemText(Diag.VerdictResult v, string gameName, bool worstWasEarlier)
    {
        var head = v.Confidence.Length > 0 ? Loc.T("Problem.Head", gameName, v.SummaryDisplay, ConfidenceWord(v.Confidence)) : Loc.T("Problem.HeadNoConf", gameName, v.SummaryDisplay);
        return head + (worstWasEarlier ? "\n" + Loc.T("Problem.Earlier") : "") + "\n\n" +
               string.Join("\n", v.Evidence.Take(4).Select(v.EvidenceDisplay)) + "\n\n" + Loc.T("Problem.Hypothesis");
    }

    /// <summary>The report's confidence code ("low", "medium", "high") in the current language; an unknown code is shown as it is.</summary>
    internal static string ConfidenceWord(string confidence) => confidence switch
    {
        "likely" => Loc.T("Conf.likely"),
        "possible" => Loc.T("Conf.possible"),
        "low" => Loc.T("Conf.low"),
        _ => confidence   // a code this window does not know is shown as the report wrote it
    };

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GameCardVm vm) OpenSettings(vm.Game);
    }

    private void OpenSettings(GameEntry game)
    {
        var win = new Views.GameSettingsWindow(game) { Owner = this };
        if (win.ShowDialog() == true)
        {
            App.Store.Save();
            LoadGames();
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GameCardVm vm) return;
        if (!Views.Dialog.Confirm(this, Loc.T("Remove.Title"),
                Loc.T("Remove.Text", vm.Game.Name), Loc.T("Common.Remove"))) return;

        App.Store.Config.Games.RemoveAll(g => g.Id == vm.Game.Id);
        Diag.DiagBundles.DeleteFor(vm.Game.Id);
        App.Store.Save();
        LoadGames();
    }
}
