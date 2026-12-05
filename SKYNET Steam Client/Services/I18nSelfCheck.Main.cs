using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SKYNET.Client.Models;
using SKYNET.Client.Views;
using SKYNET.Client.ViewModels;

namespace SKYNET.Client.Services;

/// <summary>`--verify-i18n`: the main window and the game settings window, created for real with design data (no server, no config file): texts follow the language live, nothing English is left on screen in Spanish, and the windows are rendered in both languages at their minimum sizes.</summary>
internal static partial class I18nSelfCheck
{
    private static IEnumerable<DependencyObject> VisualTree(DependencyObject root)
    {
        yield return root;
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
            foreach (var d in VisualTree(VisualTreeHelper.GetChild(root, i))) yield return d;
    }

    /// <summary>Every user-visible text of a window: text blocks, button/check/combo contents, tooltips (only what is on screen right now).</summary>
    private static List<string> ScreenTexts(Window w)
    {
        var list = new List<string>();
        void Add(object? o) { if (o is string s && s.Trim().Length > 0) list.Add(s.Trim()); }
        list.Add(w.Title);
        foreach (var d in VisualTree(w))
        {
            if (d is UIElement { IsVisible: false }) continue;
            if (d is TextBlock tb) Add(tb.Text);
            if (d is ContentControl cc) Add(cc.Content);
            if (d is FrameworkElement fe) Add(fe.ToolTip);
        }
        return list;
    }

    private static string[] StaleEnglish(Window w)
    {
        // English texts (no placeholders) that Spanish writes differently must not be on screen once Spanish is selected
        var en = Loc.EnglishTable; var es = Loc.SpanishTable;
        var english = new HashSet<string>(en.Where(kv => es.TryGetValue(kv.Key, out var v) && v != kv.Value && !kv.Value.Contains("{")).Select(kv => kv.Value.Trim()));
        return ScreenTexts(w).Where(english.Contains).Distinct().ToArray();
    }

    private static (SessionResult ok, List<WebUser> users, AdminOverview overview) DesignData()
    {
        var me = new WebUser { SteamId = 76561198000000001, DisplayName = "Hackerprod", Online = true, Level = PresenceLevel.Online, IsAdmin = true };
        var users = new List<WebUser>
        {
            new() { SteamId = 76561198000000002, DisplayName = "Alice", Online = true, Level = PresenceLevel.Online },
            new() { SteamId = 76561198000000003, DisplayName = "Bob", Online = true, Level = PresenceLevel.InGame, AppId = 570, PresenceDetail = "In lobby" },
            new() { SteamId = 76561198000000004, DisplayName = "", Level = PresenceLevel.Offline },
            new() { SteamId = 76561198000000005, DisplayName = "Carol", Online = true, Level = PresenceLevel.InGame, AppId = 730 },
        };
        var ov = new AdminOverview
        {
            ServerStartTime = DateTime.UtcNow - TimeSpan.FromHours(30.5),
            HostAddresses = new List<string> { "10.0.0.5", "192.168.1.20" },
            GameServerSettings = new AdminGameServerSettings { AdvertisedServerIp = "", DedicatedEnabled = true, DedicatedBindIp = "0.0.0.0", DedicatedPortStart = 27015 },
            Users = new List<AdminUser> { new() { SteamId = 76561198000000002, PersonaName = "Alice", GameState = "offline" }, new() { SteamId = 76561198000000009, PersonaName = "", GameState = "Dota 2" } },
            Lobbies = new List<AdminLobby> { new() { SteamId = 109775240000000001, AppId = 570, OwnerSteamId = 76561198000000002, Members = new List<AdminLobbyMember> { new() { SteamId = 1 } } }, new() { SteamId = 109775240000000002, AppId = 570, OwnerSteamId = 76561198000000003, Members = new List<AdminLobbyMember> { new() { SteamId = 1 }, new() { SteamId = 2 } } } },
            GameServers = new List<AdminGameServer> { new() { SteamId = 90000000001, AppId = 570, ServerName = "", MapName = "", Dedicated = true, Port = 27015 } },
        };
        return (SessionResult.Ok(me, "token"), users, ov);
    }

    private static List<GameEntry> DesignGames() => new()
    {
        new GameEntry { Name = "Dota 2", AppId = 570, ExecutablePath = @"D:\Games\Dota 2 beta\game\bin\win64\dota2.exe" },
        new GameEntry { Name = "A game with a rather long display name that needs trimming", AppId = 440, ExecutablePath = @"D:\Games\long\game.exe" },
        new GameEntry { Name = "", AppId = 0, ExecutablePath = @"D:\Games\none\game.exe" },
    };

    private static MainWindow NewMain(bool wide = false)
    {
        var w = new MainWindow(true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 20, Top = 20 };
        if (!wide) { w.Width = 880; w.Height = 560; }   // the window's own minimum size
        return w;
    }

    private static void SetView(MainWindow w, string view)
    {
        foreach (var n in new[] { "Dashboard", "Users", "Stats", "Admin" }) ((UIElement)w.FindName(n + "View")).Visibility = n == view ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- live switch on the real window
    private static void MainWindowChecks()
    {
        Loc.SetLanguage("en");
        var games = App.Store.Config.Games;
        var saved = games.ToList();
        games.Clear(); games.AddRange(DesignGames());
        var cfg = App.Store.Config;
        var oldTray = cfg.CloseMinimizesToTray; var oldNet = cfg.NetworkCapture;
        cfg.CloseMinimizesToTray = false;   // Close() really closes (no hide to tray), so the window's own clean-up can be checked
        var subscribers = Loc.SubscriberCount;
        MainWindow? w = null;
        try
        {
            var (ok, users, ov) = DesignData();
            w = NewMain(); w.Show(); Flush();
            w.ShowDesignData(ok, users, ov); Flush();
            var tb = (string n) => ((TextBlock)w.FindName(n)).Text;
            Check(tb("NavDashboard") == "DASHBOARD" && tb("LibraryCount") == "3 games" && tb("UsersCount") == "4 users", "main window (English): navigation and counts come from the English table");
            var cards = new[] { games[0], games[1], games[2] }.Select(g => w.Cards.First(c => c.Game == g)).ToList();   // the dashboard sorts them; the checks follow the design order
            Check(cards[0].Subtitle == "AppID 570" && cards[2].Subtitle == "No AppID" && cards[2].Name == "Unnamed game" && cards[0].PlayLabel.EndsWith("PLAY"), "main window (English): card texts");
            cards[0].IsRunning = true;
            w.OnDiagStatus(games[0], new Diag.VerdictResult { State = "hung", Confidence = "likely", Summary = "no window answers" }); Flush();
            Check(cards[0].DiagStatus == "no window answers (likely, a hypothesis)", "main window (English): the diagnostics line keeps the verdict wording");

            SetView(w, "Users"); Flush();
            var userTexts = ScreenTexts(w);
            Check(userTexts.Contains("ONLINE") && userTexts.Contains("OFFLINE") && userTexts.Contains("PLAYING Dota 2 - In lobby") && userTexts.Contains("PLAYING App 730") && userTexts.Contains("Player"), "main window (English): user cards' status lines (" + string.Join(" | ", userTexts) + ")");
            SetView(w, "Admin"); Flush();
            var adminEn = ScreenTexts(w);
            Check(adminEn.Contains("Started: " + ov.ServerStartTime.ToLocalTime().ToString("g")) && adminEn.Contains("Uptime: 1d 6h 30m") && adminEn.Contains("Dedicated servers enabled: Yes") && adminEn.Contains("Advertised IP: (not set)") && adminEn.Contains("2 users") && adminEn.Contains("2 active lobbies") && adminEn.Contains("1 registered server") && adminEn.Contains("1 member - owner 76561198000000002 - AppID 570") && adminEn.Contains("2 members - owner 76561198000000003 - AppID 570") && adminEn.Contains("Dedicated - map ? - port 27015 - AppID 570") && adminEn.Contains("No capture running."), "main window (English): the admin overview, its plurals and the capture status");

            // text set in code by the capture lines (not bound in XAML): it must be produced again on the switch
            cfg.NetworkCapture = true; w.RefreshCaptureUi(); Flush();
            Check(tb("NetworkStatus").StartsWith("Network capture is on") && tb("CaptureStatus") == "No capture running.", "main window (English): the capture lines are set in code");

            // switch to Spanish while everything is open: no window is rebuilt, nothing English stays
            var same = w;
            Loc.SetLanguage("es"); Flush();
            Check(ReferenceEquals(same, w) && w.IsLoaded, "language switch: the main window is the same instance (no rebuild)");
            var adminEs = ScreenTexts(w);
            Check(adminEs.Contains("Iniciado: " + ov.ServerStartTime.ToLocalTime().ToString("g")) && adminEs.Contains("Tiempo activo: 1 d 6 h 30 min") && adminEs.Contains("Servidores dedicados habilitados: S\u00ed") && adminEs.Contains("IP anunciada: (sin definir)") && adminEs.Contains("2 usuarios") && adminEs.Contains("2 salas activas") && adminEs.Contains("1 servidor registrado") && adminEs.Contains("1 miembro - propietario 76561198000000002 - AppID 570") && adminEs.Contains("2 miembros - propietario 76561198000000003 - AppID 570") && adminEs.Contains("Dedicado - mapa ? - puerto 27015 - AppID 570") && adminEs.Contains("No hay ninguna captura en curso."), "language switch: the admin overview (StringFormat replacements, plurals, view-model texts) and the capture status relabel live");
            Check(tb("NetworkStatus").StartsWith("La captura de red est\u00e1 activada") && tb("CaptureStatus") == "No hay ninguna captura en curso.", "language switch: the capture lines set in code are produced again in Spanish");
            Check(StaleEnglish(w).Length == 0, "language switch: no English text of the table left on the Admin view in Spanish" + Stale(w));
            Check(MainWindow.ConfidenceWord("likely") == "probable" && MainWindow.ConfidenceWord("possible") == "posible" && MainWindow.ConfidenceWord("low") == "baja" && MainWindow.ConfidenceWord("odd") == "odd" && Loc.T("Problem.Head", "G", "S", MainWindow.ConfidenceWord("possible")) == "G: S (confianza: posible)", "language switch: the confidence words and an unknown code (shown as written)");
            Check(tb("NavDashboard") == "INICIO" && tb("NavAdmin") == "ADMINISTRACI\u00d3N" && tb("LibraryCount") == "3 juegos" && tb("UsersCount") == "4 usuarios", "language switch: navigation and the counts set in code");
            Check(cards[0].Subtitle == "AppID 570" && cards[2].Subtitle == "Sin AppID" && cards[2].Name == "Juego sin nombre" && cards[0].PlayLabel.EndsWith("DETENER") && cards[0].DiagStatus == "no window answers (probable, una hip\u00f3tesis)", "language switch: card view-model texts, the stop label and the diagnostics line");
            SetView(w, "Users"); Flush();
            userTexts = ScreenTexts(w);
            Check(userTexts.Contains("EN L\u00cdNEA") && userTexts.Contains("DESCONECTADO") && userTexts.Contains("JUGANDO A Dota 2 - In lobby") && userTexts.Contains("JUGANDO A App 730") && userTexts.Contains("Jugador") && StaleEnglish(w).Length == 0, "language switch: user cards relabel (status, fallback name)" + Stale(w));
            SetView(w, "Dashboard"); Flush();
            Check(StaleEnglish(w).Length == 0, "language switch: no English text of the table left on the Dashboard in Spanish" + Stale(w));
            Check(((Button)w.FindName("MaximizeRestoreButton")).ToolTip as string == "Maximizar", "language switch: the maximize tooltip set in code follows");
            SetView(w, "Stats"); Flush();
            Check(StaleEnglish(w).Length == 0 && ScreenTexts(w).Contains("Estad\u00edsticas"), "language switch: the Stats view" + Stale(w));

            // banner states, search with no match, empty library
            SetView(w, "Dashboard");
            w.ShowDesignData(SessionResult.Unavailable(), users, null); Flush();
            Check(ScreenTexts(w).Contains("Servidor no disponible") && ScreenTexts(w).Any(s => s.StartsWith("No se pudo conectar con el servidor SKYNET en ")) && ScreenTexts(w).Contains("OPCIONES DEL SERVIDOR"), "banner (Spanish): server unavailable");
            Loc.SetLanguage("en"); Flush();
            Check(ScreenTexts(w).Contains("Server unavailable") && ScreenTexts(w).Contains("SERVER OPTIONS"), "language switch back to English: the banner set in code follows");
            w.ShowDesignData(SessionResult.NotLoggedIn(), users, null); Flush();
            Loc.SetLanguage("es"); Flush();
            Check(ScreenTexts(w).Contains("Sin iniciar sesi\u00f3n") && ScreenTexts(w).Contains("ABRIR INICIO DE SESI\u00d3N WEB") && StaleEnglish(w).Length == 0, "banner (Spanish): not signed in" + Stale(w));
            ((TextBox)w.FindName("SearchBox")).Text = "zzz"; Flush();
            Check(ScreenTexts(w).Contains("Ning\u00fan juego coincide con tu b\u00fasqueda."), "search with no match (Spanish)");
            Loc.SetLanguage("en"); Flush();
            Check(ScreenTexts(w).Contains("No games match your search.") && tb("LibraryCount") == "3 games", "search with no match relabels on the switch back");
            ((TextBox)w.FindName("SearchBox")).Text = "";

            // many quick switches (the notifications are queued, the last language wins)
            for (var i = 0; i < 50; i++) Loc.SetLanguage((i & 1) == 0 ? "es" : "en");
            Loc.SetLanguage("es"); Flush();
            Check(tb("NavUsers") == "USUARIOS" && tb("LibraryCount") == "3 juegos", "language switch: 50 quick switches end on the last language");
        }
        finally
        {
            Loc.SetLanguage("en");
            try { w?.Close(); } catch { }
            cfg.CloseMinimizesToTray = oldTray; cfg.NetworkCapture = oldNet;
            games.Clear(); games.AddRange(saved);
            Flush();
        }
        Check(Loc.SubscriberCount == subscribers, "main window: closing it leaves no Loc.LanguageChanged subscriber behind (" + subscribers + " before, " + Loc.SubscriberCount + " after)");
        Check(App.Store.Config.Games.Count == saved.Count, "main window: the design data left the in-memory config as it was (nothing was saved)");
    }

    private static string Stale(Window w) { var s = StaleEnglish(w); return s.Length == 0 ? "" : " (English left: " + string.Join(" | ", s) + ")"; }

    private static void SettingsChecks()
    {
        Loc.SetLanguage("en");
        var normal = new GameEntry { Name = "Some game", AppId = 480, ExecutablePath = @"D:\Games\some\game.exe" };
        var w = new GameSettingsWindow(normal) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 20, Top = 20 };
        w.Show(); Flush();
        Check(w.Title == "Game settings" && ScreenTexts(w).Contains("GAME LANGUAGE") && ScreenTexts(w).Contains("DISPLAY NAME") && ScreenTexts(w).Contains("LAUNCH NOW") && ScreenTexts(w).Contains("SAVE"), "game settings (English): labels, and the steam_api.ini language is called GAME LANGUAGE");
        Loc.SetLanguage("es"); Flush();
        var texts = ScreenTexts(w);
        Check(w.Title == "Ajustes del juego" && texts.Contains("IDIOMA DEL JUEGO") && texts.Contains("NOMBRE A MOSTRAR") && texts.Contains("JUGAR AHORA") && texts.Contains("GUARDAR") && texts.Contains("CANCELAR") && texts.Contains("AJUSTES DEL JUEGO") && texts.Contains("Usar el usuario web activo"), "game settings: relabels live in Spanish");
        Check(StaleEnglish(w).Length == 0, "game settings: no English text of the table left in Spanish" + Stale(w));
        Check(Loc.T("Settings.GameLanguage") != Loc.T("Options.InterfaceLanguage") && Loc.T("Settings.GameLanguage").Contains("JUEGO") && Loc.T("Options.InterfaceLanguage").Contains("INTERFAZ"), "game settings: the game language label is clearly distinct from the interface language label (both languages)");
        w.Close();
        // a Dota install shows the UPDATES section: translated too (its own checks are in I18nSelfCheck.Updates.cs)
        var dota = new GameEntry { Name = "Dota 2", AppId = 570, ExecutablePath = @"D:\Games\Dota 2 beta\game\bin\win64\dota2.exe" };
        var wd = new GameSettingsWindow(dota) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 20, Top = 20 };
        wd.Show(); Flush();
        Check(((UIElement)wd.FindName("PUpdates")).IsVisible && ScreenTexts(wd).Contains("ACTUALIZACIONES") && ScreenTexts(wd).Contains("COMPROBAR") && StaleEnglish(wd).Length == 0, "game settings: the UPDATES section is on screen in Spanish with no English left" + Stale(wd));
        wd.Close();
        Loc.SetLanguage("en");
    }

    // ---- renders of the two windows in both languages, 100% and 150%
    private static void ShotsMain(string dir)
    {
        var games = App.Store.Config.Games;
        var saved = games.ToList();
        games.Clear(); games.AddRange(DesignGames());
        try
        {
            foreach (var lang in new[] { "es", "en" })
            {
                Loc.SetLanguage(lang);
                var (ok, users, ov) = DesignData();
                foreach (var scale in new[] { 1.0, 1.5 })
                {
                    var tag = lang + "-" + (int)(scale * 100);
                    foreach (var (name, view, session) in new[] { ("main-banner", "Dashboard", SessionResult.Unavailable()), ("main-dashboard", "Dashboard", ok), ("main-users", "Users", ok), ("main-admin", "Admin", ok) })
                    {
                        var w = NewMain(); w.Show(); Flush();
                        w.ShowDesignData(session, users, ov); SetView(w, view);
                        ((TextBlock)w.FindName("NavDashboard")).Foreground = (Brush)w.FindResource(view == "Dashboard" ? "SkynetAccent" : "SkynetMuted");
                        w.Cards.First().IsRunning = name == "main-dashboard";
                        if (name == "main-dashboard") w.OnDiagStatus(games[0], new Diag.VerdictResult { State = "hung", Confidence = "likely", Summary = "no window answers" });
                        Flush();
                        Snap(w, Path.Combine(dir, name + "-" + tag + ".png"), scale);
                        w.Close();
                    }
                    foreach (var (name, appId) in new[] { ("settings", 480u), ("settings-dota", 570u) })
                    {
                        var g = new GameEntry { Name = appId == 570 ? "Dota 2" : "A game with a rather long display name", AppId = appId, ExecutablePath = @"D:\Games\Dota 2 beta\game\bin\win64\dota2.exe" };
                        var w = new GameSettingsWindow(g) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 20, Top = 20 };
                        w.Show(); Flush();
                        Snap(w, Path.Combine(dir, name + "-" + tag + ".png"), scale);
                        w.Close();
                    }
                }
            }
        }
        finally { Loc.SetLanguage("en"); games.Clear(); games.AddRange(saved); Flush(); }
    }
}
