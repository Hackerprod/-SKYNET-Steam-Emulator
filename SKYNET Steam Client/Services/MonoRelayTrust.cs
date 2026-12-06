using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;

namespace SKYNET.Client.Services;

/// <summary>
/// Lets a Mono game (Unity on Mono) trust the relay CA of the server the user configured, for one run. Mono validates TLS against its own certificate store, which is a folder of .cer files per
/// Windows user (%APPDATA%\.mono\certs\Trust), not the Windows store, so the relay's certificates are refused without a file there. The launcher writes the CA (the public certificate
/// only, re-exported from the parsed certificate) under a name of its own (skynet-relay-&lt;launcher pid&gt;-&lt;launcher start time&gt;-&lt;thumbprint&gt;.cer) right before the game starts and deletes it when the
/// game ends, when the launcher exits (or crashes through its handlers) and at the next launcher start (files whose launcher no longer runs: same pid AND same start time must be alive to keep one).
/// The certificate comes only from the server URL of the launcher's own settings (never from a name given by a game or a module) and the launcher.log says when it is placed and removed.
/// Nothing machine-wide is touched.
/// </summary>
internal static class MonoRelayTrust
{
    private static readonly int Self = Process.GetCurrentProcess().Id;
    private static readonly long SelfStart = StartOf(Process.GetCurrentProcess());
    private const string Prefix = "skynet-relay-";
    private static readonly object Gate = new object();
    private static readonly Dictionary<string, int> Holders = new(StringComparer.OrdinalIgnoreCase);

    public static string StoreFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".mono", "certs", "Trust");

    private static long StartOf(Process p) { try { return p.StartTime.ToFileTimeUtc(); } catch { return 0; } }

    /// <summary>One placed file; released when the game ends (the file goes when its last holder releases it).</summary>
    public sealed class Hold
    {
        private bool _released;
        public string Path { get; }
        internal Hold(string path) { Path = path; }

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

    /// <summary>Deletes every file this launcher placed and still holds (launcher exit, crash handlers).</summary>
    public static void ReleaseAll()
    {
        lock (Gate)
        {
            foreach (var path in Holders.Keys.ToList()) try { File.Delete(path); } catch { }
            Holders.Clear();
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

    /// <summary>
    /// Writes the CA for this run; null when the bytes are not exactly one X509 certificate without a private key, or it is not the expected one. Only the public certificate
    /// (RawData of the parsed certificate) reaches the file.
    /// </summary>
    public static Hold? Place(byte[] der, string expectedThumbprint)
    {
        X509Certificate2 cert;
        try
        {
            if (X509Certificate2.GetCertContentType(der) != X509ContentType.Cert) return null;   // a PFX, a chain, a serialized store or anything else is refused
            cert = new X509Certificate2(der);
        }
        catch { return null; }   // not a certificate at all
        using var _ = cert;
        if (cert.HasPrivateKey || !string.Equals(cert.Thumbprint, expectedThumbprint, StringComparison.OrdinalIgnoreCase)) return null;
        Directory.CreateDirectory(StoreFolder);
        Sweep();
        var path = Path.Combine(StoreFolder, Prefix + Self + "-" + SelfStart + "-" + cert.Thumbprint!.ToLowerInvariant() + ".cer");
        File.WriteAllBytes(path, cert.RawData);
        lock (Gate) { Holders.TryGetValue(path, out var n); Holders[path] = n + 1; }
        return new Hold(path);
    }

    /// <summary>Deletes the files of launchers that are gone (call at launcher start and before placing one). A file of another name, or one a living launcher owns, stays.</summary>
    public static int Sweep()
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(StoreFolder)) return 0;
            foreach (var f in Directory.GetFiles(StoreFolder, Prefix + "*.cer"))
            {
                if (OwnerAlive(Path.GetFileNameWithoutExtension(f).Substring(Prefix.Length))) continue;
                try { File.Delete(f); removed++; } catch { }
            }
        }
        catch { }
        return removed;
    }

    /// <summary>"pid-startTime-thumbprint": alive only when that process exists with exactly that start time and is a SKYNET launcher; anything unparsable is stale.</summary>
    private static bool OwnerAlive(string name)
    {
        var parts = name.Split('-');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var pid) || !long.TryParse(parts[1], out var start)) return false;
        if (pid == Self) return start == SelfStart && Holds(name);
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && StartOf(p) == start && p.ProcessName.StartsWith("SKYNET", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool Holds(string name)
    {
        lock (Gate) return Holders.Keys.Any(k => Path.GetFileNameWithoutExtension(k).EndsWith(name, StringComparison.OrdinalIgnoreCase));
    }
}
