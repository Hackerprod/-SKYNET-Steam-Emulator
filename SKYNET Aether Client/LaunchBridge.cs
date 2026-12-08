using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

/// <summary>One game this client started: the launcher process (observer) and, when known, the game process.</summary>
internal sealed class GameRun
{
    public required string GameId { get; init; }
    public required string Name { get; init; }
    public required string ExePath { get; init; }
    public required Process Launcher { get; init; }
    /// <summary>File the launcher writes the game pid to (--report-pid); unique per run.</summary>
    public required string ReportFile { get; init; }
    // Written on a pool thread, read on the UI thread: GameStartTicks is written first, then the volatile GamePid publishes both.
    public volatile int GamePid;
    public long GameStartTicks;
    public volatile bool Stopping;
    /// <summary>Why STOP will never be available for this run (the reported process is not the game exe); null while it can still become available.</summary>
    public volatile string? StopBlocked;
}

/// <summary>
/// Starts games through the existing launcher CLI (`--launch &lt;id&gt; --report-pid &lt;file&gt;`, never `--pid-file`: the
/// launcher stays alive as observer) and stops them. "Launcher process exited" means "game exited". The game pid comes
/// from the launcher itself through the report file, for x64 and x86 games alike; STOP only acts on a pid whose image is
/// the game's exe. Closing this client does not touch a running launcher or game: the launcher owns the game.
/// </summary>
internal sealed class LaunchBridge
{
    private readonly object _gate = new();
    private readonly Dictionary<string, GameRun> _runs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised on a pool thread when a run ended: (run, launcher exit code).</summary>
    public event Action<GameRun, int>? RunEnded;
    /// <summary>Raised on a pool thread when the state of a run changed (game pid reported, or STOP ruled out).</summary>
    public event Action? RunChanged;

    /// <summary>Folder of the report files, inside the client data folder (one test boundary: SKYNET_CLIENT_DIR).</summary>
    public static string RunDir => Path.Combine(ConfigStore.RootDir, "aether-run");

    public static string? FindLauncher()
    {
        var env = Environment.GetEnvironmentVariable("SKYNET_LAUNCHER_EXE");
        if (!string.IsNullOrWhiteSpace(env)) return File.Exists(env) ? env : null;
        const string name = "SKYNET Steam Client.exe";
        foreach (var dir in new[] { AppContext.BaseDirectory, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "SKYNET Steam Client")) })
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public bool IsRunning(string gameId) { lock (_gate) return _runs.ContainsKey(gameId); }

    public GameRun? RunningAny() { lock (_gate) return _runs.Values.FirstOrDefault(r => r.GamePid != 0); }

    public GameRun? Get(string gameId) { lock (_gate) return _runs.GetValueOrDefault(gameId); }

    /// <summary>Starts the launcher for the game. Returns an error text, or null when started.</summary>
    public string? Play(GameEntry game)
    {
        lock (_gate) if (_runs.ContainsKey(game.Id)) return "Already running";
        var launcher = FindLauncher();
        if (launcher is null) return "Launcher not found (set SKYNET_LAUNCHER_EXE)";

        // A name nobody else uses and this client never reuses: the file cannot be stale, and a reader of the exact name never sees a partial pid.
        var reportFile = Path.Combine(RunDir, Guid.NewGuid().ToString("N") + ".pid");
        var psi = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(launcher)!,
        };
        psi.ArgumentList.Add("--launch");
        psi.ArgumentList.Add(game.Id);
        psi.ArgumentList.Add("--report-pid");
        psi.ArgumentList.Add(reportFile);

        Process proc;
        try { proc = Process.Start(psi) ?? throw new InvalidOperationException("no process"); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return "Cannot start the launcher: " + ex.Message; }

        var run = new GameRun
        {
            GameId = game.Id,
            Name = game.Name,
            ExePath = game.ExecutablePath,
            Launcher = proc,
            ReportFile = reportFile,
        };
        lock (_gate) _runs[game.Id] = run;

        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) =>
        {
            int code;
            try { code = proc.ExitCode; } catch { code = -1; }
            lock (_gate) _runs.Remove(game.Id);
            DeleteReportFiles(run);
            RunEnded?.Invoke(run, code);
        };
        _ = Task.Run(() => WaitForReport(run));
        return null;
    }

    private static void DeleteReportFiles(GameRun run)
    {
        foreach (var f in new[] { run.ReportFile, run.ReportFile + ".tmp" })
            try { File.Delete(f); } catch { /* best effort: the name is unique, nothing reads it again */ }
    }

    /// <summary>
    /// Waits for the launcher's report file (200 ms poll, no time cap: the launcher resolves the session, which can include
    /// LAN discovery, before it launches; the only bound is the launcher exiting). Then checks that the reported process is the game exe.
    /// </summary>
    private void WaitForReport(GameRun run)
    {
        try
        {
            string? text = null;
            while (text is null)
            {
                if (File.Exists(run.ReportFile))
                {
                    try { text = File.ReadAllText(run.ReportFile).Trim(); }
                    catch (IOException) { /* the launcher's move or a scanner still holds it: look again */ }
                    catch (UnauthorizedAccessException) { }
                    if (text is not null) break;
                }
                if (run.Launcher.HasExited) return;
                Thread.Sleep(200);
            }

            if (!int.TryParse(text, out var pid) || pid <= 0)
            {
                run.StopBlocked = "the launcher reported an unreadable game pid; STOP is not available for this game";
                RunChanged?.Invoke();
                return;
            }

            var image = ProcessTools.ImagePath(pid);
            if (image is null)
            {
                run.StopBlocked = "the reported game process cannot be inspected (it may have exited); STOP is not available for this game";
                RunChanged?.Invoke();
                return;
            }
            if (!SamePath(image, run.ExePath))
            {
                run.StopBlocked = $"the reported process is not the game exe ({Path.GetFileName(image)}); STOP is not available for this game";
                RunChanged?.Invoke();
                return;
            }

            try
            {
                using var p = Process.GetProcessById(pid);
                run.GameStartTicks = p.StartTime.Ticks;
            }
            catch (ArgumentException) { return; }   // exited meanwhile; the launcher exit ends the run
            catch (InvalidOperationException) { return; }
            run.GamePid = pid;
            RunChanged?.Invoke();
        }
        catch { /* the launcher exited meanwhile */ }
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Why STOP is unavailable for this game, or null when it can be used.</summary>
    public static string? StopUnavailableReason(GameRun run)
    {
        if (run.StopBlocked is { } blocked) return blocked;
        if (run.GamePid == 0) return "Waiting for the launcher to report the game process (STOP needs a launcher with --report-pid)";
        return null;
    }

    /// <summary>STOP: CloseMainWindow, 1.5 s, Kill; by the pid the launcher reported (image checked), never by name.</summary>
    public void Stop(GameRun run)
    {
        if (StopUnavailableReason(run) is not null || run.Stopping) return;
        run.Stopping = true;
        _ = Task.Run(() =>
        {
            try
            {
                using var p = Process.GetProcessById(run.GamePid);
                if (p.StartTime.Ticks != run.GameStartTicks) return; // pid was reused
                p.CloseMainWindow();
                if (!p.WaitForExit(1500)) p.Kill();
            }
            catch { /* already gone */ }
            finally { run.Stopping = false; }
        });
    }
}

internal static class ProcessTools
{
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, char[] buf, ref int size);

    public static string? ImagePath(int pid)
    {
        var h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return null;
        try
        {
            var buf = new char[1024];
            var size = buf.Length;
            return QueryFullProcessImageNameW(h, 0, buf, ref size) ? new string(buf, 0, size) : null;
        }
        finally { CloseHandle(h); }
    }
}
