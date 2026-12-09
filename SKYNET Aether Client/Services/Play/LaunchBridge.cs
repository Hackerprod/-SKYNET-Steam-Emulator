using System.Diagnostics;
using System.Runtime.InteropServices;
using SKYNET.Client.Diag;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Services.Play;

/// <summary>One game this client started: the launcher process (observer) and, when known, the game process.</summary>
internal sealed class GameRun
{
    public required string GameId { get; init; }
    public required string Name { get; init; }
    public required string ExePath { get; init; }
    public required ISpawned Launcher { get; init; }
    /// <summary>File the launcher writes the game pid to (--report-pid); unique per run.</summary>
    public required string ReportFile { get; init; }
    /// <summary>File the launcher writes why a launch failed to (--result-file, exit code 1 only); unique per run.</summary>
    public required string ResultFile { get; init; }
    /// <summary>Why the launch failed, read from <see cref="ResultFile"/> before the run's files are deleted; set only for exit code 1 and only when the launcher wrote it (an older launcher does not).</summary>
    public volatile LocText? Failure;
    // Written on a pool thread, read on the UI thread: GameStartTicks is written first, then the volatile GamePid publishes both.
    public volatile int GamePid;
    public long GameStartTicks;
    public volatile bool Stopping;
    /// <summary>Why STOP will never be available for this run (the reported process is not the game exe); null while it can still become available.</summary>
    public volatile LocText? StopBlocked;
    /// <summary>The game's "Diagnose problems" setting was on when it was started: the launcher was given <c>--status-file</c> and <see cref="StatusFile"/> is watched. False: none of the diagnosis exists for this run.</summary>
    public bool DiagOn { get; init; }
    /// <summary>The launcher's diagnosis feed of this run (<c>--status-file</c>, unique per run); null when not diagnosed.</summary>
    public string? StatusFile { get; init; }
    /// <summary>The newest status read while the game ran (null until the launcher wrote one).</summary>
    public volatile DiagStatus? Diag;
    /// <summary>The status read once after the launcher exited, before the files are deleted: the report of the run (null when not diagnosed or nothing readable).</summary>
    public volatile DiagStatus? FinalDiag;
}

/// <summary>
/// Starts games through the existing launcher CLI (`--launch &lt;id&gt; --report-pid &lt;file&gt; --result-file &lt;file&gt;`, never `--pid-file`: the
/// launcher stays alive as observer) and stops them. "Launcher process exited" means "game exited". The game pid comes
/// from the launcher itself through the report file, for x64 and x86 games alike; STOP only acts on a pid whose image is
/// the game's exe. Closing this client does not touch a running launcher or game: the launcher owns the game.
/// </summary>
internal sealed class LaunchBridge
{
    private readonly object _gate = new();
    private readonly ILauncherRunner _runner;
    private readonly Dictionary<string, GameRun> _runs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised on a pool thread when a run ended: (run, launcher exit code).</summary>
    public event Action<GameRun, int>? RunEnded;
    /// <summary>Raised on a pool thread when the state of a run changed (game pid reported, or STOP ruled out).</summary>
    public event Action? RunChanged;
    /// <summary>Raised on a pool thread when a diagnosed run's status file changed (a separate event: the shared status line is not rewritten per change).</summary>
    public event Action? DiagChanged;

    /// <summary>Test seams: how often the status file of a running game is looked at (ms), and how many status files were read by any bridge (0 for a client that never diagnoses).</summary>
    internal static int DiagPollMs = 1000;
    internal static int DiagReads;

    /// <summary>Folder of the report files, inside the client data folder (one test boundary: SKYNET_CLIENT_DIR).</summary>
    public static string RunDir => Path.Combine(ConfigStore.RootDir, "aether-run");

    public LaunchBridge(ILauncherRunner runner) { _runner = runner; }

    public bool IsRunning(string gameId) { lock (_gate) return _runs.ContainsKey(gameId); }

    public GameRun? RunningAny() { lock (_gate) return _runs.Values.FirstOrDefault(r => r.GamePid != 0); }

    public GameRun? Get(string gameId) { lock (_gate) return _runs.GetValueOrDefault(gameId); }

    /// <summary>
    /// Starts the launcher for the game. Returns an error text, or null when started. <paramref name="diagnose"/> (the game's setting, read fresh by the caller): the launcher gets
    /// <c>--status-file</c> and <c>--diagnose on</c> together (so client and launcher cannot disagree if the config changes meanwhile) and the status file is watched; false: no argument, no file, no task.
    /// </summary>
    public LocText? Play(GameEntry game, bool diagnose)
    {
        lock (_gate) if (_runs.ContainsKey(game.Id)) return new LocText("Client.Launch.AlreadyRunning");

        // A name nobody else uses and this client never reuses: the file cannot be stale, and a reader of the exact name never sees a partial pid.
        var stem = Path.Combine(RunDir, Guid.NewGuid().ToString("N"));
        var reportFile = stem + ".pid";
        var resultFile = stem + ".result";
        var statusFile = diagnose ? stem + ".diag" : null;
        var args = new List<string> { "--launch", game.Id, "--report-pid", reportFile, "--result-file", resultFile };
        if (statusFile != null) args.AddRange(new[] { "--status-file", statusFile, "--diagnose", "on" });
        var proc = _runner.Spawn(args, out var error);
        if (proc is null) return error ?? new LocText("Client.Launch.CannotStart", "");

        var run = new GameRun
        {
            GameId = game.Id,
            Name = game.Name,
            ExePath = game.ExecutablePath,
            Launcher = proc,
            ReportFile = reportFile,
            ResultFile = resultFile,
            DiagOn = diagnose,
            StatusFile = statusFile,
        };
        lock (_gate) _runs[game.Id] = run;

        // plan-A17 S4: a native-injected, diagnosed run carries its own in-process RunObserver (no separate
        // launcher process, so no status file for it to write) -- see NativeLauncherRunner.cs. Its events are
        // wired directly into run.Diag/FinalDiag with the exact same DiagStatus.From(...) conversion the
        // legacy launcher's own DiagStatusSink uses before writing the file, so DiagRunUi (the card line, the
        // Problem detected dialog) reads the identical shape of object either way. Everything else (the legacy
        // CLI runner, or a run that was not diagnosed) keeps the status-file feed exactly as before.
        TaskCompletionSource<bool>? observerDone = null;
        if (run.DiagOn && proc is IObservedSpawned { Observer: { } observer })
        {
            observerDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = observerDone;
            observer.VerdictChanged += (_, v) =>
            {
                run.Diag = DiagStatus.From(v, finished: false, worstWasEarlier: false, bundleDir: null);
                DiagChanged?.Invoke();
            };
            observer.Finished += r =>
            {
                run.FinalDiag = DiagStatus.From(r.Verdict, finished: true, r.WorstWasEarlier, r.BundleDir);
                run.Diag = run.FinalDiag;
                done.TrySetResult(true);
            };
        }

        _ = proc.Exit.ContinueWith(t => _ = FinishRun(run, t.IsCompletedSuccessfully ? t.Result : -1, observerDone), TaskScheduler.Default);
        _ = Task.Run(() => WaitForReport(run));
        if (run.DiagOn && observerDone == null) _ = Task.Run(() => WatchStatus(run));
        return null;
    }

    /// <summary>
    /// Ends the run: with <paramref name="observerDone"/> (plan-A17 S4, native-observed diagnosis) waits for the
    /// observer's own <c>Finished</c> event to have set <c>run.FinalDiag</c> already -- bounded the same 20 s the
    /// legacy launcher's own <c>DiagStatusSink.WaitFinished</c> gives its process before it lets itself exit, so
    /// the game's own, much earlier, process exit never races the verdict the Problem detected dialog reads.
    /// Without it (the legacy CLI runner, or no diagnosis): byte-identical to before S4.
    /// </summary>
    private async Task FinishRun(GameRun run, int code, TaskCompletionSource<bool>? observerDone)
    {
        lock (_gate) _runs.Remove(run.GameId);
        if (code == 1) run.Failure = ReadFailure(run);   // before the files go
        if (observerDone != null) await Task.WhenAny(observerDone.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        else if (run.DiagOn) run.FinalDiag = ReadStatus(run) ?? run.Diag;   // the launcher's last write came before its exit
        DeleteReportFiles(run);
        RunEnded?.Invoke(run, code);
    }

    private static DiagStatus? ReadStatus(GameRun run)
    {
        Interlocked.Increment(ref DiagReads);
        return DiagStatus.Read(run.StatusFile!);
    }

    /// <summary>
    /// The diagnosed run's feed: once per <see cref="DiagPollMs"/> a stat of the status file (no timer; the loop ends with the launcher or the report) and, when its stamp or length changed, a read.
    /// A file that is missing, locked, partial or not a status keeps the previous state.
    /// </summary>
    private async Task WatchStatus(GameRun run)
    {
        try
        {
            long ticks = -1, length = -1;
            while (!run.Launcher.HasExited)
            {
                var info = new FileInfo(run.StatusFile!);
                if (info.Exists && (info.LastWriteTimeUtc.Ticks != ticks || info.Length != length))
                {
                    var stamp = (info.LastWriteTimeUtc.Ticks, info.Length);
                    if (ReadStatus(run) is { } s)   // a failed read (the launcher's replace was in flight) is looked at again next time
                    {
                        (ticks, length) = stamp;
                        run.Diag = s;
                        DiagChanged?.Invoke();
                        if (s.Finished) return;   // nothing more will come
                    }
                }
                await Task.Delay(DiagPollMs);
            }
        }
        catch { /* the run ended meanwhile: the exit continuation reads the file once more */ }
    }

    /// <summary>The launcher's own reason for exit code 1 (an old launcher writes none: the short status line stays the only text).</summary>
    private static LocText? ReadFailure(GameRun run)
    {
        var r = CliResult.Read(run.ResultFile);
        return r is { Ok: false } ? r.ToLocText() : null;
    }

    private static void DeleteReportFiles(GameRun run)
    {
        var files = new List<string> { run.ReportFile, run.ReportFile + ".tmp", run.ResultFile, run.ResultFile + ".tmp" };
        if (run.StatusFile != null) { files.Add(run.StatusFile); files.Add(run.StatusFile + ".tmp"); }
        foreach (var f in files)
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
                run.StopBlocked = new LocText("Client.Stop.BadPid");
                RunChanged?.Invoke();
                return;
            }

            var image = ProcessTools.ImagePath(pid);
            if (image is null)
            {
                run.StopBlocked = new LocText("Client.Stop.NoInspect");
                RunChanged?.Invoke();
                return;
            }
            if (!SamePath(image, run.ExePath))
            {
                run.StopBlocked = new LocText("Client.Stop.NotGameExe", Path.GetFileName(image));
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
    public static LocText? StopUnavailableReason(GameRun run)
    {
        if (run.StopBlocked is { } blocked) return blocked;
        if (run.GamePid == 0) return new LocText("Client.Stop.Waiting");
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
