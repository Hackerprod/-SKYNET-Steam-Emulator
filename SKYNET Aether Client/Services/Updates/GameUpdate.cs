using SKYNET.Client.Services;
using SKYNET.Client.Services.Updates;

using SKYNET.Aether.Client.Ui;
namespace SKYNET.Aether.Client.Services.Updates;

/// <summary>What a game's UPDATES block is doing. Preparing: the Steam/busy probe and its confirm (nothing changed yet); Closing/Comparing/Updating: a run; Stopping: cancel pressed, the run is ending.</summary>
internal enum UpdateKind { Idle, Checking, Preparing, Closing, Comparing, Updating, Stopping }

/// <summary>
/// Every outside thing the update flows touch, so a test can replace ALL of them and nothing can reach a real Steam, a real process list or a real server:
/// <see cref="GameUpdates"/> has no default for any of these (the real ones are built in <c>UpdateEnvReal</c>, used only by the shell).
/// </summary>
internal sealed class UpdateEnv
{
    /// <summary>The server base URL and a session token (null token: not signed in). Never throws for a missing session.</summary>
    public required Func<CancellationToken, Task<(string? BaseUrl, string? Token)>> Access { get; init; }
    /// <summary>Is Steam (steam.exe or steamwebhelper.exe) running?</summary>
    public required Func<bool> SteamRunning { get; init; }
    /// <summary>The process list the busy guard looks at (the game or a dedicated server running from the install).</summary>
    public required Func<IReadOnlyList<ProcessEntry>> Processes { get; init; }
    /// <summary>Everything the Steam close step touches (probe, steam.exe path, the shutdown call, the delay).</summary>
    public required Func<SteamCloseDeps> CloseDeps { get; init; }
    /// <summary>The HTTP client of one operation for a base URL; null: the update code makes (and disposes) its own.</summary>
    public required Func<string, UpdateClient?> ClientFor { get; init; }
    public required Func<IUpdateFileOps> Ops { get; init; }
    /// <summary>One line to the log (never a token).</summary>
    public required Action<string> Log { get; init; }
    /// <summary>Throws when the caller is not on the UI thread (a test hook; a no-op in the shell).</summary>
    public required Action AssertUi { get; init; }
    /// <summary>Last look at the request before it runs (tests shorten waits); null in the shell.</summary>
    public Action<ApplyRequest>? Tune { get; init; }
}

/// <summary>One game's UPDATES state. UI thread only; the screen renders it, <see cref="GameUpdates"/> changes it.</summary>
internal sealed class GameUpdate
{
    public UpdateKind Kind;
    public bool Full;                      // with Checking: a full (hashing) check
    public UpdateStatus? Last;             // the last finished check; null = not checked
    public Func<string>? Status;           // the headline renderer (null = "not checked yet")
    public Func<string>? Detail;           // the second line renderer (null = none)
    public double Fraction;
    internal CancellationTokenSource? Cts;
    internal Task? Worker;                 // the pool task that does the I/O of the operation (what the exit waits for)

    public bool Busy => Kind != UpdateKind.Idle;
    /// <summary>A run is in progress or about to begin: PLAY / LAUNCH NOW refuse. A check does not count (the launcher blocks only while an update runs).</summary>
    public bool Active => Kind is UpdateKind.Preparing or UpdateKind.Closing or UpdateKind.Comparing or UpdateKind.Updating or UpdateKind.Stopping;
    public bool Running => Kind is UpdateKind.Closing or UpdateKind.Comparing or UpdateKind.Updating;
    public bool ShowBar => (Kind == UpdateKind.Checking && Full) || Running || Kind == UpdateKind.Stopping;
}

/// <summary>
/// The update operations of every game, process-wide: they outlive the detail screen that started them (the screen only renders this state).
/// All state is touched on the UI thread; pool threads only do I/O and hand progress back through one coalescing slot (<see cref="Pump"/>).
/// </summary>
internal sealed class GameUpdates
{
    private readonly Dictionary<string, GameUpdate> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly UpdateEnv _env;
    private readonly Action<Action> _post;               // runs on the UI thread, never inline, safe from any thread
    private readonly Action _invalidate;
    private readonly Func<string, Task<bool>> _askCloseSteam;   // the Steam confirm for a game (false = cancelled)
    private readonly Action<string> _cancelAsk;                 // completes that game's pending confirm with "cancel"

    public GameUpdates(UpdateEnv env, Action<Action> post, Action invalidate, Func<string, Task<bool>> askCloseSteam, Action<string> cancelAsk)
    {
        _env = env;
        _post = post;
        _invalidate = invalidate;
        _askCloseSteam = askCloseSteam;
        _cancelAsk = cancelAsk;
    }

    public GameUpdate Get(string id)
    {
        if (!_map.TryGetValue(id, out var u)) _map[id] = u = new GameUpdate();
        return u;
    }

    /// <summary>The detail screen opened: an idle game starts "not checked" again (a running operation is shown as it is).</summary>
    public void Open(string id)
    {
        var u = Get(id);
        if (u.Kind != UpdateKind.Idle) return;
        u.Last = null;
        u.Status = null;
        u.Detail = null;
        u.Fraction = 0;
    }

    /// <summary>True while an update of the game runs or is about to (see <see cref="GameUpdate.Active"/>).</summary>
    public bool IsActive(string id) => _map.TryGetValue(id, out var u) && u.Active;

    /// <summary>
    /// The gate in front of PLAY and LAUNCH NOW: refused with an info dialog while this game's update runs; a game whose last update did not finish asks first (the launcher's
    /// "launch anyway" warning, the install record is read off the UI thread). True when the launch may go on. UI thread (the awaits resume there).
    /// </summary>
    public async Task<bool> MayPlayAsync(string id, string exe, Modals modals)
    {
        _env.AssertUi();
        if (IsActive(id)) { await modals.AskAsync(id, Modals.UpdateBusy); return false; }
        var unfinished = await Task.Run(() => InstallRecord.UnfinishedText(exe));
        if (unfinished is not null && !await modals.AskAsync(id, Modals.Unfinished(unfinished))) return false;
        if (IsActive(id)) { await modals.AskAsync(id, Modals.UpdateBusy); return false; }   // an update began while the dialog was open
        return true;
    }

    private static Func<string> L(string key, params object[] args) => () => Loc.T(key, args);

    private void SetStatus(GameUpdate u, Func<string>? status) { u.Status = status; }

    // ---------------------------------------------------------------- progress slot

    /// <summary>
    /// Latest value wins, at most one post pending. The worker stores the value, then posts only when none is pending; the posted step clears the pending flag
    /// FIRST and reads the value afterwards, so a value stored after the clear posts again and the last value of a burst is always shown.
    /// </summary>
    private sealed class Pump
    {
        private readonly Action<Action> _post;
        private readonly Action<object> _apply;
        private object? _latest;
        private int _pending;

        public Pump(Action<Action> post, Action<object> apply) { _post = post; _apply = apply; }

        public void Offer(object value)
        {
            Volatile.Write(ref _latest, value);
            if (Interlocked.Exchange(ref _pending, 1) == 0) _post(Step);
        }

        private void Step()
        {
            Volatile.Write(ref _pending, 0);
            var v = Volatile.Read(ref _latest);
            if (v != null) _apply(v);
        }
    }

    private sealed record ClosingTick(int Seconds);

    // ---------------------------------------------------------------- CHECK / FULL CHECK

    public async Task CheckAsync(string id, string exe, uint appId, bool full)
    {
        _env.AssertUi();
        var u = Get(id);
        if (u.Kind != UpdateKind.Idle) return;
        var cts = new CancellationTokenSource();
        u.Cts = cts;
        u.Kind = UpdateKind.Checking;
        u.Full = full;
        u.Fraction = 0;
        u.Detail = null;
        SetStatus(u, L(full ? "Upd.ReadingFiles" : "Upd.Checking"));
        _invalidate();
        var pump = new Pump(_post, v =>
        {
            _env.AssertUi();
            if (!ReferenceEquals(u.Cts, cts) || u.Kind != UpdateKind.Checking) return;
            var (done, total) = ((long, long))v;
            if (total > 0) u.Fraction = Math.Min(1.0, (double)done / total);
            _invalidate();
        });
        try
        {
            var (baseUrl, token) = await Access(cts.Token);
            var req = new UpdateCheckRequest { ExePath = exe, AppId = appId, BaseUrl = baseUrl ?? "", FullCheck = full };
            var client = baseUrl == null ? null : _env.ClientFor(baseUrl);
            try
            {
                var worker = Task.Run(() => UpdateChecker.CheckAsync(req, _ => Task.FromResult(token), (done, total) => pump.Offer((done, total)), cts.Token, client));
                u.Worker = worker;
                var status = await worker;
                u.Last = status;
                SetStatus(u, () => status.Headline);
            }
            finally { client?.Dispose(); }
        }
        catch (OperationCanceledException) { SetStatus(u, L("Upd.CheckCancelled")); }
        catch (Exception ex) { SetStatus(u, L("Upd.CheckFailed", ex.Message)); }
        finally
        {
            u.Kind = UpdateKind.Idle;
            u.Fraction = 0;
            u.Cts = null;
            u.Worker = null;
            cts.Dispose();
            _invalidate();
        }
    }

    private async Task<(string? BaseUrl, string? Token)> Access(CancellationToken ct)
    {
        try { return await _env.Access(ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return (null, null); }   // no session: the check and the run report "not signed in" themselves
    }

    // ---------------------------------------------------------------- UPDATE

    public async Task UpdateAsync(string id, string exe, uint appId)
    {
        _env.AssertUi();
        var u = Get(id);
        if (u.Kind != UpdateKind.Idle) return;
        var cts = new CancellationTokenSource();
        u.Cts = cts;
        var last = u.Last;
        try
        {
            // A Steam install with Steam running: ask first (nothing changes on Cancel), and never when the game itself is running.
            var closeSteam = false;
            if (last?.ManagedBySteam == true)
            {
                u.Kind = UpdateKind.Preparing;
                _invalidate();
                var (running, busy) = await Task.Run(() =>
                {
                    var r = SteamCloser.NeedsClose(true, _env.SteamRunning());
                    var root = r ? UpdateLayout.FindRoot(exe) : null;
                    return (r && root != null, root == null ? null : GameBusyGuard.FindBusy(root, _env.Processes()));
                });
                if (cts.IsCancellationRequested) return;
                if (running && busy != null) { SetStatus(u, L("Upd.GameRunning", busy)); return; }
                if (running)
                {
                    var ok = await _askCloseSteam(id);
                    if (!ok || cts.IsCancellationRequested) return;
                    closeSteam = true;
                }
            }

            u.Kind = UpdateKind.Updating;
            u.Fraction = 0;
            u.Detail = null;
            SetStatus(u, L("Upd.Starting"));
            _invalidate();

            var pump = new Pump(_post, v => ApplyTick(u, cts, v));
            var (baseUrl, token) = await Access(cts.Token);
            // the last check found differing files: compare even when the version says "already current"; after a full check do not let the record vouch for any file
            var foundDiffs = last != null && last.State == UpdateState.UpdateAvailable && last.ChangedFiles > 0;
            var client = baseUrl == null ? null : _env.ClientFor(baseUrl);
            try
            {
                var req = new ApplyRequest
                {
                    ForceCompare = foundDiffs && (last!.Verified || last.ExactByRecord), TrustRecord = !(foundDiffs && last!.Verified),
                    ExePath = exe, AppId = appId, BaseUrl = baseUrl ?? "", Token = _ => Task.FromResult(token),
                    Client = client, Ops = _env.Ops(), Processes = _env.Processes, SteamRunning = _env.SteamRunning,
                    EnsureSteamClosed = closeSteam ? (ct => SteamCloser.CloseAsync(_env.CloseDeps(), ct, sec => pump.Offer(new ClosingTick(sec)))) : null,
                    Progress = p => pump.Offer(p),
                    Log = _env.Log,
                };
                _env.Tune?.Invoke(req);
                var worker = Task.Run(() => UpdateApplier.ApplyAsync(req, cts.Token));
                u.Worker = worker;
                var result = await worker;
                SetStatus(u, () => result.Display);
                u.Detail = null;
                if (result.Ok) { UpdateChecker.ForgetCache(); u.Last = null; }
            }
            finally { client?.Dispose(); }
        }
        catch (OperationCanceledException) { SetStatus(u, L("Apply.Paused")); }   // cancelled before the run began (the session lookup); a started run reports its own result
        catch (Exception ex) { SetStatus(u, L("Upd.UpdateFailed", ex.Message)); }
        finally
        {
            u.Kind = UpdateKind.Idle;
            u.Fraction = 0;
            u.Cts = null;
            u.Worker = null;
            cts.Dispose();
            _invalidate();
        }
    }

    /// <summary>One step of the run's progress on the UI thread (the coalesced latest value). Ignored once the run ended and, as the launcher, once cancel was pressed (no flicker back to the file line).</summary>
    private void ApplyTick(GameUpdate u, CancellationTokenSource owner, object v)
    {
        _env.AssertUi();
        if (!ReferenceEquals(u.Cts, owner) || !u.Running) return;   // ended, or Stopping/Preparing: not for this step
        if (v is ClosingTick c)
        {
            u.Kind = UpdateKind.Closing;
            SetStatus(u, L("Upd.Closing", c.Seconds, SteamCloser.TimeoutSeconds));
            u.Detail = null;
            _invalidate();
            return;
        }
        var p = (ApplyProgress)v;
        if (p.BytesTotal > 0) u.Fraction = Math.Min(1.0, (double)p.BytesDone / p.BytesTotal);
        if (p.Phase == ApplyPhase.Comparing)
        {
            u.Kind = UpdateKind.Comparing;
            SetStatus(u, L("Upd.Comparing"));
            u.Detail = p.Notice.Length == 0 ? null : () => p.NoticeDisplay;
            _invalidate();
            return;
        }
        u.Kind = UpdateKind.Updating;
        long done = p.BytesDone, total = p.BytesTotal, perSecond = (long)p.BytesPerSecond;
        var showSpeed = p.BytesPerSecond > 1024;
        var file = ShortName(p.CurrentFile);
        int index = p.FileIndex, count = p.FileCount;
        SetStatus(u, L("Upd.FileOf", index, count));
        u.Detail = () => Loc.T("Upd.Bytes", UpdateStatus.Size(done), UpdateStatus.Size(total), showSpeed ? Loc.T("Upd.Speed", UpdateStatus.Size(perSecond)) : "") + "\n" + file;
        _invalidate();
    }

    private static string ShortName(string rel) => rel.Length <= 60 ? rel : "..." + rel.Substring(rel.Length - 57);

    // ---------------------------------------------------------------- cancel

    /// <summary>The user pressed a cancel button: a run goes to Stopping (the file line stops changing) and ends resumable; a check just ends.</summary>
    public void Stop(string id)
    {
        _env.AssertUi();
        if (!_map.TryGetValue(id, out var u) || u.Cts == null) return;
        if (u.Running)
        {
            u.Kind = UpdateKind.Stopping;
            SetStatus(u, L("Upd.Stopping"));
        }
        try { u.Cts.Cancel(); } catch (ObjectDisposedException) { }
        _invalidate();
    }

    /// <summary>Whatever the game is doing ends (the game was removed): a run is stopped, a pending confirm is answered "cancel", a check is cancelled.</summary>
    public void Abort(string id)
    {
        _env.AssertUi();
        if (!_map.TryGetValue(id, out var u) || u.Cts == null) return;
        Stop(id);
        if (u.Kind == UpdateKind.Preparing) _cancelAsk(id);
    }

    /// <summary>config.json no longer lists some game (removed in the other launcher or by hand): its pending confirm is answered "cancel", a check or update of it is aborted (resumable) and nothing starts from it; idle state is dropped.</summary>
    public void Reconcile(ICollection<string> present)
    {
        _env.AssertUi();
        foreach (var id in _map.Keys.ToList())
        {
            if (present.Contains(id)) continue;
            var u = _map[id];
            if (u.Kind == UpdateKind.Idle) _map.Remove(id);
            else Abort(id);   // a pending confirm is answered "cancel"; a check, a running or a stopping update ends (resumable) when the game is gone from a clean read
        }
    }

    /// <summary>
    /// The client closes: every operation is cancelled and the process waits (bounded) for the pool workers to leave, because the process ends with its threads:
    /// a run needs that moment to flush its journal and end the staging, so the next UPDATE resumes cheaply. Past the bound the run stays crash-safe (resumable).
    /// </summary>
    public void CancelAll(int waitMs)
    {
        var workers = new List<Task>();
        foreach (var u in _map.Values)
        {
            var cts = u.Cts;
            if (cts == null) continue;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            if (u.Worker is { } w) workers.Add(w);
        }
        foreach (var id in _map.Keys.ToList()) _cancelAsk(id);
        if (workers.Count == 0) return;
        try { Task.WaitAll(workers.ToArray(), waitMs); } catch (Exception) { /* a worker that faulted or was cancelled: nothing more to wait for */ }
    }
}
