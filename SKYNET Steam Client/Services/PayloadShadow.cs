using System.Security.Cryptography;

namespace SKYNET.Client.Services;

/// <summary>
/// Per-build shadow copy of an injectable payload under %TEMP%, keyed by the payload's SHA-256, so a rebuilt launcher can refresh its
/// bundled DLL while a launched game still holds the old copy. Used for the emulator payload and for SKYNET.Hook.dll (+ EasyHook.dll).
/// </summary>
internal static class PayloadShadow
{
    private const int PreviousPayloadShadowsToKeep = 3;

    public static string Prepare(string shadowRelativeRoot, string payload, params string[] siblingFiles)
    {
        var payloadBytes = File.ReadAllBytes(payload);
        var hash = ComputePayloadHash(payloadBytes);
        var shadowRoot = Path.Combine(Path.GetTempPath(), shadowRelativeRoot);
        var shadowDir = Path.Combine(shadowRoot, hash);
        var payloadFileName = Path.GetFileName(payload);
        var shadowPath = Path.Combine(shadowDir, payloadFileName);

        Directory.CreateDirectory(shadowDir);
        bool shadowMatches = false;
        try
        {
            shadowMatches = File.Exists(shadowPath) &&
                File.ReadAllBytes(shadowPath).SequenceEqual(payloadBytes);
        }
        catch
        {
            // A missing, unreadable, or partially replaced shadow must be rebuilt
            // from the payload shipped next to this launcher.
        }

        if (!shadowMatches)
        {
            File.WriteAllBytes(shadowPath, payloadBytes);
        }

        // Files the payload needs beside it (the hook payload's EasyHook.dll); refreshed when different.
        foreach (var sibling in siblingFiles)
        {
            try
            {
                var target = Path.Combine(shadowDir, Path.GetFileName(sibling));
                var bytes = File.ReadAllBytes(sibling);
                if (!File.Exists(target) || !File.ReadAllBytes(target).SequenceEqual(bytes))
                    File.WriteAllBytes(target, bytes);
            }
            catch { }
        }

        try
        {
            Directory.SetLastWriteTimeUtc(shadowDir, DateTime.UtcNow);
        }
        catch
        {
        }

        CleanupPayloadShadows(shadowRoot, hash, payloadFileName);
        return shadowPath;
    }

    private static string ComputePayloadHash(byte[] payloadBytes)
    {
        using var sha256 = SHA256.Create();
        var hashBytes = sha256.ComputeHash(payloadBytes);
        return BitConverter.ToString(hashBytes).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static void CleanupPayloadShadows(string shadowRoot, string activeHash, string payloadFileName)
    {
        try
        {
            if (!Directory.Exists(shadowRoot))
            {
                return;
            }

            var shadows = Directory.GetDirectories(shadowRoot)
                .Where(directory => File.Exists(Path.Combine(directory, payloadFileName)))
                .OrderByDescending(directory =>
                    string.Equals(Path.GetFileName(directory), activeHash, StringComparison.OrdinalIgnoreCase)
                        ? DateTime.MaxValue
                        : Directory.GetLastWriteTimeUtc(directory))
                .ToArray();

            foreach (var directory in shadows.Skip(PreviousPayloadShadowsToKeep + 1))
            {
                TryDeleteShadow(directory);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteShadow(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
        }
    }
}
