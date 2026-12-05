using System.Diagnostics;

namespace SKYNET.Client.Services.Updates;

internal enum SteamCloseResult { Closed, NotRunning, Cancelled, TimedOut, CannotAsk }

internal sealed class SteamCloseOutcome
{
    public SteamCloseResult Result { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>What is running of Steam: the client itself (steam.exe), only its helpers (steamwebhelper.exe, which outlive it for a few seconds), nothing, or unknown.</summary>
internal enum SteamPresence { None, Client, HelpersOnly, Unknown }

/// <summary>Everything the close step touches, so the self-check runs it with fakes and never reaches a real Steam.</summary>
internal sealed class SteamCloseDeps
{
    public Func<SteamPresence> Probe { get; set; } = SteamCloser.RealProbe;
    /// <summary>Full path of steam.exe to ask; null when it cannot be found.</summary>
    public Func<string?> SteamExe { get; set; } = SteamCloser.RealSteamExe;
    /// <summary>Starts "steam.exe -shutdown" and returns at once.</summary>
    public Action<string> Shutdown { get; set; } = SteamCloser.RealShutdown;
    public Func<int, CancellationToken, Task> Delay { get; set; } = (ms, ct) => Task.Delay(ms, ct);
    public int TimeoutMs { get; set; } = 60000;
    public int PollMs { get; set; } = 500;
}

/// <summary>
/// Closes Steam the way its own menu does (steam.exe -shutdown), only when the user pressed UPDATE on a Steam install and confirmed. It asks once, waits
/// for steam.exe and steamwebhelper.exe to be gone on two polls in a row, never ends a process and never starts Steam again.
/// </summary>
internal static class SteamCloser
{
    public const int TimeoutSeconds = 60;

    /// <summary>The confirmation is needed only for a Steam install while Steam runs; any other install never involves Steam.</summary>
    public static bool NeedsClose(bool managedBySteam, bool steamRunning) => managedBySteam && steamRunning;

    public static async Task<SteamCloseOutcome> CloseAsync(SteamCloseDeps d, CancellationToken ct, Action<int>? progress)
    {
        var asked = false;
        try
        {
            var first = d.Probe();
            if (first == SteamPresence.None) return Out(SteamCloseResult.NotRunning, "");
            if (first == SteamPresence.Unknown) return Out(SteamCloseResult.CannotAsk, CannotAskText);
            if (first == SteamPresence.Client)
            {
                string? exe = null;
                try { exe = d.SteamExe(); } catch (Exception) { }
                if (exe == null || !string.Equals(Path.GetFileName(exe), "steam.exe", StringComparison.OrdinalIgnoreCase)) return Out(SteamCloseResult.CannotAsk, CannotAskText);
                ct.ThrowIfCancellationRequested();
                try { d.Shutdown(exe); asked = true; }
                catch (Exception) { return Out(SteamCloseResult.CannotAsk, CannotAskText); }
            }
            // only helpers left: nothing is sent (steam.exe -shutdown would start Steam's own window), just wait for them

            var clean = 0;
            var elapsed = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                clean = d.Probe() == SteamPresence.None ? clean + 1 : 0;
                if (clean >= 2) return Out(SteamCloseResult.Closed, "");
                if (elapsed >= d.TimeoutMs) return Out(SteamCloseResult.TimedOut, TimedOutText(d.TimeoutMs / 1000, asked));
                try { progress?.Invoke(elapsed / 1000); } catch (Exception) { } // only a display
                await d.Delay(d.PollMs, ct).ConfigureAwait(false);
                elapsed += d.PollMs;
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            return Out(SteamCloseResult.CannotAsk, "Closing Steam failed (" + ex.Message + "). " + (asked ? "The request to close it was already sent, so Steam may still be closing: wait for it, then press UPDATE again. " : "Close Steam yourself and press UPDATE again. ") + "No game file was changed.");
        }
        catch (OperationCanceledException)
        {
            return Out(SteamCloseResult.Cancelled, "Closing Steam was cancelled. " + (asked ? "The request to close it was already sent, so Steam may still be closing: wait for it, then press UPDATE again. " : "") + "No game file was changed.");
        }
    }

    private static SteamCloseOutcome Out(SteamCloseResult r, string m) => new SteamCloseOutcome { Result = r, Message = m };

    private const string CannotAskText = "SKYNET could not ask Steam to close (steam.exe was not found or could not be started, or Steam cannot be seen from here, for example when it runs as administrator or in another Windows session). Close Steam yourself and press UPDATE again. No game file was changed.";

    internal static string TimedOutText(int seconds, bool asked) =>
        "Steam did not close in " + seconds + " seconds. " + (asked ? "The request to close it was sent and Steam may still be closing (it can be waiting for a prompt or for downloads to pause): wait for it, or close it yourself. " : "Close it yourself. ")
        + "SKYNET never forces Steam to close. Then press UPDATE again. No game file was changed.";

    // ---- the real thing (never used by the self-check) ----

    internal static SteamPresence RealProbe()
    {
        try
        {
            var client = Any("steam");
            if (client) return SteamPresence.Client;
            return Any("steamwebhelper") ? SteamPresence.HelpersOnly : SteamPresence.None;
        }
        catch (Exception) { return SteamPresence.Unknown; }
    }

    private static bool Any(string name)
    {
        var list = Process.GetProcessesByName(name);
        var any = list.Length > 0;
        foreach (var p in list) p.Dispose();
        return any;
    }

    /// <summary>The steam.exe that is running (the install and elevation it talks to), else the one of the registered install.</summary>
    internal static string? RealSteamExe()
    {
        var paths = new List<string?>();
        var list = Process.GetProcessesByName("steam");
        try
        {
            foreach (var p in list)
            {
                string? path = null;
                try { path = p.MainModule?.FileName; } catch (Exception) { }
                paths.Add(path);
            }
        }
        finally { foreach (var p in list) p.Dispose(); }
        return PickSteamExe(paths, File.Exists);
    }

    /// <summary>The steam.exe to ask: one that runs and whose path could be read. A Steam whose path cannot be read (elevated, another session) cannot be reached by a plain -shutdown, so nothing is started for it.</summary>
    internal static string? PickSteamExe(IEnumerable<string?> runningPaths, Func<string, bool> exists)
    {
        foreach (var path in runningPaths)
            if (path != null && string.Equals(Path.GetFileName(path), "steam.exe", StringComparison.OrdinalIgnoreCase) && exists(path)) return path;
        return null;
    }

    internal static void RealShutdown(string steamExe)
    {
        var psi = new ProcessStartInfo { FileName = steamExe, Arguments = "-shutdown", UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(steamExe) ?? "" };
        using var p = Process.Start(psi);
    }
}
