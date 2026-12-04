using System.Collections.Concurrent;

namespace SKYNET_server.Services.Workshop;

/// <summary>Fixed rules of the hosted Workshop: one app, one kind, one hidden owner, one id range.</summary>
public static class WorkshopConstants
{
    /// <summary>The only app the Workshop hosting serves (Dota 2).</summary>
    public const uint AllowedApp = 570;

    public const string KindBotScript = "botscript";

    public const int VisibilityPublic = 0;
    public const int VisibilityPrivate = 2;

    /// <summary>Legacy range: content without a Steam id used to get <c>LocalIdBase + n</c> (now the alias range); rows already there stay served, and clients still cannot create or overwrite ids in it.</summary>
    public const ulong LocalIdBase = 90_000_000_000UL;
    public const ulong LocalIdSpan = 1_000_000_000UL;

    /// <summary>The game only resolves item ids below 2^31: a source id at or above this is hosted under a local alias in <c>AliasBase..AliasMax</c>.</summary>
    public const ulong AliasThreshold = 2_147_483_648UL;
    public const ulong AliasBase = 2_000_000_001UL;
    public const ulong AliasMax = 2_147_483_647UL;

    public static bool IsLocalId(ulong id) => id >= LocalIdBase && id < LocalIdBase + LocalIdSpan;

    /// <summary>The pseudo user that owns hosted items. It exists only so the owner persona resolves; it cannot log in and is hidden from social lists.</summary>
    public const uint PseudoOwnerAccountId = 570; // below the allocator range (1000+), so it never moves the account counter
    public const ulong PseudoOwnerSteamId = 76561197960265728UL + PseudoOwnerAccountId;
    public const string PseudoOwnerName = "SKYNET Workshop";

    public static string FormatId(ulong id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Ids an import is working on right now; a client PUT for one of them is refused.</summary>
public static class WorkshopImportGuard
{
    private static readonly ConcurrentDictionary<ulong, byte> Active = new();

    public static bool TryBegin(ulong id) => Active.TryAdd(id, 0);
    public static void End(ulong id) => Active.TryRemove(id, out _);
    public static bool IsImporting(ulong id) => Active.ContainsKey(id);
}

/// <summary>Import limits in one place; the defaults can be overridden from the "Workshop:Limits" configuration section.</summary>
public sealed class WorkshopLimits
{
    public int MaxEntries { get; init; } = 5000;
    public long MaxFileBytes { get; init; } = 64L * 1024 * 1024;
    public long MaxTotalBytes { get; init; } = 256L * 1024 * 1024;
    public double MaxEntryRatio { get; init; } = 100;
    public double MaxGlobalRatio { get; init; } = 50;
    /// <summary>Ratio rules only apply once this many inflated bytes were produced (tiny files compress absurdly well).</summary>
    public long RatioMinBytes { get; init; } = 1024 * 1024;
    /// <summary>Relative path limit (characters). The hook adds its install prefix and must stay below MAX_PATH.</summary>
    public int MaxRelativePath { get; init; } = 150;
    public long MaxPreviewBytes { get; init; } = 2L * 1024 * 1024;

    public static WorkshopLimits Default { get; } = new();

    public static WorkshopLimits FromConfiguration(IConfiguration? configuration)
    {
        var section = configuration?.GetSection("Workshop:Limits");
        if (section == null || !section.Exists())
        {
            return Default;
        }

        var d = Default;
        return new WorkshopLimits
        {
            MaxEntries = Math.Clamp(section.GetValue("MaxEntries", d.MaxEntries), 1, 100_000),
            MaxFileBytes = Math.Clamp(section.GetValue("MaxFileBytes", d.MaxFileBytes), 1, 1L << 32),
            MaxTotalBytes = Math.Clamp(section.GetValue("MaxTotalBytes", d.MaxTotalBytes), 1, 1L << 33),
            MaxEntryRatio = Math.Clamp(section.GetValue("MaxEntryRatio", d.MaxEntryRatio), 1, 10_000),
            MaxGlobalRatio = Math.Clamp(section.GetValue("MaxGlobalRatio", d.MaxGlobalRatio), 1, 10_000),
            // The relative path limit may be lowered, never raised past the default (MAX_PATH on the hook side).
            MaxRelativePath = Math.Clamp(section.GetValue("MaxRelativePath", d.MaxRelativePath), 20, d.MaxRelativePath),
        };
    }
}

/// <summary>A validation or policy refusal during import; the message is safe to show to the admin.</summary>
public sealed class WorkshopImportException : Exception
{
    public WorkshopImportException(string message) : base(message) { }
}

/// <summary>Bits of <c>WorkshopItemRecord.MetaLocks</c>: a set bit means the admin edited that field and imports/fetches leave it alone.</summary>
public static class WorkshopMetaLocks
{
    public const int Title = 1;
    public const int Description = 2;
    public const int Preview = 4;
}
