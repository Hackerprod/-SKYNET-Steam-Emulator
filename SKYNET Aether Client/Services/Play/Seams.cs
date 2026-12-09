using System.ComponentModel;
using System.Diagnostics;
using SKYNET.Client.Diag;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Services.Play;

// The five seams of the PLAY flow and the capture card (S5). Every consumer takes them as constructor parameters WITHOUT defaults, so a test that forgets a fake does not
// compile and nothing can reach the real Windows trust store, the real shell, the real server or the real launcher. The real ones: RelayCaStore.cs (IRelayCa, IShellStart: the
// only file that names the trust store, the shell start and steam://), PlayServer and ProcessRunner below, and Account (IAccountView).

internal enum SessionKind { Checking, SignedIn, NotLoggedIn, Unavailable }

/// <summary>What the PLAY flow and the capture card need to know of the presence session.</summary>
internal interface IAccountView
{
    SessionKind Session { get; }
    bool IsAdmin { get; }
    /// <summary>The server's effective base URL once a resolve configured it, else null (the launcher's own <c>App.Server.BaseUrl</c>).</summary>
    string? BaseUrl { get; }
}

internal static class AccountViews
{
    /// <summary>
    /// The admin test of PLAY and of the capture toggles: a signed-in admin session. Checking, Unavailable (server down or degraded) and NotLoggedIn all count as NOT admin, as a failed
    /// resolve does in the WPF launcher: they can never send an Emulation-off PLAY down the real-Steam path.
    /// </summary>
    public static bool CaptureAllowed(this IAccountView account) => account.Session == SessionKind.SignedIn && account.IsAdmin;
}

/// <summary>The current user's trusted-root store, as far as the relay CA goes (<see cref="IRelayCa"/> real: RelayCaStore.cs).</summary>
internal interface IRelayCa
{
    bool IsInstalled(string thumbprint);
    /// <summary>A certificate with the relay CA's subject is installed (any thumbprint).</summary>
    bool AnyInstalled();
    string Thumbprint(byte[] der);
    void Install(byte[] der);
    /// <summary>Removes every certificate with the relay CA's subject; how many.</summary>
    int RemoveAll();
}

/// <summary>Asks the real Steam client to start a game: the steam://run/&lt;appId&gt; URI and nothing else (real: RelayCaStore.cs).</summary>
internal interface IShellStart
{
    void RunSteam(uint appId);
}

/// <summary>The server requests PLAY and the capture card make (each gives up on its own, see <see cref="ServerClient"/>); the URL is always passed in.</summary>
internal interface IPlayServer
{
    Task<NetRelayInfo?> RelayInfoAsync(string baseUrl);
    Task<BackendsForApp?> BackendsForAppAsync(string baseUrl, uint appId);
    Task<byte[]?> RelayCaAsync(string baseUrl);
    Task<CaptureInfo?> CaptureInfoAsync(string baseUrl, string session);
}

internal sealed class PlayServer : IPlayServer
{
    private readonly ServerClient _client;
    public PlayServer(ServerClient client) { _client = client; }
    public Task<NetRelayInfo?> RelayInfoAsync(string baseUrl) => _client.GetNetRelayInfoAsync(baseUrl);
    public Task<BackendsForApp?> BackendsForAppAsync(string baseUrl, uint appId) => _client.GetBackendsForAppAsync(baseUrl, appId);
    public Task<byte[]?> RelayCaAsync(string baseUrl) => _client.GetNetRelayCaAsync(baseUrl);
    public Task<CaptureInfo?> CaptureInfoAsync(string baseUrl, string session) => _client.GetCaptureInfoAsync(baseUrl, session);
}

/// <summary>A launcher process this client started: its exit (the code) as a task, so nobody can miss it, and a kill by handle.</summary>
internal interface ISpawned
{
    int Id { get; }
    bool HasExited { get; }
    /// <summary>Completes with the exit code (-1 when it cannot be read).</summary>
    Task<int> Exit { get; }
    /// <summary>Kills the process this object started (by handle, never by name).</summary>
    void Kill();
}

/// <summary>
/// A spawned process that also carries an in-process hang/crash observer (plan-A17 S4: <c>GameInjector</c>/
/// <c>NativeLauncherRunner</c>, see <c>Services\Inject\</c>). There is no separate launcher process on that
/// path to write a <c>--status-file</c>, so <see cref="Observer"/>'s own events are what <see cref="LaunchBridge"/>
/// wires straight into <c>GameRun.Diag</c>/<c>FinalDiag</c> instead. Null when the launch was not diagnosed
/// (the game's "Diagnose problems" setting was off): no observer exists, nothing is watched.
/// </summary>
internal interface IObservedSpawned
{
    RunObserver? Observer { get; }
}

/// <summary>Starts the launcher with command-line arguments (hidden). The only way the client reaches the launcher.</summary>
internal interface ILauncherRunner
{
    /// <summary>The launcher exe, or null (SKYNET_LAUNCHER_EXE when set, strictly: a set but missing value gives null, no fallback).</summary>
    string? FindLauncher();
    /// <summary>Null with an error text when the launcher is missing or cannot start.</summary>
    ISpawned? Spawn(IReadOnlyList<string> args, out LocText? error);
}

internal sealed class ProcessRunner : ILauncherRunner
{
    public string? FindLauncher() => Find();

    /// <summary>The launcher exe (also used by the language detection at start).</summary>
    public static string? Find()
    {
        var env = Environment.GetEnvironmentVariable("SKYNET_LAUNCHER_EXE");
        if (!string.IsNullOrWhiteSpace(env)) return File.Exists(env) ? env : null;
        const string name = "SKYNET Steam Client.exe";
        // Published layout: this client sits in "SKYNET Aether Client" beside "SKYNET Client" (the server's own lookup uses the same name). From a bin\ folder only SKYNET_LAUNCHER_EXE finds it.
        foreach (var dir in new[] { AppContext.BaseDirectory, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "SKYNET Steam Client")), Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "SKYNET Client")) })
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public ISpawned? Spawn(IReadOnlyList<string> args, out LocText? error)
    {
        var launcher = FindLauncher();
        if (launcher is null) { error = new LocText("Client.Launch.NoLauncher"); return null; }
        var psi = new ProcessStartInfo(launcher)
        {
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(launcher)!,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            var proc = Process.Start(psi) ?? throw new InvalidOperationException("no process");
            error = null;
            return new SpawnedProcess(proc);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            error = new LocText("Client.Launch.CannotStart", ex.Message);
            return null;
        }
    }

    private sealed class SpawnedProcess : ISpawned
    {
        private readonly Process _p;
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SpawnedProcess(Process p)
        {
            _p = p;
            Id = p.Id;
            p.Exited += (_, _) => Done();
            p.EnableRaisingEvents = true;
            if (p.HasExited) Done();
        }

        private void Done()
        {
            int code;
            try { code = _p.ExitCode; } catch { code = -1; }
            _exit.TrySetResult(code);
        }

        public int Id { get; }
        public bool HasExited => _exit.Task.IsCompleted;
        public Task<int> Exit => _exit.Task;
        public void Kill() { try { _p.Kill(); } catch { /* already gone */ } }
    }
}
