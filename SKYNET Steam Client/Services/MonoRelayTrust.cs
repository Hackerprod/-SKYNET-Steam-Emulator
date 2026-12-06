using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;

namespace SKYNET.Client.Services;

/// <summary>
/// Lets a Mono game (Unity on Mono) trust the server's relay CA for one run. Mono validates TLS against its own certificate store, which is a folder of .cer files per Windows user
/// (%APPDATA%\.mono\certs\Trust), not the Windows store, so the relay's certificates are refused without a file there. The launcher writes the CA (certificate only) under a name of its own
/// (skynet-relay-&lt;launcher pid&gt;-&lt;thumbprint&gt;.cer) right before the game starts and deletes it when the game process ends; a file left by a launcher that no longer runs is swept at the next launch.
/// Nothing machine-wide is touched and nothing stays after the run.
/// </summary>
internal static class MonoRelayTrust
{
    private static readonly int Self = Process.GetCurrentProcess().Id;
    private const string Prefix = "skynet-relay-";

    public static string StoreFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".mono", "certs", "Trust");

    /// <summary>One placed file; released when the game ends (the file goes when its last holder releases it).</summary>
    public sealed class Hold
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, int> Holders = new(StringComparer.OrdinalIgnoreCase);
        private bool _released;
        public string Path { get; }
        internal Hold(string path) { Path = path; }
        internal static void Add(string path) { lock (Gate) { Holders.TryGetValue(path, out var n); Holders[path] = n + 1; } }

        public void Release()
        {
            lock (Gate)
            {
                if (_released) return;
                _released = true;
                Holders.TryGetValue(Path, out var n); n--;
                if (n > 0) { Holders[Path] = n; return; }
                Holders.Remove(Path);
                try { File.Delete(Path); } catch { }
            }
        }
    }

    /// <summary>True when the game folder looks like a Unity Mono game (a Mono runtime folder or DLL next to the exe or in its *_Data folder).</summary>
    public static bool UsesMono(string? exeFolder)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(exeFolder) || !Directory.Exists(exeFolder)) return false;
            if (Directory.Exists(Path.Combine(exeFolder, "MonoBleedingEdge")) || File.Exists(Path.Combine(exeFolder, "mono.dll"))) return true;
            foreach (var d in Directory.GetDirectories(exeFolder, "*_Data"))
                if (Directory.Exists(Path.Combine(d, "Mono")) || Directory.Exists(Path.Combine(d, "MonoBleedingEdge"))) return true;
        }
        catch { }
        return false;
    }

    /// <summary>Writes the CA for this run; null when the certificate is not the expected one. Sweeps the files of launchers that are gone.</summary>
    public static Hold? Place(byte[] der, string expectedThumbprint)
    {
        using var cert = new X509Certificate2(der);
        if (!string.Equals(cert.Thumbprint, expectedThumbprint, StringComparison.OrdinalIgnoreCase)) return null;
        Directory.CreateDirectory(StoreFolder);
        Sweep();
        var path = Path.Combine(StoreFolder, Prefix + Self + "-" + cert.Thumbprint!.ToLowerInvariant() + ".cer");
        File.WriteAllBytes(path, der);
        Hold.Add(path);
        return new Hold(path);
    }

    private static void Sweep()
    {
        try
        {
            foreach (var f in Directory.GetFiles(StoreFolder, Prefix + "*.cer"))
            {
                var parts = Path.GetFileNameWithoutExtension(f).Substring(Prefix.Length).Split('-');
                if (parts.Length < 2 || !int.TryParse(parts[0], out var pid) || pid == Self) continue;
                bool alive;
                try { using var p = Process.GetProcessById(pid); alive = !p.HasExited && p.ProcessName.StartsWith("SKYNET", StringComparison.OrdinalIgnoreCase); } catch { alive = false; }
                if (!alive) try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }
}
