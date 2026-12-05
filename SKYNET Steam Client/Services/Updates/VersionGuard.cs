namespace SKYNET.Client.Services.Updates;

internal enum GuardVerdict { Proceed, AlreadyCurrent, LocalNewer, Unknown, Blocked }

internal sealed class GuardResult
{
    public GuardVerdict Verdict { get; set; }
    public string Message { get; set; } = "";
    public bool Proceed => Verdict == GuardVerdict.Proceed;
}

/// <summary>
/// Never installs an older or equal version. Pure: it takes what is known and decides. A same-version server whose build id is higher
/// than the recorded one (a hotfix build of the same ClientVersion) is an update; equal or unknown (zero) builds are not. The record of the last update only stands in for steam.inf when steam.inf cannot be read.
/// </summary>
internal static class VersionGuard
{
    public static GuardResult Evaluate(uint steamInfVersion, uint recordedVersion, ulong recordedBuild, uint serverVersion, ulong serverBuild)
    {
        if (serverVersion == 0)
            return new GuardResult { Verdict = GuardVerdict.Unknown, Message = "The server did not say which version it has." };

        var local = steamInfVersion != 0 ? steamInfVersion : recordedVersion;
        if (local == 0)
            return new GuardResult { Verdict = GuardVerdict.Unknown, Message = "The installed version cannot be determined (steam.inf is missing or unreadable), so nothing was changed." };

        if (local > serverVersion || (recordedBuild != 0 && serverBuild != 0 && recordedBuild > serverBuild))
            return new GuardResult { Verdict = GuardVerdict.LocalNewer, Message = "Your install (" + local + ") is newer than the server's (" + serverVersion + "). SKYNET does not install older versions." };

        if (local == serverVersion && recordedBuild != 0 && serverBuild != 0 && recordedBuild < serverBuild)
            return new GuardResult { Verdict = GuardVerdict.Proceed };

        if (local == serverVersion)
            return new GuardResult { Verdict = GuardVerdict.AlreadyCurrent, Message = "You already have the server's version (" + serverVersion + ")." };

        return new GuardResult { Verdict = GuardVerdict.Proceed };
    }
}
