// Only what the linked launcher sources (HookInjector, HiddenStart, LongPath, HookShadow, FileUnblocker) need from the rest of the launcher. Compiled into the driver only.
namespace SKYNET.Client
{
    internal static class App
    {
        internal static readonly object Gate = new object();
        internal static string? LogPath;
        /// <summary>The launcher's App.LogToFile writes launcher.log in the owner's config folder; the spike writes into its own file (never the real one).</summary>
        internal static void LogToFile(string msg)
        {
            lock (Gate)
            {
                try { if (LogPath != null) System.IO.File.AppendAllText(LogPath, System.DateTimeOffset.Now.ToString("HH:mm:ss.fff") + "  " + msg + System.Environment.NewLine); } catch { }
            }
        }
    }
}

// plan-A17 S4: the real GameEntry.cs/GameIniSettings.cs/CaptureModels.cs (GameCompatHint) are now linked
// (InjectSpike.Driver.csproj) -- RunObserver.cs needs the real GameEntry's .Ini/.ExeFolder/.Id, which this
// harness's old 3-field fake GameEntry never had, and LaunchOptions.Compat's GameCompatHint now binds to
// that same real type instead of a second, fake one of the same name (that would no longer compile).

namespace SKYNET.Client.Services
{
    // Mirrors the real HookArch (SKYNET Steam Client\Services\GameLauncher.cs); this
    // harness only ever exercises x64 targets, so X86 exists solely so options.Arch ==
    // HookArch.X86 compiles against the real, unmodified HookInjector.cs linked above.
    internal enum HookArch { X64, X86 }

    internal sealed class LaunchOptions
    {
        public string Role { get; set; } = "client";
        public string LogSuffix { get; set; } = "";
        public bool Hidden { get; set; }
        public HookArch Arch { get; set; } = HookArch.X64;
        public SKYNET.Client.Models.GameCompatHint? Compat { get; set; }
    }

    /// <summary>The launcher's IniWriter.SkynetDir is "&lt;game folder&gt;\SKYNET"; the spike redirects the hook's log folder into scratch so nothing is written beside a game.</summary>
    internal static class IniWriter
    {
        internal static string OutDir = "";
        internal static string SkynetDir(SKYNET.Client.Models.GameEntry game) => OutDir;
    }
}
