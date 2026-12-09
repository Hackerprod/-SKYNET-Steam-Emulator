using System.Windows;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Client;

public partial class App : Application
{
    public static ConfigStore Store { get; } = new();
    public static ServerClient Server { get; } = new();
    public static GameLauncher Launcher { get; } = new();

    /// <summary>Admin real-Steam launch with recorders; one instance so a running capture outlives view switches.</summary>
    public static RealSteamCapture RealCapture { get; } = new();

    /// <summary>Set right before a real shutdown, so MainWindow's Close button
    /// knows to let the window close instead of hiding it to the tray.</summary>
    public static bool IsExiting { get; private set; }

    public static string ResetClientData(bool removeConfiguration)
    {
        var report = new List<string>();

        TryDeleteDirectory(
            Path.Combine(Path.GetTempPath(), "SKYNETSteamClient"),
            "Reset.TempData",
            report);

        if (removeConfiguration)
        {
            TryDeleteDirectory(ConfigStore.RootDir, "Reset.ConfigLogs", report);
        }
        else
        {
            report.Add(Loc.T("Reset.Kept", Loc.T("Reset.ConfigLogs")));
        }

        return string.Join(Environment.NewLine, report);
    }

    public static void ShutdownClient()
    {
        IsExiting = true;
        Current.Shutdown();
    }

    private static void TryDeleteDirectory(string path, string descriptionKey, ICollection<string> report)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            report.Add(Loc.T("Reset.Removed", Loc.T(descriptionKey)));
        }
        catch (DirectoryNotFoundException)
        {
            report.Add(Loc.T("Reset.NotFound", Loc.T(descriptionKey)));
        }
        catch (Exception ex)
        {
            report.Add(Loc.T("Reset.Failed", Loc.T(descriptionKey), ex.Message));
        }
    }

    private SingleInstanceGuard? _singleInstance;
    private TrayIconService? _tray;
    private MainWindow? _mainWindow;

    public App()
    {
        // A run's relay CA file in Mono's store must not outlive the launcher: stale ones of a dead launcher go now, ours go on every way out.
        try { var n = Services.MonoRelayTrust.Sweep(); if (n > 0) LogToFile($"swept {n} relay CA file(s) of a launcher that no longer runs"); } catch { } // i18n-ignore: launcher.log line, English by design
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Services.MonoRelayTrust.ReleaseAll();
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            Services.MonoRelayTrust.ReleaseAll();
            Crash("AppDomain", ev.ExceptionObject as Exception);
        };
        DispatcherUnhandledException += (_, ev) =>
        {
            Services.MonoRelayTrust.ReleaseAll();
            Crash("Dispatcher", ev.Exception);
            ev.Handled = false;
        };
    }

    private static void Crash(string src, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.RootDir);
            File.AppendAllText(Path.Combine(ConfigStore.RootDir, "launcher.log"),
                $"{DateTimeOffset.Now:HH:mm:ss.fff}  CRASH[{src}]: {ex}{Environment.NewLine}");
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Self-check of the problem diagnosis (no window, no config load): SKYNET Steam Client.exe --verify-diag --fixture <SkynetDiagFixture.exe> [--out <file>]
        if (e.Args.Any(a => string.Equals(a, "--verify-diag", StringComparison.OrdinalIgnoreCase))) { Environment.Exit(Diag.DiagSelfCheck.Run(e.Args)); return; }

        // Self-check of the interface language infrastructure (no window, no config load): SKYNET Steam Client.exe --verify-i18n [--out <file>]
        if (e.Args.Any(a => string.Equals(a, "--verify-i18n", StringComparison.OrdinalIgnoreCase))) { Environment.Exit(Services.I18nSelfCheck.Run(e.Args)); return; }

        // Self-check of the read-only update check (no window, no config load): SKYNET Steam Client.exe --verify-launcher-updates [--out <file>]
        if (e.Args.Any(a => string.Equals(a, "--verify-launcher-updates", StringComparison.OrdinalIgnoreCase))) { Environment.Exit(Services.Updates.UpdateSelfCheck.Run(e.Args)); return; }

        // Template for a new interface language (no window, no config load): SKYNET Steam Client.exe --export-language-template <file.json>
        var exportAt = Array.FindIndex(e.Args, a => string.Equals(a, "--export-language-template", StringComparison.OrdinalIgnoreCase));
        if (exportAt >= 0)
        {
            var target = exportAt + 1 < e.Args.Length ? e.Args[exportAt + 1] : null;
            if (string.IsNullOrWhiteSpace(target)) { Console.Error.WriteLine("Usage: --export-language-template <file.json>"); Environment.Exit(2); return; }
            try { Loc.ExportTemplate(target); Environment.Exit(0); }
            catch (Exception ex) { Console.Error.WriteLine("Cannot write the template: " + ex.Message); Environment.Exit(1); }
            return;
        }

        if (ConfigStore.RootDirNote != null) LogToFile(ConfigStore.RootDirNote);
        Store.Load();
        Server.Configure(Store.Config.ServerUrl);

        // Headless launch (used by the server for dedicated servers and by the test tools):
        //   "SKYNET Steam Client.exe" --launch <gameId|exePath> [--role client|dedicated] [--log-suffix S] [--hidden] [--pid-file F] [--report-pid F] [-- game args]
        // Launches the game with the hook injected and waits for it to exit, or, with --pid-file, writes the game pid to F and exits at once.
        // --report-pid F writes the game pid to F (atomically, creating its folder) and keeps waiting: for a caller that watches the game while the launcher stays (the Aether client).
        var launchRequest = ParseLaunchArgs(e.Args);
        if (launchRequest != null)
        {
            RunHeadless(launchRequest);
            return;
        }

        _singleInstance = new SingleInstanceGuard();
        if (!_singleInstance.IsFirstInstance)
        {
            _singleInstance.SignalExistingInstance();
            _singleInstance.Dispose();
            Shutdown();
            return;
        }
        // Drop-in language packs (languages\<code>.json next to the exe) are registered before the language is chosen.
        Loc.LoadDropIns(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "languages"), LogToFile);
        // Interface language: detected once when never chosen, before any window or tray exists (not in the headless launch, not in the self-checks).
        Loc.ApplyStartup(Store.Config, System.Globalization.CultureInfo.CurrentUICulture, () => { if (!Store.LoadFailed) Store.Save(); });

        _singleInstance.StartListening(() => Dispatcher.Invoke(RestoreMainWindow));

        _mainWindow = new MainWindow();
        _mainWindow.Show();

        _tray = new TrayIconService();
        _tray.OpenRequested += () => Dispatcher.Invoke(RestoreMainWindow);
        _tray.ExitRequested += () => Dispatcher.Invoke(() =>
        {
            IsExiting = true;
            Shutdown();
        });

        Exit += (_, _) =>
        {
            Services.MonoRelayTrust.ReleaseAll();
            Server.GoOffline();
            _tray?.Dispose();
            _singleInstance?.Dispose();
        };
    }

    private void RestoreMainWindow()
    {
        if (_mainWindow == null) return;

        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Activate();
    }

    private sealed class LaunchRequest
    {
        public string Target = "";
        public string? ExtraArguments;
        public string? PidFile;
        public string? ReportPidFile;
        public LaunchOptions Options = new();
    }

    private static LaunchRequest? ParseLaunchArgs(string[] args)
    {
        var launch = Array.FindIndex(args, a => string.Equals(a, "--launch", StringComparison.OrdinalIgnoreCase));
        if (launch < 0 || launch + 1 >= args.Length) return null;

        var request = new LaunchRequest { Target = args[launch + 1] };
        var separator = Array.FindIndex(args, launch + 2, a => string.Equals(a, "--", StringComparison.Ordinal));
        var optionEnd = separator >= 0 ? separator : args.Length;
        for (var i = launch + 2; i < optionEnd; i++)
        {
            var hasValue = i + 1 < optionEnd;
            switch (args[i].ToLowerInvariant())
            {
                case "--role" when hasValue: request.Options.Role = args[++i]; break;
                case "--log-suffix" when hasValue: request.Options.LogSuffix = args[++i]; break;
                case "--pid-file" when hasValue: request.PidFile = args[++i]; request.Options.NoObserve = true; break;   // the launcher exits at once: nobody left to observe
                case "--report-pid" when hasValue: request.ReportPidFile = args[++i]; break;   // unlike --pid-file the launcher stays and observes
                case "--hidden": request.Options.Hidden = true; break;
                case "--diagnose" when hasValue: request.Options.Diagnose = string.Equals(args[++i], "on", StringComparison.OrdinalIgnoreCase) ? true : string.Equals(args[i], "off", StringComparison.OrdinalIgnoreCase) ? false : (bool?)null; break;
            }
        }
        if (separator >= 0)
            request.ExtraArguments = string.Join(" ", args.Skip(separator + 1).Select(QuoteProcessArgument));
        return request;
    }

    private static string QuoteProcessArgument(string value)
    {
        value ??= string.Empty;
        if (value.Length > 0 && !value.Any(character => char.IsWhiteSpace(character) || character == '"'))
        {
            return value;
        }

        var result = new System.Text.StringBuilder(value.Length + 2);
        result.Append('"');
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                result.Append('\\', backslashes * 2 + 1);
                result.Append('"');
                backslashes = 0;
                continue;
            }

            result.Append('\\', backslashes);
            backslashes = 0;
            result.Append(character);
        }

        result.Append('\\', backslashes * 2);
        result.Append('"');
        return result.ToString();
    }

    internal static void LogToFile(string msg)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.RootDir);
            File.AppendAllText(Path.Combine(ConfigStore.RootDir, "launcher.log"),
                $"{DateTimeOffset.Now:HH:mm:ss.fff}  {msg}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>Writes the pid to <paramref name="file"/> so a reader of the exact name never sees a partial number: temp file, then move (net472 File.Move cannot overwrite, so the target goes first). A failure is logged and does not stop the launch.</summary>
    private static void WriteReportedPid(string file, int pid)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(file));
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            var temp = file + ".tmp";
            File.WriteAllText(temp, pid.ToString());
            if (File.Exists(file)) File.Delete(file);
            File.Move(temp, file);
            LogToFile($"reported pid={pid} to {file}");
        }
        catch (Exception ex) { LogToFile($"report-pid FAILED ({file}): {ex.Message}"); }
    }

    private async void RunHeadless(LaunchRequest request)
    {
        try
        {
            LogToFile($"--launch target: {request.Target}");
            var game = ResolveGame(request.Target);
            if (game == null)
            {
                LogToFile("game not found");
                Shutdown(2);
                return;
            }
            LogToFile($"resolved game: {game.Name} appId={game.AppId} role={request.Options.Role} exe={game.ExecutablePath}");

            var urlBeforeResolve = Store.Config.ServerUrl;
            var libraryGameId = Store.Config.Games.Any(g => g.Id == game.Id) ? game.Id : null;   // a raw exe outside the library writes nothing but the URL
            WebUser? user = null;
            try
            {
                var session = await Server.ResolveSessionAsync(Store.Config, presence: false);
                user = session.User;
                LogToFile($"session: {session.Status} user={user?.DisplayName ?? "(none)"}");
            }
            catch (Exception ex) { LogToFile($"session error: {ex.Message}"); }

            var result = Launcher.Launch(game, Store.Config, user, request.ExtraArguments, request.Options);
            // Nothing is saved with the whole-file Save here: PersistLaunchAsync writes only what this launch changed, under the config lock.
            var urlChanged = Store.Config.ServerUrl != urlBeforeResolve ? Store.Config.ServerUrl : null;
            if (!result.Success)
            {
                LogToFile($"launch FAILED: {result.Error}");
                await PersistLaunchAsync(urlChanged, null, default, 0);
                Shutdown(1);
                return;
            }

            LogToFile($"launched pid={result.Process!.Id}");

            // The pid is known: the supervisor contract (report-pid, pid-file) comes first, the config write after it.
            if (!string.IsNullOrWhiteSpace(request.ReportPidFile))
                WriteReportedPid(request.ReportPidFile!, result.Process.Id);

            // A caller that supervises the game itself (the server's dedicated launcher) passes --pid-file: the pid is
            // written there and the launcher exits at once; the game keeps running.
            if (!string.IsNullOrWhiteSpace(request.PidFile))
            {
                File.WriteAllText(request.PidFile, result.Process.Id.ToString());
                await PersistLaunchAsync(urlChanged, libraryGameId, game.LastPlayedUtc ?? DateTimeOffset.UtcNow, game.AppId);
                Shutdown(0);
                return;
            }

            await PersistLaunchAsync(urlChanged, libraryGameId, game.LastPlayedUtc ?? DateTimeOffset.UtcNow, game.AppId);
            LogToFile("waiting for exit...");
            await Task.Run(() => result.Process.WaitForExit());
            LogToFile("game exited.");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            LogToFile($"UNHANDLED: {ex}");
            Shutdown(3);
        }
    }

    /// <summary>
    /// Persists what a headless launch changed through <see cref="ConfigStore.Mutate"/> (read fresh, modify, write, under the config lock): the discovered
    /// server URL, and for a library game its last-played time and resolved AppId. A failure is only logged; it never fails the launch or changes an exit code.
    /// </summary>
    private static async Task PersistLaunchAsync(string? url, string? gameId, DateTimeOffset at, uint appId)
    {
        if (url == null && gameId == null) return;
        try
        {
            var r = await Task.Run(() => ConfigStore.Mutate(c =>
            {
                if (url != null) c.ServerUrl = url;
                var g = gameId == null ? null : c.Games.FirstOrDefault(x => x.Id == gameId);   // a game the client removed meanwhile is not found
                if (g != null) { g.LastPlayedUtc = at; if (appId != 0 && g.AppId != appId) g.AppId = appId; }   // the resolved AppId (steam_appid.txt wins), as the old whole-file Save stored it
            }));
            if (!r.Ok) LogToFile($"config not saved: {r.Status} {r.Message}");
        }
        catch (Exception ex) { LogToFile($"config not saved: {ex.Message}"); }
    }

    private static GameEntry? ResolveGame(string target)
    {
        var games = Store.Config.Games;
        var byId = games.FirstOrDefault(g => string.Equals(g.Id, target, StringComparison.OrdinalIgnoreCase));
        if (byId != null) return byId;

        var byPath = games.FirstOrDefault(g =>
            string.Equals(g.ExecutablePath, target, StringComparison.OrdinalIgnoreCase));
        if (byPath != null) return byPath;

        // Allow launching an arbitrary exe path not yet in the library.
        if (File.Exists(target))
            return new GameEntry
            {
                Name = Path.GetFileNameWithoutExtension(target),
                ExecutablePath = target,
                AppId = GameLauncher.ReadSteamAppId(Path.GetDirectoryName(target))
            };

        return null;
    }
}
