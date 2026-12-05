using System.Diagnostics;

namespace SKYNET.Client.Services.Updates;

internal sealed class ProcessEntry
{
    public ProcessEntry(string name, string? path) { Name = name; Path = path; }
    public string Name { get; }
    /// <summary>Full path of the main module; null when it cannot be read (another user, elevation).</summary>
    public string? Path { get; }
}

/// <summary>Is the game, or a dedicated server of it, running from this install? A process whose path cannot be read counts when it is named like the game.</summary>
internal static class GameBusyGuard
{
    private static readonly string[] GameNames = { "dota2", "dota2_dedicated", "dota2-dedicated" };

    public static Func<IReadOnlyList<ProcessEntry>> Real { get; } = () =>
    {
        var list = new List<ProcessEntry>();
        Process[] all;
        try { all = Process.GetProcesses(); } catch (Exception) { return list; }
        foreach (var p in all)
        {
            string? path = null;
            try { path = p.MainModule?.FileName; } catch (Exception) { }
            try { list.Add(new ProcessEntry(p.ProcessName, path)); } catch (Exception) { }
            p.Dispose();
        }
        return list;
    };

    /// <summary>The name of a process that keeps the install busy, or null.</summary>
    public static string? FindBusy(string root, IEnumerable<ProcessEntry> processes)
    {
        string normal;
        try { normal = Path.GetFullPath(root).TrimEnd('\\', '/') + "\\"; } catch (Exception) { return null; }
        foreach (var p in processes)
        {
            if (p.Path != null)
            {
                try
                {
                    if (Path.GetFullPath(p.Path).StartsWith(normal, StringComparison.OrdinalIgnoreCase)) return p.Name;
                }
                catch (Exception) { }
            }
            else if (Array.Exists(GameNames, n => string.Equals(n, p.Name, StringComparison.OrdinalIgnoreCase))) return p.Name;
        }
        return null;
    }
}
