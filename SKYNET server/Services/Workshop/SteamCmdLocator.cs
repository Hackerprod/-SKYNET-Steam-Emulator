using System.Text.Json;

namespace SKYNET_server.Services.Workshop;

/// <summary>Where steamcmd.exe was found; <see cref="Unprepared"/> is true when the managed copy exists but never had its first (self-updating) run.</summary>
public sealed record SteamCmdResolution(string? Path, string Source, bool Unprepared = false)
{
    public bool Found => Path != null;
}

/// <summary>
/// The one place that decides which steamcmd.exe the server uses; the Workshop and the game update job both ask it on every call, so a
/// saved path applies at once. Order: explicit config (<c>Workshop:SteamCmdPath</c>), the admin's saved path (power-user overrides),
/// the managed copy <c>&lt;data folder&gt;\steamcmd\steamcmd.exe</c> (provisioned by <see cref="SteamCmdProvisioner"/>), steamcmd.exe on PATH,
/// then the developer default. A candidate that does not exist is skipped; no process is started to look.
/// </summary>
public sealed class SteamCmdLocator
{
    public const string FileName = "steamcmd.exe";
    public const string PreparedMarker = "skynet-prepared.txt";
    public const string LegacyDevDefault = @"D:\TestGames\steamcmd\steamcmd.exe";

    private readonly string _explicit;
    private readonly string _settingsFile;
    private readonly Func<string?> _pathVariable;
    private readonly Func<string, bool> _fileExists;
    private readonly string _legacy;
    private readonly Func<DateTime> _now;
    private string? _pathHit;
    private DateTime _pathHitAt = DateTime.MinValue;
    public static readonly TimeSpan PathCacheTime = TimeSpan.FromSeconds(30);
    private readonly object _lock = new();
    private string? _saved;
    private bool _loaded;

    public SteamCmdLocator(string? explicitPath, string managedFolder, string? settingsFile = null,
        Func<string?>? pathVariable = null, Func<string, bool>? fileExists = null, string? legacyDefault = LegacyDevDefault, Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        _explicit = explicitPath?.Trim() ?? string.Empty;
        ManagedFolder = managedFolder;
        _settingsFile = settingsFile ?? string.Empty;
        _pathVariable = pathVariable ?? (() => Environment.GetEnvironmentVariable("PATH"));
        _fileExists = fileExists ?? (p => { try { return File.Exists(p); } catch (Exception) { return false; } });
        _legacy = legacyDefault ?? string.Empty;
    }

    /// <summary><c>&lt;data folder&gt;\steamcmd</c>.</summary>
    public string ManagedFolder { get; }

    public string ManagedExe => System.IO.Path.Combine(ManagedFolder, FileName);

    /// <summary>Set once at startup: starts provisioning when a feature finds steamcmd missing.</summary>
    public SteamCmdProvisioner? Provisioner { get; set; }

    public string SavedPath
    {
        get
        {
            lock (_lock)
            {
                Load();
                return _saved ?? string.Empty;
            }
        }
    }

    private void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _saved = null;
        try
        {
            if (_settingsFile.Length > 0 && File.Exists(_settingsFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_settingsFile));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                {
                    var text = p.GetString();
                    // a hand-edited or stale file: only a well-formed absolute local path is kept (existence is checked at use)
                    _saved = TryValidate(text, _ => true, _ => false, out _, out _) ? text : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _saved = null;
        }
    }

    /// <summary>The candidate files in search order.</summary>
    public IReadOnlyList<(string Source, string Path)> Candidates()
    {
        var list = new List<(string, string)>();
        if (_explicit.Length > 0)
        {
            list.Add(("config", _explicit));
        }

        var saved = SavedPath;
        if (saved.Length > 0)
        {
            list.Add(("saved", saved));
        }

        list.Add(("managed", ManagedExe));
        foreach (var directory in (_pathVariable() ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var trimmed = directory.Trim('"');
                if (System.IO.Path.IsPathFullyQualified(trimmed) && !trimmed.StartsWith(@"\\", StringComparison.Ordinal) && !trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    list.Add(("PATH", System.IO.Path.Combine(trimmed, FileName)));
                }
            }
            catch (ArgumentException)
            {
                // an invalid PATH entry is ignored
            }
        }

        if (_legacy.Length > 0)
        {
            list.Add(("default", _legacy));
        }

        return list;
    }

    public bool IsPrepared() => _fileExists(System.IO.Path.Combine(ManagedFolder, PreparedMarker));

    public SteamCmdResolution Resolve()
    {
        var unprepared = false;
        var pathChecked = false;
        foreach (var (source, path) in Candidates())
        {
            if (source == "PATH")
            {
                if (!pathChecked)
                {
                    pathChecked = true;
                    var hit = PathHit();
                    if (hit != null)
                    {
                        return new SteamCmdResolution(hit, "PATH");
                    }
                }

                continue;
            }

            if (!System.IO.Path.IsPathFullyQualified(path) || !_fileExists(path))
            {
                continue;
            }

            if (source == "managed" && !IsPrepared())
            {
                unprepared = true; // present (for example copied by hand) but its first, self-updating run has not happened: not usable yet
                continue;
            }

            return new SteamCmdResolution(path, source);
        }

        return new SteamCmdResolution(null, string.Empty, unprepared);
    }

    // The PATH probe can be slow (a dead drive entry), so its answer is reused for a short time.
    private string? PathHit()
    {
        lock (_lock)
        {
            if (_now() - _pathHitAt < PathCacheTime)
            {
                return _pathHit;
            }

            _pathHit = Candidates().Where(c => c.Source == "PATH").Select(c => c.Path).FirstOrDefault(_fileExists);
            _pathHitAt = _now();
            return _pathHit;
        }
    }

    /// <summary>The resolved file, or the managed path when nothing was found (a caller that skipped the check still gets a sensible path).</summary>
    public string PathOrManaged => Resolve().Path ?? ManagedExe;

    /// <summary>Starts provisioning when steamcmd is missing and returns the current resolution.</summary>
    public SteamCmdResolution EnsureOrKick()
    {
        var resolution = Resolve();
        if (!resolution.Found)
        {
            Provisioner?.Start();
        }

        return resolution;
    }

    // Fixed English wording; Svc.* keys translate it.
    public const string PreparingMessage = "steamcmd is being prepared (the first time it downloads steamcmd and lets it update itself, which takes a few minutes). Try again then.";

    /// <summary>The English text shown when steamcmd is missing: preparing, failed (with the reason), or where to put it.</summary>
    public string MissingMessage()
    {
        var status = Provisioner?.GetStatus();
        if (status != null && (status.State == "downloading" || status.State == "preparing"))
        {
            return PreparingMessage;
        }

        var folder = ManagedFolder.TrimEnd('\\') + "\\";
        if (status != null && status.State == "failed" && status.Reason.Length > 0)
        {
            return $"steamcmd could not be prepared. {status.Reason} Put steamcmd.exe in {folder} or set its path on the Workshop page.";
        }

        return $"steamcmd was not found. Put steamcmd.exe in {folder} or set its path on the Workshop page.";
    }

    /// <summary>
    /// Checks an admin-typed location: the exe or the folder that holds it. Empty means "clear the saved path".
    /// Absolute local drive paths only (no UNC, device or extended paths, no relative segments); the file must be named steamcmd.exe and exist.
    /// </summary>
    public static bool TryValidate(string? text, Func<string, bool>? fileExists, Func<string, bool>? directoryExists, out string exePath, out string error)
    {
        exePath = string.Empty;
        error = string.Empty;
        var raw = text?.Trim().Trim('"').Trim() ?? string.Empty;
        if (raw.Length == 0)
        {
            return true;
        }

        if (raw.Length > 400 || raw.IndexOf('\0') >= 0 || raw.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0 || raw.IndexOfAny(new[] { '*', '?' }) >= 0)
        {
            error = "Invalid characters in path.";
            return false;
        }

        if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Network, device and extended paths are not allowed.";
            return false;
        }

        if (raw.Length < 3 || !char.IsAsciiLetter(raw[0]) || raw[1] != ':' || (raw[2] != '\\' && raw[2] != '/') || !System.IO.Path.IsPathFullyQualified(raw))
        {
            error = "Use a full path such as C:\\steamcmd\\steamcmd.exe.";
            return false;
        }

        if (raw.IndexOf(':', 2) >= 0)
        {
            error = "Alternate data streams are not allowed.";
            return false;
        }

        if (raw.Substring(3).Split('\\', '/').Any(s => s == "." || s == ".." || (s.Length > 0 && (s.EndsWith('.') || s.EndsWith(' ')))))
        {
            error = "Relative or ambiguous path segments are not allowed.";
            return false;
        }

        fileExists ??= p => { try { return File.Exists(p); } catch (Exception) { return false; } };
        directoryExists ??= p => { try { return Directory.Exists(p); } catch (Exception) { return false; } };
        var full = raw.Replace('/', '\\');
        if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && directoryExists(full))
        {
            full = System.IO.Path.Combine(full, FileName);
        }

        if (!string.Equals(System.IO.Path.GetFileName(full), FileName, StringComparison.OrdinalIgnoreCase))
        {
            error = "The file must be named steamcmd.exe.";
            return false;
        }

        if (!fileExists(full))
        {
            error = "steamcmd.exe was not found there.";
            return false;
        }

        exePath = full;
        return true;
    }

    /// <summary>Validates and saves (or, for empty text, clears) the admin's path. Nothing changes on a refusal or a write failure.</summary>
    public bool TrySetSaved(string? text, out string error)
    {
        if (!TryValidate(text, _fileExists, null, out var exe, out error))
        {
            return false;
        }

        lock (_lock)
        {
            try
            {
                if (_settingsFile.Length > 0)
                {
                    if (exe.Length == 0)
                    {
                        if (File.Exists(_settingsFile))
                        {
                            File.Delete(_settingsFile);
                        }
                    }
                    else
                    {
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_settingsFile)!);
                        var temp = _settingsFile + ".tmp";
                        File.WriteAllText(temp, JsonSerializer.Serialize(new { path = exe }));
                        File.Move(temp, _settingsFile, true);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = "Could not save the setting. Check the folder permissions and try again.";
                return false;
            }

            _saved = exe.Length == 0 ? null : exe;
            _loaded = true;
        }

        return true;
    }
}
