using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Play;
namespace SKYNET.Aether.Client.Screens.Admin;

/// <summary>The answer of a capture preflight: the refusal (null = the capture may start) and the hint that Steam does not look signed in.</summary>
internal sealed record PreflightAnswer(LocText? Refusal, bool SignedOut);

/// <summary>
/// The capture of a real-Steam game as the client tracks it, through the launcher's <c>--capture-real</c> CLI (the injection and the watcher stay in the launcher; this class only
/// spawns it and reads its answer file). One capture at a time, and only from this client instance: a capture of the WPF launcher or of another client is invisible, as the WPF launcher's
/// is per process. There is no STOP: closing the game ends the capture, and closing this client leaves the launcher and the capture running.
/// <para>
/// States (the WPF launcher's status line): none ever, waiting for the result, running (pid; counts once the server answered), ended (counts, or "ended, no answer yet"), failed (the
/// launcher's reason). A launcher that exits with no result file is a failed start, never "finished" (finished means the captured game ended): no answer (<c>Client.Capture.NoAnswer</c>) for exit 0
/// or a kill on the limit, unknown game for exit 2, the launcher error with its code for any other exit (see <see cref="NoFileText"/>).
/// </para>
/// Threading: state is UI-thread only; the spawn waits and the file polls run on the pool and post their result back through <c>post</c>.
/// </summary>
internal sealed class CaptureTracker
{
    private enum Phase { None, Waiting, Running, Ended, Failed }

    private readonly ILauncherRunner _runner;
    private readonly IPlayServer _server;
    private readonly Action<Action> _post;
    private readonly Action _changed;
    private readonly string _runDir;
    private readonly int _preflightMs;
    private readonly int _pollMs;

    private Phase _phase = Phase.None;
    private int _generation;
    private bool _exited;
    private string _name = "";
    private bool _gc, _net;
    private string _session = "";
    private string _url = "";
    private int _pid;
    private LocText? _failure;
    private CaptureInfo? _info;
    private bool _infoBusy;

    /// <param name="runDir">The folder of the answer files (inside the client data folder).</param>
    /// <param name="changed">UI thread: the state changed, the shell redraws and the capture card's loop is looked at again.</param>
    /// <param name="preflightMs">The longest a preflight waits for the launcher's answer before the client kills the process it started (15000 in the client).</param>
    /// <param name="pollMs">How often the answer file is looked at (100 in the client).</param>
    public CaptureTracker(ILauncherRunner runner, IPlayServer server, Action<Action> post, Action changed, string runDir, int preflightMs, int pollMs)
    {
        _runner = runner;
        _server = server;
        _post = post;
        _changed = changed;
        _runDir = runDir;
        _preflightMs = preflightMs;
        _pollMs = pollMs;
    }

    private static LocText NoAnswer => new("Client.Capture.NoAnswer");

    /// <summary>What a launcher that left no result file has to say: the answer file is missing, so the exit code decides. Killed by this client on the limit, or exit 0 (an older launcher raised its
    /// WPF window and exited, or exited without answering): no answer. Exit 2: unknown game. Any other code (1, 3, -1, a crash code): the launcher's own error with the code.</summary>
    internal static LocText NoFileText(int? exitCode, bool killed) => killed || exitCode is null or 0
        ? NoAnswer
        : exitCode == 2 ? new LocText("Client.Status.UnknownGame") : new LocText("Client.Status.LauncherError", exitCode.Value);

    /// <summary>The launcher's answer (null: no file) with how the wait ended: <paramref name="ExitCode"/> of a launcher that exited, <paramref name="Killed"/> when this client killed it on the limit.</summary>
    internal sealed record WaitOutcome(CliResult? Result, int? ExitCode, bool Killed)
    {
        /// <summary>The refusal text of a failed answer: the file's own message, else (no file) the exit-code text, else no answer.</summary>
        public LocText Failure() => Result is not null ? Result.ToLocText() ?? NoAnswer : NoFileText(ExitCode, Killed);
    }

    /// <summary>A capture is waiting for its result or running (a second one is refused).</summary>
    public bool IsBusy => _phase is Phase.Waiting or Phase.Running;

    /// <summary>The capture's counters should be read: it runs, or it just ended and the server has not answered yet.</summary>
    public bool NeedsInfo => _phase == Phase.Running || (_phase == Phase.Ended && _info == null);

    /// <summary>The card's 1 s loop runs for this: a capture is tracked and unanswered or running.</summary>
    public bool Wanted => IsBusy || NeedsInfo;

    /// <summary>The capture session on the server (the folder name), or null before the first capture result.</summary>
    public string? Session => _session.Length > 0 ? _session : null;

    private string NewResultFile() => Path.Combine(_runDir, Guid.NewGuid().ToString("N") + ".capture");

    private static void TryDelete(string file)
    {
        foreach (var f in new[] { file, file + ".tmp" })
            try { File.Delete(f); } catch { /* unique name, best effort */ }
    }

    /// <summary>
    /// The launcher's environment check for this game (it needs the Steam process list and the game's file, which this client does not look at): spawns
    /// <c>--capture-real &lt;id&gt; --preflight --result-file f</c> and waits for the file or the exit, at most the preflight limit. No answer in time kills the process this client started
    /// (by handle, never by name) and is reported as <c>Client.Capture.NoAnswer</c>: an older launcher has no such mode and would otherwise leave a window open.
    /// </summary>
    public async Task<PreflightAnswer> PreflightAsync(string gameId)
    {
        var file = NewResultFile();
        var proc = _runner.Spawn(new[] { "--capture-real", gameId, "--preflight", "--result-file", file }, out var error);
        if (proc is null) return new PreflightAnswer(error ?? NoAnswer, false);
        var answer = await Task.Run(() => WaitResult(proc, file, _preflightMs));
        TryDelete(file);
        return answer.Result is { Ok: true } ok ? new PreflightAnswer(null, ok.SignedOut) : new PreflightAnswer(answer.Failure(), false);
    }

    /// <summary>
    /// Pool thread. The result file (null when the launcher exited without one, or, with a limit, did not answer in time: then the process is killed), plus the exit code or the kill.
    /// <paramref name="limitMs"/> below 0 waits as long as the launcher lives (a capture's watcher waits up to 120 s for the game on its own).
    /// </summary>
    internal WaitOutcome WaitResult(ISpawned proc, string file, int limitMs)
    {
        var start = Environment.TickCount64;
        while (true)
        {
            var r = CliResult.Read(file);
            if (r != null) return new WaitOutcome(r, null, false);
            if (proc.HasExited)
            {
                r = CliResult.Read(file);   // the file may have appeared between the two looks
                return new WaitOutcome(r, proc.Exit.IsCompletedSuccessfully ? proc.Exit.Result : null, false);
            }
            if (limitMs >= 0 && Environment.TickCount64 - start >= limitMs)
            {
                proc.Kill();
                return new WaitOutcome(CliResult.Read(file), null, true);
            }
            Thread.Sleep(_pollMs);
        }
    }

    /// <summary>
    /// Starts the capture: spawns <c>--capture-real &lt;id&gt; [--gc] [--net] --result-file f</c>. Returns a refusal text (nothing to record, a capture already tracked, the launcher cannot start), or
    /// null when requested; the state is "waiting" until the launcher's answer.
    /// </summary>
    public LocText? Start(string gameId, string gameName, bool gc, bool net)
    {
        if (!gc && !net) return new LocText("CapErr.Nothing");
        if (IsBusy) return new LocText("CapErr.Busy");
        var file = NewResultFile();
        var args = new List<string> { "--capture-real", gameId };
        if (gc) args.Add("--gc");
        if (net) args.Add("--net");
        args.Add("--result-file");
        args.Add(file);
        var proc = _runner.Spawn(args, out var error);
        if (proc is null) return error ?? NoAnswer;

        var generation = ++_generation;
        _phase = Phase.Waiting;
        _exited = false;
        _name = gameName;
        _gc = gc;
        _net = net;
        _session = "";
        _url = "";
        _pid = 0;
        _failure = null;
        _info = null;
        _ = Task.Run(() =>
        {
            var r = WaitResult(proc, file, -1);
            TryDelete(file);
            _post(() => Result(generation, r));
        });
        _ = proc.Exit.ContinueWith(_ => _post(() => LauncherExited(generation)), TaskScheduler.Default);
        _changed();
        return null;
    }

    private void Result(int generation, WaitOutcome w)
    {
        if (generation != _generation) return;
        if (w.Result is { Ok: true } r)
        {
            _session = r.Session;
            _url = r.Url;
            _pid = r.Pid;
            _phase = _exited ? Phase.Ended : Phase.Running;
        }
        else
        {
            _failure = w.Failure();
            _phase = Phase.Failed;
        }
        _changed();
    }

    private void LauncherExited(int generation)
    {
        if (generation != _generation) return;
        _exited = true;
        if (_phase == Phase.Running) { _phase = Phase.Ended; _changed(); }
    }

    /// <summary>The status line, as the WPF launcher's (<c>RealSteamCapture.Status</c>).</summary>
    public string StatusText() => _phase switch
    {
        Phase.Waiting => Loc.T("Capture.Status.Waiting", _name),
        Phase.Failed => _failure!.Display,
        Phase.Running => _info == null ? Loc.T("Capture.Status.NothingYet", _name, _pid) : Loc.T("Capture.Status.Running", _name, _pid, Counts()),
        Phase.Ended => _info == null ? Loc.T("Capture.Status.EndedNoAnswer") : Loc.T("Capture.Status.Finished", _name, Counts()),
        _ => Loc.T("Capture.None"),
    };

    // gc file: the hook-loaded and gc-interface-hooked markers + one record per message; net file: the recorder's records; flows: the server relay's own HTTP exchanges
    private string Counts()
    {
        var parts = new List<string>();
        if (_gc)
        {
            var n = _info?.Records("gc") ?? 0;
            parts.Add(n < 2 ? Loc.T("Capture.Counts.WaitingGc") : Loc.N("Capture.Counts.Gc.one", "Capture.Counts.Gc.other", n - 2));
        }
        if (_net)
            parts.Add(Loc.N("Capture.Counts.Records.one", "Capture.Counts.Records.other", _info?.Records("net") ?? 0) + ", " + Loc.N("Capture.Counts.Requests.one", "Capture.Counts.Requests.other", _info?.Records("flows") ?? 0));
        return Loc.T("Capture.Counts.OnServer", string.Join("; ", parts));
    }

    /// <summary>
    /// One counters read (the server request gives up after 2 s), one at a time: a call while one runs does nothing. Reads the capture's own server URL (from the launcher's answer),
    /// not the configured one. UI thread (the continuation resumes there).
    /// </summary>
    public async Task PollAsync()
    {
        if (!NeedsInfo || _infoBusy || _session.Length == 0 || _url.Length == 0) return;
        _infoBusy = true;
        var generation = _generation;
        var session = _session;
        var url = _url;
        try
        {
            var info = await Task.Run(() => _server.CaptureInfoAsync(url, session));
            if (generation == _generation && info != null) _info = info;
        }
        catch (Exception) { /* no answer: the next tick asks again */ }
        finally { _infoBusy = false; }
    }
}
