namespace SKYNET.Client.Services.Updates;

internal enum GuardVerdict { Proceed, AlreadyCurrent, LocalNewer, Unknown, Blocked }

internal sealed class GuardResult
{
    public GuardVerdict Verdict { get; set; }
    /// <summary>English text of the verdict (logs, self-checks). The window shows the keyed text in its language (<see cref="MessageKey"/>).</summary>
    public string Message { get; set; } = "";
    public string MessageKey { get; set; } = "";
    public object[] MessageArgs { get; set; } = Array.Empty<object>();
    public bool Proceed => Verdict == GuardVerdict.Proceed;
}

/// <summary>
/// Never installs an older or equal version. Pure: it takes what is known and decides. A same-version server whose build id is higher
/// than the recorded one (a hotfix build of the same ClientVersion) is an update; equal or unknown (zero) builds are not. The record of the last update only stands in for steam.inf when steam.inf cannot be read.
/// </summary>
internal static class VersionGuard
{
    /// <summary>A result whose message is a key: <see cref="GuardResult.Message"/> is its English text.</summary>
    public static GuardResult Coded(GuardVerdict verdict, string key, params object[] args)
        => new GuardResult { Verdict = verdict, Message = Loc.EnglishText(key, args), MessageKey = key, MessageArgs = args };

    public static GuardResult Evaluate(uint steamInfVersion, uint recordedVersion, ulong recordedBuild, uint serverVersion, ulong serverBuild)
    {
        if (serverVersion == 0)
            return Coded(GuardVerdict.Unknown, "Guard.NoVersion");

        var local = steamInfVersion != 0 ? steamInfVersion : recordedVersion;
        if (local == 0)
            return Coded(GuardVerdict.Unknown, "Guard.NoLocal");

        if (local > serverVersion || (recordedBuild != 0 && serverBuild != 0 && recordedBuild > serverBuild))
            return Coded(GuardVerdict.LocalNewer, "Guard.LocalNewer", local, serverVersion);

        if (local == serverVersion && recordedBuild != 0 && serverBuild != 0 && recordedBuild < serverBuild)
            return new GuardResult { Verdict = GuardVerdict.Proceed };

        if (local == serverVersion)
            return Coded(GuardVerdict.AlreadyCurrent, "Guard.Current", serverVersion);

        return new GuardResult { Verdict = GuardVerdict.Proceed };
    }
}
