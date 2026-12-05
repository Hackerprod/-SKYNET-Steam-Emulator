using System.IO.Compression;
using Microsoft.Extensions.Logging.Abstractions;

namespace SKYNET_server.Services.Workshop;

public sealed record SteamCmdProvisionStatus(string State, string Reason);

/// <summary>
/// Makes the server own its steamcmd: downloads Valve's public installer zip over HTTPS, extracts only steamcmd.exe (one exact entry,
/// size capped, never a path from the archive), then runs a bounded <c>+quit</c> bootstrap through the shared runner and gate (steamcmd
/// updates itself on its first run) and moves the prepared folder into place. One job at a time; stops with the server.
/// The binary is never stored in the repository. States: notinstalled, downloading, preparing, ready, failed.
/// </summary>
public sealed class SteamCmdProvisioner
{
    public const string DownloadUrl = "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip";
    public const long MaxZipBytes = 16L * 1024 * 1024;
    public const long MaxExeBytes = 32L * 1024 * 1024;

    // Fixed English reasons; Svc.* keys translate them.
    public const string ReasonOffline = "The download failed (is this server offline?).";
    public const string ReasonTimeout = "The download timed out.";
    public const string ReasonTooLarge = "The download was larger than expected.";
    public const string ReasonInvalid = "The download was not a valid steamcmd package.";
    public const string ReasonBusy = "Another steamcmd job is running.";
    public const string ReasonFirstRun = "steamcmd could not finish its first run.";
    public const string ReasonStopping = "The server is shutting down.";
    public const string ReasonInstall = "The prepared steamcmd could not be put in place.";

    private readonly SteamCmdLocator _locator;
    private readonly Func<HttpMessageHandler> _handler;
    private readonly IWorkshopProcessRunner _runner;
    private readonly SteamCmdGate _gate;
    private readonly ILogger _logger;
    private readonly CancellationToken _stopping;
    private readonly object _lock = new();
    private Task? _task;
    private string _state = "notinstalled";
    private string _reason = string.Empty;

    public TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan BootstrapTimeout { get; init; } = TimeSpan.FromMinutes(15);

    public SteamCmdProvisioner(SteamCmdLocator locator, IWorkshopProcessRunner runner, SteamCmdGate gate, Func<HttpMessageHandler>? handler = null, ILogger? logger = null, CancellationToken stopping = default)
    {
        _locator = locator;
        _runner = runner;
        _gate = gate;
        _handler = handler ?? (() => new SocketsHttpHandler { AllowAutoRedirect = false });
        _logger = logger ?? NullLogger.Instance;
        _stopping = stopping;
        locator.Provisioner = this;
    }

    public Task? CurrentJob { get { lock (_lock) return _task; } }

    public SteamCmdProvisionStatus GetStatus()
    {
        lock (_lock)
        {
            if (_state == "downloading" || _state == "preparing" || _state == "failed")
            {
                return new SteamCmdProvisionStatus(_state, _reason);
            }
        }

        return new SteamCmdProvisionStatus(_locator.Resolve().Found ? "ready" : "notinstalled", string.Empty);
    }

    /// <summary>Starts the job unless one is running or steamcmd is already usable. Returns true when a job is running after the call.</summary>
    public bool Start()
    {
        lock (_lock)
        {
            if (_task is { IsCompleted: false })
            {
                return true;
            }

            if (_locator.Resolve().Found)
            {
                _state = "ready";
                return false;
            }

            _state = "downloading";
            _reason = string.Empty;
            _task = Task.Run(Run);
            return true;
        }
    }

    private void Set(string state, string reason = "")
    {
        lock (_lock)
        {
            _state = state;
            _reason = reason;
        }
    }

    private void Run()
    {
        var folder = _locator.ManagedFolder.TrimEnd('\\');
        var staging = folder + ".staging";
        try
        {
            var existingUnprepared = File.Exists(_locator.ManagedExe);
            string workDirectory;
            if (existingUnprepared)
            {
                workDirectory = folder; // copied by hand: only its first run is missing
            }
            else
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, true);
                }

                Directory.CreateDirectory(staging);
                var zip = Download();
                Extract(zip, Path.Combine(staging, SteamCmdLocator.FileName));
                workDirectory = staging;
            }

            Set("preparing");
            Bootstrap(workDirectory);
            File.WriteAllText(Path.Combine(workDirectory, SteamCmdLocator.PreparedMarker), "prepared");
            if (!existingUnprepared)
            {
                Install(staging, folder);
            }

            Set("ready");
        }
        catch (ProvisionException ex)
        {
            Set("failed", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "steamcmd provisioning failed while writing files");
            Set("failed", ReasonInstall);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (Exception) { /* leftover staging is removed on the next run */ }
        }
    }

    private sealed class ProvisionException(string reason) : Exception(reason);

    private byte[] Download()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        cts.CancelAfter(DownloadTimeout);
        try
        {
            using var client = new HttpClient(_handler(), true) { Timeout = Timeout.InfiniteTimeSpan };
            using var response = client.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                throw new ProvisionException(ReasonOffline);
            }

            if (response.Content.Headers.ContentLength is > MaxZipBytes)
            {
                throw new ProvisionException(ReasonTooLarge);
            }

            using var stream = response.Content.ReadAsStreamAsync(cts.Token).GetAwaiter().GetResult();
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = stream.ReadAsync(chunk.AsMemory(), cts.Token).AsTask().GetAwaiter().GetResult()) > 0) // the token also bounds a stalled body
            {
                if (buffer.Length + read > MaxZipBytes)
                {
                    throw new ProvisionException(ReasonTooLarge);
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw new ProvisionException(_stopping.IsCancellationRequested ? ReasonStopping : ReasonTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ProvisionException(ReasonOffline);
        }
    }

    /// <summary>Exactly one entry named steamcmd.exe, no matter what the archive says about paths; the file name written is our own.</summary>
    internal static void Extract(byte[] zipBytes, string destination)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            if (archive.Entries.Count != 1 || !string.Equals(archive.Entries[0].FullName, SteamCmdLocator.FileName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProvisionException(ReasonInvalid);
            }

            var entry = archive.Entries[0];
            if (entry.Length > MaxExeBytes)
            {
                throw new ProvisionException(ReasonTooLarge);
            }

            using (var input = entry.Open())
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var chunk = new byte[81920];
                long total = 0;
                int read;
                while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
                {
                    total += read;
                    if (total > MaxExeBytes)
                    {
                        throw new ProvisionException(ReasonTooLarge);
                    }

                    output.Write(chunk, 0, read);
                }
            }

            using var check = File.OpenRead(destination);
            if (check.Length < 1024 || check.ReadByte() != 'M' || check.ReadByte() != 'Z')
            {
                throw new ProvisionException(ReasonInvalid);
            }
        }
        catch (InvalidDataException)
        {
            throw new ProvisionException(ReasonInvalid);
        }
    }

    private void Bootstrap(string directory)
    {
        if (_stopping.IsCancellationRequested)
        {
            throw new ProvisionException(ReasonStopping);
        }

        if (!_gate.TryEnter())
        {
            throw new ProvisionException(ReasonBusy);
        }

        try
        {
            var result = _runner.Run(new WorkshopProcessRequest(Path.Combine(directory, SteamCmdLocator.FileName), new[] { "+quit" }, directory, BootstrapTimeout, () => _stopping.IsCancellationRequested));
            if (result.Aborted)
            {
                throw new ProvisionException(ReasonStopping);
            }

            if (result.TimedOut || result.ExitCode != 0)
            {
                throw new ProvisionException(ReasonFirstRun);
            }
        }
        finally
        {
            _gate.Exit();
        }
    }

    /// <summary>Moves the prepared staging folder to the managed folder: one rename when the target is absent, else child by child without overwriting; the exe goes last.</summary>
    internal static void Install(string staging, string target)
    {
        if (!Directory.Exists(target))
        {
            Directory.Move(staging, target);
            return;
        }

        var exeName = SteamCmdLocator.FileName;
        foreach (var path in Directory.GetFileSystemEntries(staging).OrderBy(p => string.Equals(Path.GetFileName(p), exeName, StringComparison.OrdinalIgnoreCase) ? 1 : 0))
        {
            var name = Path.GetFileName(path);
            var destination = Path.Combine(target, name);
            if (File.Exists(destination) || Directory.Exists(destination))
            {
                continue;
            }

            if (Directory.Exists(path)) Directory.Move(path, destination); else File.Move(path, destination);
        }
    }
}
