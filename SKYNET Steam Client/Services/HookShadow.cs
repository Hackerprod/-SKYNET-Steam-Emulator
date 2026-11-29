using System.Security.Cryptography;

namespace SKYNET.Client.Services;

/// <summary>
/// Per-build shadow copy of SKYNET.Hook.dll and EasyHook.dll under %TEMP%\SKYNETSteamClient\hook-shadow\&lt;sha256 of the hook&gt;,
/// so a rebuilt launcher can refresh its bundled DLLs while a launched game still holds the old copy.
/// </summary>
internal static class HookShadow
{
    private const int PreviousShadowsToKeep = 3;

    /// <summary>Copies the hook (and the files it needs beside it) to the shadow folder and returns the shadow path of the hook.</summary>
    public static string Prepare(string hookDll, string easyHookDll)
    {
        hookDll = LongPath.Normalize(hookDll);
        easyHookDll = LongPath.Normalize(easyHookDll);
        var hookBytes = File.ReadAllBytes(hookDll);
        var hash = Hash(hookBytes);
        var shadowRoot = Path.Combine(LongPath.NormalizeFolder(Path.GetTempPath()), "SKYNETSteamClient", "hook-shadow");
        var shadowDir = Path.Combine(shadowRoot, hash);
        var hookName = Path.GetFileName(hookDll);
        shadowDir = LongPath.NormalizeFolder(shadowDir);
        shadowRoot = Path.GetDirectoryName(shadowDir)!;

        CopyIfDifferent(hookDll, hookBytes, Path.Combine(shadowDir, hookName));
        CopyIfDifferent(easyHookDll, File.ReadAllBytes(easyHookDll), Path.Combine(shadowDir, Path.GetFileName(easyHookDll)));

        try { Directory.SetLastWriteTimeUtc(shadowDir, DateTime.UtcNow); } catch { }
        Cleanup(shadowRoot, hash, hookName);
        return Path.Combine(shadowDir, hookName);
    }

    private static void CopyIfDifferent(string source, byte[] bytes, string target)
    {
        try
        {
            if (File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(bytes)) return;
        }
        catch { }
        File.WriteAllBytes(target, bytes);
    }

    private static string Hash(byte[] bytes)
    {
        using var sha256 = SHA256.Create();
        return BitConverter.ToString(sha256.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static void Cleanup(string shadowRoot, string activeHash, string hookName)
    {
        try
        {
            var shadows = Directory.GetDirectories(shadowRoot)
                .Where(directory => File.Exists(Path.Combine(directory, hookName)))
                .OrderByDescending(directory =>
                    string.Equals(Path.GetFileName(directory), activeHash, StringComparison.OrdinalIgnoreCase)
                        ? DateTime.MaxValue
                        : Directory.GetLastWriteTimeUtc(directory))
                .ToArray();

            foreach (var directory in shadows.Skip(PreviousShadowsToKeep + 1))
            {
                try { Directory.Delete(directory, recursive: true); } catch { }
            }
        }
        catch { }
    }
}
