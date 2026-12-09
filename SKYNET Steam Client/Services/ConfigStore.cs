using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

public enum ConfigWriteStatus { Ok, Busy, Unreadable, Failed }

/// <summary>Outcome of <see cref="ConfigStore.Mutate"/>. The stamp is config.json's last-write ticks and length taken inside the lock after a successful write.</summary>
public sealed class ConfigWriteResult
{
    public ConfigWriteStatus Status { get; set; }
    public string? Message { get; set; }
    public long StampTicks { get; set; }
    public long StampLength { get; set; }
    public bool Ok => Status == ConfigWriteStatus.Ok;
}

/// <summary>Loads and saves <see cref="AppConfig"/> to %AppData%\SKYNET\client\config.json.</summary>
public sealed class ConfigStore
{
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>Environment variable that replaces the data folder (config.json, launcher.log, ...). Absolute paths only: a relative value is ignored. The Aether client's RESET CLIENT deletes the data folder only when its last name is <c>client</c> (as the default one), so a test folder must be named that.</summary>
    public const string ClientDirVariable = "SKYNET_CLIENT_DIR";

    /// <summary>Set when SKYNET_CLIENT_DIR was present but unusable (not absolute); the start-up code logs it once.</summary>
    public static string? RootDirNote { get; private set; }

    public static string RootDir { get; } = ResolveRootDir();

    private static string ResolveRootDir()
    {
        var value = Environment.GetEnvironmentVariable(ClientDirVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            // Drive-qualified (C:\x) or UNC only: "\x" and "C:x" are rooted but depend on the working directory.
            try
            {
                if (Path.IsPathRooted(value) && (value.StartsWith(@"\\", StringComparison.Ordinal) || (value.Length > 2 && value[1] == ':' && (value[2] == '\\' || value[2] == '/'))))
                    return Path.GetFullPath(value);
            }
            catch (Exception) { /* "\\", "\\server", invalid characters: unusable, same as a relative value */ }
            RootDirNote = $"{ClientDirVariable}='{value}' ignored: it must be a valid absolute path (drive or UNC); using the default folder"; // i18n-ignore: launcher.log line, English by design
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SKYNET", "client");
    }

    private static string ConfigPath => Path.Combine(RootDir, "config.json");

    public AppConfig Config { get; private set; } = new();

    /// <summary>True when config.json existed but could not be read (defaults are in use); start-up housekeeping must not overwrite the unreadable file.</summary>
    public bool LoadFailed { get; private set; }

    public void Load()
    {
        try
        {
            // File.Exists can be false for an instant while a Mutate's File.Replace swaps the file: look twice before treating it as a first run
            // (the first-run branch below writes DEFAULTS over config.json).
            var present = File.Exists(ConfigPath);
            for (var i = 0; i < 3 && !present; i++) { System.Threading.Thread.Sleep(25); present = File.Exists(ConfigPath); }
            if (present)
            {
                // Shared read (ReadWrite|Delete, so it never blocks a Mutate's File.Replace) with a few attempts: a read that hits the instant of a
                // Replace (sharing violation or file not found for a few ms) must not turn into defaults (a --launch would exit 2 "game not found").
                string json;
                for (var attempt = 0; ; attempt++)
                {
                    try { json = ReadShared(ConfigPath); break; }
                    catch (IOException) when (attempt < 4) { System.Threading.Thread.Sleep(25); }
                }
                Config = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts) ?? new AppConfig();
            }
            else
            {
                Config = new AppConfig();
                Save();
            }
        }
        catch
        {
            LoadFailed = true;
            Config = new AppConfig();
        }
    }

    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var rd = new StreamReader(fs, Encoding.UTF8, true);
        return rd.ReadToEnd();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(RootDir);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Config, JsonOpts));
            if (File.Exists(ConfigPath)) File.Replace(tmp, ConfigPath, null);
            else File.Move(tmp, ConfigPath);
        }
        catch { /* best-effort persistence */ }
    }

    // ---- Safe write path: read-modify-write under a file lock (client and every headless launcher; net472 APIs only) ----

    private static string LockPath => Path.Combine(RootDir, "config.json.lock");

    /// <summary>config.json last-write ticks and length; (0, -1) when the file is missing or cannot be read.</summary>
    public static (long Ticks, long Length) Stamp()
    {
        try
        {
            var fi = new FileInfo(ConfigPath);
            return fi.Exists ? (fi.LastWriteTimeUtc.Ticks, fi.Length) : (0, -1);
        }
        catch { return (0, -1); }
    }

    private static bool IsSharing(IOException ex)
    {
        var code = ex.HResult & 0xFFFF;
        return code == 32 || code == 33;   // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
    }

    /// <summary>
    /// Reads config.json fresh, runs <paramref name="action"/> on it and writes it back, all under <c>config.json.lock</c> (an exclusive file lock
    /// in the data folder; the OS frees it if the holder dies). The action must be pure: no I/O, no waiting, no nested Mutate. Nothing in memory is
    /// replaced (a caller that needs its own copy updated sets it itself), so this is safe from a process whose windows hold <see cref="Config"/> objects.
    /// An unreadable or JSON-null config.json is never overwritten (<see cref="ConfigWriteStatus.Unreadable"/>, action not run).
    /// A third-party holder of config.json can stall every writer for up to <paramref name="budgetMs"/> (the lock is held during the Replace retries).
    /// The WPF launcher's whole-file <see cref="Save"/> does not take the lock; the Aether client refuses to write while that launcher runs.
    /// </summary>
    public static ConfigWriteResult Mutate(Action<AppConfig> action, int budgetMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        FileStream? lockFile = null;
        try
        {
            try { Directory.CreateDirectory(RootDir); }
            catch (Exception ex) { return Fail(ConfigWriteStatus.Failed, ex.Message); }

            long deniedAt = -1;
            while (true)
            {
                try { lockFile = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); break; }
                catch (UnauthorizedAccessException ex)
                {
                    // Transient AV/reader denial: retried for about 250 ms only, then the OS message.
                    if (deniedAt < 0) deniedAt = sw.ElapsedMilliseconds;
                    if (sw.ElapsedMilliseconds - deniedAt >= 250 || sw.ElapsedMilliseconds >= budgetMs) return Fail(ConfigWriteStatus.Failed, ex.Message);
                }
                catch (IOException ex) when (IsSharing(ex))
                {
                    if (sw.ElapsedMilliseconds >= budgetMs) return Fail(ConfigWriteStatus.Busy, null);
                }
                catch (Exception ex) { return Fail(ConfigWriteStatus.Failed, ex.Message); }
                System.Threading.Thread.Sleep(25);
            }

            AppConfig cfg;
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string json;
                    using (var fs = new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var rd = new StreamReader(fs, Encoding.UTF8, true))
                        json = rd.ReadToEnd();
                    var parsed = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                    if (parsed is null) return Fail(ConfigWriteStatus.Unreadable, "config.json is empty or null"); // i18n-ignore: detail text for the log or notice, English by design
                    cfg = parsed;
                }
                else cfg = new AppConfig();
            }
            catch (Exception ex) { return Fail(ConfigWriteStatus.Unreadable, ex.Message); }
            cfg.Games ??= new();
            cfg.CompatHints ??= new();

            try { action(cfg); }
            catch (Exception ex) { return Fail(ConfigWriteStatus.Failed, ex.Message); }

            var tmp = ConfigPath + "." + Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N") + ".tmp";   // never WPF's config.json.tmp
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts), new UTF8Encoding(false));
                long replaceDeniedAt = -1;
                while (true)
                {
                    try
                    {
                        if (File.Exists(ConfigPath)) File.Replace(tmp, ConfigPath, null);
                        else File.Move(tmp, ConfigPath);
                        break;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        if (replaceDeniedAt < 0) replaceDeniedAt = sw.ElapsedMilliseconds;
                        if (sw.ElapsedMilliseconds - replaceDeniedAt >= 250 || sw.ElapsedMilliseconds >= budgetMs) throw;
                    }
                    catch (IOException ex) when (IsSharing(ex))
                    {
                        // A reader without FileShare.Delete (antivirus, the launcher's File.ReadAllText): retry inside the budget.
                        if (sw.ElapsedMilliseconds >= budgetMs) return Fail(ConfigWriteStatus.Busy, null);
                    }
                    System.Threading.Thread.Sleep(25);
                }
            }
            catch (Exception ex) { return Fail(ConfigWriteStatus.Failed, ex.Message); }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }

            var (ticks, len) = Stamp();
            return new ConfigWriteResult { Status = ConfigWriteStatus.Ok, StampTicks = ticks, StampLength = len };
        }
        finally { lockFile?.Dispose(); }

        static ConfigWriteResult Fail(ConfigWriteStatus s, string? m) => new() { Status = s, Message = m };
    }
}
