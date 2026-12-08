using System.Globalization;
using SKYNET_server.Services.Updates;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services.Localization;

/// <summary>
/// The display copy of what the admin pages receive from services. The services keep returning, storing and logging their English text;
/// the admin pages show a copy whose display strings go through <see cref="UiText.Message"/> (the language of the request, the English
/// text when a sentence is unknown). Numbers, ids, codes and dates are copied as they are, so the data fields never change with the language.
/// </summary>
public static class AdminText
{
    /// <summary>The game update snapshot with its display texts translated (everything else is copied unchanged).</summary>
    public static GameUpdateSnapshot Localize(GameUpdateSnapshot s) => new()
    {
        AppId = s.AppId,
        Supported = s.Supported,
        Problem = UiText.Message(s.Problem),
        Running = s.Running,
        Phase = s.Phase,
        PhaseText = UiText.Message(s.PhaseText),
        Percent = s.Percent,
        BytesDone = s.BytesDone,
        BytesTotal = s.BytesTotal,
        DiskBytes = s.DiskBytes,
        SpeedBytesPerSecond = s.SpeedBytesPerSecond,
        ElapsedSeconds = s.ElapsedSeconds,
        CanCancel = s.CanCancel,
        CancelNote = UiText.Message(s.CancelNote),
        Verify = s.Verify,
        SteamManaged = s.SteamManaged,
        InstalledInner = s.InstalledInner,
        InstalledOuter = s.InstalledOuter,
        InstalledUsed = s.InstalledUsed,
        InstalledUsedSource = s.InstalledUsedSource,
        InstalledDiffer = s.InstalledDiffer,
        SteamInfVersion = s.SteamInfVersion,
        SteamInfDate = s.SteamInfDate,
        Latest = s.Latest,
        LatestAt = s.LatestAt,
        LastCheck = s.LastCheck,
        UpdateAvailable = s.UpdateAvailable,
        FreeBytes = s.FreeBytes,
        FloorBytes = s.FloorBytes,
        LastResultKind = s.LastResultKind,
        LastResultMessage = UiText.Message(s.LastResultMessage),
        LastResultAt = s.LastResultAt,
        LastUpdate = s.LastUpdate,
        Hint = UiText.Message(s.Hint),
        SteamCmdFound = s.SteamCmdFound,
        Warnings = s.Warnings.Select(UiText.Message).ToList()
    };

    /// <summary>The content index snapshot with its display texts translated.</summary>
    public static ContentSnapshot Localize(ContentSnapshot s) => new()
    {
        AppId = s.AppId,
        Supported = s.Supported,
        Problem = UiText.Message(s.Problem),
        State = s.State,
        Published = s.Published,
        ManifestId = s.ManifestId,
        BuildId = s.BuildId,
        ClientVersion = s.ClientVersion,
        VersionDate = s.VersionDate,
        TotalBytes = s.TotalBytes,
        FileCount = s.FileCount,
        LargestFileBytes = s.LargestFileBytes,
        IndexedUtc = s.IndexedUtc,
        IndexedAt = s.IndexedAt,
        DurationSeconds = s.DurationSeconds,
        Indexing = s.Indexing,
        Stage = s.Stage,
        FilesDone = s.FilesDone,
        FilesTotal = s.FilesTotal,
        BytesDone = s.BytesDone,
        BytesTotal = s.BytesTotal,
        ReusedBytes = s.ReusedBytes,
        ReadBytes = s.ReadBytes,
        CanCancel = s.CanCancel,
        GameOpen = s.GameOpen,
        UpdateRunning = s.UpdateRunning,
        Stale = s.Stale,
        OutOfDate = s.OutOfDate,
        InstalledBuildId = s.InstalledBuildId,
        InstalledClientVersion = s.InstalledClientVersion,
        LastIndexFailed = s.LastIndexFailed,
        Message = UiText.Message(s.Message),
        FreeBytes = s.FreeBytes
    };

    /// <summary>
    /// The sentence shown on a Workshop item row (the same facts as <see cref="WorkshopCompatibility.Describe"/>, in the language of the
    /// request). The build date is written by a fixed per-language format, never by the machine's culture.
    /// </summary>
    public static string Compatibility(uint itemUpdatedUnix, WorkshopDotaBuild? build)
    {
        if (itemUpdatedUnix == 0)
        {
            return string.Empty;
        }

        var updated = DateTimeOffset.FromUnixTimeSeconds(itemUpdatedUnix).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (build == null)
        {
            return UiText.T("Admin.Workshop.Compat.Unknown", updated);
        }

        var buildText = build.DateUtc.ToString(UiText.T("Admin.Workshop.Compat.BuildDate"), CultureInfo.InvariantCulture)
            + (build.ClientVersion > 0 ? UiText.T("Admin.Workshop.Compat.Client", build.ClientVersion) : string.Empty);
        var position = WorkshopCompatibility.Position(itemUpdatedUnix, build.DateUtc);
        var where = position == "before" ? UiText.T("Admin.Workshop.Compat.Before")
            : position == "after" ? UiText.T("Admin.Workshop.Compat.After")
            : UiText.T("Admin.Workshop.Compat.Around");
        return UiText.T("Admin.Workshop.Compat.Known", updated, buildText, where);
    }
}
