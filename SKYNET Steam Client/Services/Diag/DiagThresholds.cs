namespace SKYNET.Client.Diag;

/// <summary>Every threshold of the problem diagnosis in one place. A check runs the same code with a smaller <see cref="Scaled"/> copy.</summary>
public sealed class DiagThresholds
{
    /// <summary>A window not responding for this long (detector hung / not-responding).</summary>
    public int HungMs = 10_000;
    /// <summary>`GC SendMessage` seen and no `GC Retrieve` within this long (receipt time).</summary>
    public int NoGcMs = 20_000;
    /// <summary>This many failed server calls within <see cref="NoServerWindowMs"/> give no-server.</summary>
    public int NoServerCount = 3;
    public int NoServerWindowMs = 30_000;
    /// <summary>No `session ok` this long after the first hook line of the run.</summary>
    public int SessionOkMs = 20_000;
    /// <summary>This many failed Workshop calls within <see cref="UgcWindowMs"/> give ugc-failure.</summary>
    public int UgcCount = 3;
    public int UgcWindowMs = 60_000;
    /// <summary>Stalled loading: CPU below <see cref="CpuIdlePercent"/> and no growth of any log for this long, process older than this.</summary>
    public int StalledMs = 60_000;
    /// <summary>The hook writes its own `shim stats:` line every minute: the log is called idle only after this longer silence.</summary>
    public int StalledLogIdleMs = 75_000;
    /// <summary>A hook STALL-GAP of at least this many ms that has not ended (STALL-END) counts as a stall.</summary>
    public int StallGapMs = 10_000;
    /// <summary>The hits file is rewritten every 2 s by a live hook; older than this while its process lives = hook-silent.</summary>
    public int HookSilentMs = 10_000;
    /// <summary>A root process that ends sooner than this without arming the hook is an early exit.</summary>
    public int EarlyExitMs = 15_000;
    /// <summary>After the root ended: no live process of the tree and no log growth for this long before the verdict is final.</summary>
    public int EarlyQuietMs = 5_000;
    public double CpuIdlePercent = 2.0;
    /// <summary>The CPU window of the hung / stalled gate.</summary>
    public int CpuWindowMs = 10_000;
    public int FastPollMs = 500;
    public int SlowPollMs = 2_000;
    /// <summary>After <see cref="SteadyAfterMs"/> of a run the poll interval is this long (a hang is still found within HungMs plus one interval).</summary>
    public int SteadyPollMs = 5_000;
    public int SteadyAfterMs = 60_000;
    /// <summary>The first this long the poll interval is <see cref="FastPollMs"/>.</summary>
    public int FastPhaseMs = 20_000;
    public int TreeSnapshotMs = 2_000;
    /// <summary>After the fast phase the process list (about 20 ms on a busy machine) is taken this rarely.</summary>
    public int SlowTreeSnapshotMs = 30_000;
    public int MaxReadBytesPerFile = 256 * 1024;
    /// <summary>A bundle is written when a verdict other than ok has lasted this long.</summary>
    public int BundleAfterMs = 10_000;
    public int MaxBundlesPerRun = 3;
    /// <summary>console.log is looked for once, this long after the start.</summary>
    public int ConsoleLookupMs = 30_000;
    /// <summary>Samples of CPU / working set kept for run.json (every <see cref="SampleEveryMs"/>).</summary>
    public int SampleEveryMs = 10_000;
    public int MaxSamples = 360;

    public static DiagThresholds Default => new();

    /// <summary>A copy with every time threshold multiplied by <paramref name="factor"/> (for a check that cannot wait minutes).</summary>
    public DiagThresholds Scaled(double factor)
    {
        int S(int v) => Math.Max(1, (int)(v * factor));
        return new DiagThresholds
        {
            HungMs = S(HungMs), NoGcMs = S(NoGcMs), NoServerCount = NoServerCount, NoServerWindowMs = S(NoServerWindowMs), SessionOkMs = S(SessionOkMs),
            UgcCount = UgcCount, UgcWindowMs = S(UgcWindowMs), StalledMs = S(StalledMs), StalledLogIdleMs = S(StalledLogIdleMs), StallGapMs = StallGapMs,
            HookSilentMs = S(HookSilentMs), EarlyExitMs = S(EarlyExitMs), EarlyQuietMs = S(EarlyQuietMs), CpuIdlePercent = CpuIdlePercent, CpuWindowMs = S(CpuWindowMs),
            FastPollMs = Math.Max(20, S(FastPollMs)), SlowPollMs = Math.Max(20, S(SlowPollMs)), SteadyPollMs = Math.Max(20, S(SteadyPollMs)), SteadyAfterMs = S(SteadyAfterMs), FastPhaseMs = S(FastPhaseMs), TreeSnapshotMs = Math.Max(20, S(TreeSnapshotMs)), SlowTreeSnapshotMs = Math.Max(20, S(SlowTreeSnapshotMs)),
            MaxReadBytesPerFile = MaxReadBytesPerFile, BundleAfterMs = S(BundleAfterMs), MaxBundlesPerRun = MaxBundlesPerRun, ConsoleLookupMs = S(ConsoleLookupMs),
            SampleEveryMs = Math.Max(20, S(SampleEveryMs)), MaxSamples = MaxSamples,
        };
    }
}
