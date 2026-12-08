using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SKYNET.Client.Models;

namespace SKYNET.Aether.Client;

/// <summary>One game this client started: the launcher process (observer) and, when known, the game process.</summary>
internal sealed class GameRun
{
    public required string GameId { get; init; }
    public required string Name { get; init; }
    public required string ExePath { get; init; }
    public required bool IsX64 { get; init; }
    public required Process Launcher { get; init; }
    // Written on a pool thread, read on the UI thread: GameStartTicks is written first, then the volatile GamePid publishes both.
    public volatile int GamePid;
    public long GameStartTicks;
    public volatile bool Stopping;
}

/// <summary>
/// Starts games through the existing launcher CLI (`--launch &lt;id&gt;`, never `--pid-file`: the launcher stays alive as
/// observer) and stops them. "Launcher process exited" means "game exited". The game pid is found as the child of the
/// launcher process whose image is the game's exe, and only for x64 games (an x86 game may be created by the
/// EasyHook32 helper service, so its parent is not guaranteed); until the launcher offers --report-pid, STOP is
/// therefore only available for x64 games.
/// </summary>
internal sealed class LaunchBridge
{
    private readonly object _gate = new();
    private readonly Dictionary<string, GameRun> _runs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised on a pool thread when a run ended: (run, launcher exit code).</summary>
    public event Action<GameRun, int>? RunEnded;
    /// <summary>Raised on a pool thread when the state of a run changed (game pid found).</summary>
    public event Action? RunChanged;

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

        var psi = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(launcher)!,
        };
        psi.ArgumentList.Add("--launch");
        psi.ArgumentList.Add(game.Id);

        Process proc;
        try { proc = Process.Start(psi) ?? throw new InvalidOperationException("no process"); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return "Cannot start the launcher: " + ex.Message; }

        var run = new GameRun
        {
            GameId = game.Id,
            Name = game.Name,
            ExePath = game.ExecutablePath,
            IsX64 = ProcessTools.IsX64Image(game.ExecutablePath),
            Launcher = proc,
        };
        lock (_gate) _runs[game.Id] = run;

        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) =>
        {
            int code;
            try { code = proc.ExitCode; } catch { code = -1; }
            lock (_gate) _runs.Remove(game.Id);
            RunEnded?.Invoke(run, code);
        };
        _ = Task.Run(() => WatchChild(run));
        return null;
    }

    private void WatchChild(GameRun run)
    {
        if (!run.IsX64) return;
        var deadline = DateTime.UtcNow.AddMinutes(2);
        try
        {
            while (DateTime.UtcNow < deadline && !run.Launcher.HasExited)
            {
                foreach (var pid in ProcessTools.ChildrenOf(run.Launcher.Id))
                {
                    if (!string.Equals(ProcessTools.ImagePath(pid), run.ExePath, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        run.GameStartTicks = p.StartTime.Ticks;
                    }
                    catch { continue; }
                    run.GamePid = pid;
                    RunChanged?.Invoke();
                    return;
                }
                Thread.Sleep(400);
            }
        }
        catch { /* the launcher exited meanwhile */ }
    }

    /// <summary>Why STOP is unavailable for this game, or null when it can be used.</summary>
    public static string? StopUnavailableReason(GameRun run)
    {
        if (!run.IsX64) return "STOP is not available for 32-bit games yet (needs launcher --report-pid)";
        if (run.GamePid == 0) return "Waiting for the game process";
        return null;
    }

    /// <summary>STOP: CloseMainWindow, 1.5 s, Kill; by the pid found as the launcher's child, never by name.</summary>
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
    /// <summary>True when the PE header of the exe says x64 (machine 0x8664).</summary>
    public static bool IsX64Image(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);
            if (br.ReadUInt16() != 0x5A4D) return false;
            fs.Position = 0x3C;
            var pe = br.ReadInt32();
            fs.Position = pe;
            if (br.ReadUInt32() != 0x00004550) return false;
            return br.ReadUInt16() == 0x8664;
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public int dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref ProcessEntry32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref ProcessEntry32 e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, char[] buf, ref int size);

    public static List<int> ChildrenOf(int parentPid)
    {
        var result = new List<int>();
        var snap = CreateToolhelp32Snapshot(0x2, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return result;
        try
        {
            var e = new ProcessEntry32 { dwSize = Marshal.SizeOf<ProcessEntry32>() };
            for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                if (e.th32ParentProcessID == parentPid) result.Add(e.th32ProcessID);
        }
        finally { CloseHandle(snap); }
        return result;
    }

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
