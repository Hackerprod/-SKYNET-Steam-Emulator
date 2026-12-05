using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;

namespace SKYNET_server.Services.Workshop;

public sealed record WorkshopProcessRequest(
    string ExePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    TimeSpan Timeout,
    Func<bool>? ShouldAbort,
    Action<string>? OnLine = null,
    Func<bool>? InProtectedPhase = null,
    TimeSpan ProtectedGrace = default);

public sealed record WorkshopProcessResult(int? ExitCode, bool TimedOut, bool Aborted, string OutputTail);

/// <summary>Runs one process; a seam so the self-check can use a fake steamcmd.</summary>
public interface IWorkshopProcessRunner
{
    WorkshopProcessResult Run(WorkshopProcessRequest request);
}

/// <summary>
/// Real runner: no shell, ArgumentList only, whole-tree kill on timeout/abort, capped and filtered output. Opt-in extras (the Workshop
/// uses none): <c>OnLine</c> receives every raw output line (the caller must not log it), and a timeout that falls while
/// <c>InProtectedPhase</c> is true waits up to <c>ProtectedGrace</c> more before the kill.
/// </summary>
public sealed class WorkshopProcessRunner : IWorkshopProcessRunner
{
    private const int TailBytes = 4096;

    public WorkshopProcessResult Run(WorkshopProcessRequest request)
    {
        var info = new ProcessStartInfo(request.ExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = request.WorkingDirectory
        };
        foreach (var argument in request.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        var tail = new SteamCmdOutputTail(TailBytes);
        using var process = new Process { StartInfo = info };
        var onLine = request.OnLine;
        void Receive(string? line)
        {
            tail.Add(line);
            if (onLine != null && line != null)
            {
                try { onLine(line); } catch { /* a faulty sink never stops the process */ }
            }
        }

        process.OutputDataReceived += (_, e) => Receive(e.Data);
        process.ErrorDataReceived += (_, e) => Receive(e.Data);
        process.Start();
        try { process.StandardInput.Close(); } catch { /* process may already be gone */ }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var stopwatch = Stopwatch.StartNew();
        var timedOut = false;
        var aborted = false;
        while (!process.WaitForExit(250))
        {
            if (stopwatch.Elapsed >= request.Timeout)
            {
                var protectedNow = request.InProtectedPhase != null && stopwatch.Elapsed < request.Timeout + request.ProtectedGrace && request.InProtectedPhase();
                timedOut = !protectedNow;
            }
            else if (request.ShouldAbort != null && request.ShouldAbort())
            {
                aborted = true;
            }

            if (timedOut || aborted)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
                process.WaitForExit(5000);
                break;
            }
        }

        // Flush the async readers.
        try { process.WaitForExit(2000); } catch { /* ignore */ }
        int? exit = null;
        try { if (process.HasExited) exit = process.ExitCode; } catch { /* ignore */ }
        return new WorkshopProcessResult(exit, timedOut, aborted, tail.ToString());
    }
}

/// <summary>Keeps a capped tail of the output and drops every line that could carry a credential.</summary>
public sealed class SteamCmdOutputTail
{
    private static readonly Regex Sensitive = new("password|guard|two-factor|steamguard|ticket", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly int _max;
    private readonly StringBuilder _builder = new();
    private readonly object _lock = new();

    public SteamCmdOutputTail(int maxBytes) => _max = maxBytes;

    public void Add(string? line)
    {
        if (string.IsNullOrEmpty(line) || Sensitive.IsMatch(line))
        {
            return;
        }

        lock (_lock)
        {
            _builder.Append(line.Length > 300 ? line[..300] : line).Append('\n');
            if (_builder.Length > _max)
            {
                _builder.Remove(0, _builder.Length - _max);
            }
        }
    }

    public override string ToString()
    {
        lock (_lock)
        {
            return _builder.ToString();
        }
    }
}

public sealed class SteamCmdOptions
{
    public string ExePath { get; init; } = SteamCmdLocator.LegacyDevDefault;
    /// <summary>When set, the single resolver decides the path on every call (<see cref="ExePath"/> is then only the fallback of a build without one).</summary>
    public SteamCmdLocator? Locator { get; init; }

    public string EffectivePath => Locator?.PathOrManaged ?? ExePath;

    /// <summary>True when steamcmd is usable; with a resolver, a missing one also starts its preparation.</summary>
    public bool IsUsable => Locator != null ? Locator.EnsureOrKick().Found : Path.IsPathFullyQualified(ExePath) && File.Exists(ExePath);

    public string MissingText => Locator?.MissingMessage() ?? "steamcmd was not found at the configured path.";
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
    public long MaxJobBytes { get; init; } = 256L * 1024 * 1024;

    public static SteamCmdOptions FromConfiguration(IConfiguration? configuration, SteamCmdLocator? locator = null)
    {
        var d = new SteamCmdOptions();
        var path = configuration?.GetValue<string>("Workshop:SteamCmdPath");
        return new SteamCmdOptions
        {
            ExePath = string.IsNullOrWhiteSpace(path) ? d.ExePath : path.Trim(),
            Locator = locator,
            Timeout = TimeSpan.FromSeconds(Math.Clamp(configuration?.GetValue("Workshop:SteamCmdTimeoutSeconds", 600) ?? 600, 5, 3600)),
            MaxJobBytes = WorkshopLimits.FromConfiguration(configuration).MaxTotalBytes
        };
    }
}

/// <summary>
/// The one-steamcmd-at-a-time gate. One instance is shared by the Workshop service and the game update job, so two steamcmd
/// processes never run at once against the same steamcmd folder.
/// </summary>
public sealed class SteamCmdGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>True when the caller now owns the gate (and must call <see cref="Exit"/>); never blocks.</summary>
    public bool TryEnter() => _gate.Wait(0);

    public void Exit() => _gate.Release();

    public bool IsBusy => _gate.CurrentCount == 0;
}

public enum SteamCmdOutcome { Imported, NotAllowed, InvalidId, Busy, NotConfigured, Failed, TimedOut, TooLarge, DiskSpace, Rejected, Conflict }

public sealed class SteamCmdFetchResult
{
    public SteamCmdOutcome Outcome { get; init; }
    public string Message { get; init; } = string.Empty;
    public ulong PublishedFileId { get; init; }
    public WorkshopImportResult? Import { get; init; }
    public bool Success => Outcome == SteamCmdOutcome.Imported;
}

/// <summary>
/// Admin-triggered acquisition of one public Workshop item (app 570) through steamcmd. The id is numeric, the arguments
/// are fixed, there is one job at a time in a private GUID folder, and success means "the expected folder holds a file",
/// never the exit code. The result goes through the same import validator as a local folder.
/// </summary>
public sealed class SteamCmdService
{
    private readonly WorkshopImportService _import;
    private readonly SteamCmdOptions _options;
    private readonly IWorkshopProcessRunner _runner;
    private readonly ILogger _logger;
    private readonly SteamCmdGate _gate;

    public SteamCmdService(WorkshopImportService import, SteamCmdOptions options, IWorkshopProcessRunner? runner = null, ILogger? logger = null, SteamCmdGate? gate = null)
    {
        _gate = gate ?? new SteamCmdGate();
        _import = import;
        _options = options;
        _runner = runner ?? new WorkshopProcessRunner();
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Digits only, 1..20 characters, a non-zero id that fits a signed 64-bit integer (Steam file ids do); returned re-formatted.</summary>
    public static bool TryParseItemId(string? text, out ulong id)
    {
        id = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 20)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return ulong.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out id) && id != 0 && id <= long.MaxValue;
    }

    /// <summary>The complete, fixed argument list. Only the job folder and the validated id vary.</summary>
    public static IReadOnlyList<string> BuildArguments(string jobDirectory, ulong itemId) => new[]
    {
        "+force_install_dir", jobDirectory,
        "+login", "anonymous",
        "+workshop_download_item", WorkshopConstants.AllowedApp.ToString(System.Globalization.CultureInfo.InvariantCulture), WorkshopConstants.FormatId(itemId),
        "+quit"
    };

    public static string ExpectedContentDirectory(string jobDirectory, ulong itemId) =>
        Path.Combine(jobDirectory, "steamapps", "workshop", "content", "570", WorkshopConstants.FormatId(itemId));

    /// <summary>True when the configured steamcmd path is fully qualified and the file exists.</summary>
    public bool IsConfigured => _options.IsUsable;

    /// <summary>The English text for a missing steamcmd (names the folder to use).</summary>
    public string MissingText => _options.MissingText;

    /// <summary>What the admin sees when a fetch is refused for lack of steamcmd.</summary>
    public string NotConfiguredText => _options.Locator == null ? "steamcmd is not configured: steamcmd was not found at the configured path." : _options.MissingText;

    public SteamCmdFetchResult Fetch(bool isAdmin, uint appId, string itemIdText, WorkshopImportRequest metadata, CancellationToken cancel = default)
    {
        if (!isAdmin)
        {
            return Fail(SteamCmdOutcome.NotAllowed, "admin only", 0);
        }

        if (appId != WorkshopConstants.AllowedApp)
        {
            return Fail(SteamCmdOutcome.NotAllowed, "only app 570 is supported", 0);
        }

        if (!TryParseItemId(itemIdText, out var id))
        {
            return Fail(SteamCmdOutcome.InvalidId, "the item id must be a number", 0);
        }

        if (!IsConfigured)
        {
            return Fail(SteamCmdOutcome.NotConfigured, _options.MissingText, id);
        }

        if (!_gate.TryEnter())
        {
            return Fail(SteamCmdOutcome.Busy, "another steamcmd job is running", id);
        }

        var jobId = Guid.NewGuid().ToString("N")[..8];
        var jobDirectory = string.Empty;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            jobDirectory = _import.Storage.NewSteamCmdJobDirectory();
            var tooLarge = false;
            var diskLow = false;
            var freeAtStart = FreeSpace(jobDirectory);
            var request = new WorkshopProcessRequest(
                _options.EffectivePath,
                BuildArguments(jobDirectory, id),
                jobDirectory,
                _options.Timeout,
                () =>
                {
                    if (cancel.IsCancellationRequested)
                    {
                        return true; // the server is stopping: the runner kills the whole process tree
                    }

                    // Signal 1: the sum of the file lengths, each read through a handle. Trusted whenever every file could be measured.
                    // Signal 2, only when some file could NOT be opened for measuring (a writer holding it exclusively with
                    // FileShare.None: the listing size and a handle cannot see it, but NTFS allocates clusters as it grows):
                    // the drop in free space of the volume. Other processes writing to the same volume can raise a false
                    // positive there, so it is never used when everything was measurable; the job then fails cleanly with
                    // DiskSpace and the admin retries it. The timeout stays the last resort.
                    var (bytes, unmeasured) = MeasureDirectory(jobDirectory);
                    if (bytes > _options.MaxJobBytes)
                    {
                        tooLarge = true;
                        return true;
                    }

                    if (unmeasured > 0 && freeAtStart >= 0 && FreeSpace(jobDirectory) >= 0 && freeAtStart - FreeSpace(jobDirectory) > _options.MaxJobBytes)
                    {
                        diskLow = true;
                        return true;
                    }

                    return false;
                });
            var run = _runner.Run(request);
            var bytes = MeasureDirectory(jobDirectory).Bytes;
            var content = ExpectedContentDirectory(jobDirectory, id);
            var hasFile = !run.TimedOut && !run.Aborted && Directory.Exists(content) && HasAnyFile(content);
            _logger.LogInformation(
                "steamcmd job {Job}: item {Id} exit {Exit} timedOut {TimedOut} aborted {Aborted} bytes {Bytes} ms {Ms} content {Content}",
                jobId, id, run.ExitCode?.ToString() ?? "none", run.TimedOut, run.Aborted, bytes, stopwatch.ElapsedMilliseconds, hasFile);

            if (cancel.IsCancellationRequested)
            {
                return Fail(SteamCmdOutcome.Failed, "the server is stopping; the job was cancelled", id);
            }

            if (run.TimedOut)
            {
                return Fail(SteamCmdOutcome.TimedOut, "steamcmd took too long and was stopped", id);
            }

            if (diskLow)
            {
                return Fail(SteamCmdOutcome.DiskSpace, "the job stopped because the free space of the volume dropped by more than the limit (a file could not be measured directly; another process writing to the same volume can also cause this, retry)", id);
            }

            if (run.Aborted || tooLarge)
            {
                return Fail(SteamCmdOutcome.TooLarge, "the download exceeded the size limit and was stopped", id);
            }

            if (!hasFile)
            {
                return Fail(SteamCmdOutcome.Failed, Classify(run.OutputTail), id);
            }

            var request2 = metadata;
            request2.PublishedFileId = id;
            request2.AppId = WorkshopConstants.AllowedApp;
            // Without Steam's answer, the time steamcmd recorded for this download is the best "last updated" there is.
            if (request2.TimeUpdated == 0 && WorkshopAcf.TryReadTimeUpdated(WorkshopAcf.PathFor(jobDirectory), id, out var acfTime))
            {
                request2.TimeUpdated = acfTime;
            }

            var result = _import.ImportFolder(content, request2, "steamcmd");
            var outcome = result.Status switch
            {
                WorkshopImportStatus.Imported => SteamCmdOutcome.Imported,
                WorkshopImportStatus.Conflict => SteamCmdOutcome.Conflict,
                _ => SteamCmdOutcome.Rejected
            };
            return new SteamCmdFetchResult { Outcome = outcome, Message = result.Message, PublishedFileId = id, Import = result };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning("steamcmd job {Job} failed: {Type}", jobId, ex.GetType().Name);
            return Fail(SteamCmdOutcome.Failed, "steamcmd could not be run", id);
        }
        finally
        {
            if (jobDirectory.Length > 0)
            {
                WorkshopStorage.TryDelete(jobDirectory);
            }

            _gate.Exit();
        }
    }

    private static SteamCmdFetchResult Fail(SteamCmdOutcome outcome, string message, ulong id) =>
        new() { Outcome = outcome, Message = message, PublishedFileId = id };

    private static string Classify(string tail)
    {
        if (Regex.IsMatch(tail, "no subscription|access denied|not available|license|licence", RegexOptions.IgnoreCase))
        {
            return "steamcmd could not download this item anonymously (it probably needs a Steam login); try again later or import it from a local folder";
        }

        if (Regex.IsMatch(tail, "timeout|no connection|failed to connect|connection", RegexOptions.IgnoreCase))
        {
            return "steamcmd could not reach Steam";
        }

        return "steamcmd produced no content for this item";
    }

    private static bool HasAnyFile(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // NTFS updates the directory listing size of a file that is still open for writing late, so ask the file itself
    // through a handle (shared with the writer). Returns -1 when the file cannot be opened.
    private static long OpenLength(FileInfo file)
    {
        try
        {
            using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return RandomAccess.GetLength(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static long FreeSpace(string directory)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return -1;
        }
    }

    /// <summary>Sum of the file lengths in the job folder and how many files could not be measured by handle (they count for 0 there).</summary>
    private static (long Bytes, int Unmeasured) MeasureDirectory(string directory)
    {
        long total = 0;
        var unmeasured = 0;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", options))
            {
                var length = OpenLength(file);
                if (length < 0)
                {
                    unmeasured++;
                    continue;
                }

                total += length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a file vanished while counting
        }

        return (total, unmeasured);
    }
}
