using SKYNET_server.Persistence;

namespace SKYNET_server.Services;

/// <summary>
/// Loads the 256-bit private key used to issue encrypted application tickets.
/// Keys stay on the server and are reloaded after operator edits without restart.
/// </summary>
public sealed class EncryptedAppTicketKeyStore
{
    private const int KeyLength = 32;

    private readonly object _sync = new();
    private readonly string _path;
    private readonly string _templatePath;
    private readonly ILogger<EncryptedAppTicketKeyStore> _logger;
    private DateTime _loadedWriteUtc = DateTime.MinValue;
    private IReadOnlyDictionary<uint, byte[]> _keys = new Dictionary<uint, byte[]>();

    public EncryptedAppTicketKeyStore(
        IHostEnvironment environment,
        IConfiguration configuration,
        ILogger<EncryptedAppTicketKeyStore> logger)
    {
        _logger = logger;
        var dataRoot = DatabaseSplitMigrator.ResolveDataRoot(environment.ContentRootPath, configuration);
        _path = Path.Combine(dataRoot, "encrypted-app-ticket-keys.ini");
        _templatePath = Path.Combine(environment.ContentRootPath, "Assets", "encrypted-app-ticket-keys.ini");
        EnsureFile();
    }

    /// <summary>Folder and template given directly (self-check and tests).</summary>
    internal EncryptedAppTicketKeyStore(string path, string templatePath, ILogger<EncryptedAppTicketKeyStore> logger)
    {
        _logger = logger;
        _path = path;
        _templatePath = templatePath;
        EnsureFile();
    }

    /// <summary>
    /// Makes sure a valid key exists for the app: nothing happens when one is already configured, otherwise 32 random bytes are
    /// written to the ini (temp file in the same folder, then a move over the ini, under the store lock). The key is never logged.
    /// Returns false when the file could not be written.
    /// </summary>
    public bool EnsureKey(uint appId)
    {
        if (TryGetKey(appId, out _))
        {
            return true;
        }

        lock (_sync)
        {
            _loadedWriteUtc = DateTime.MinValue;
            if (TryGetKey(appId, out _))
            {
                return true;
            }

            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var lines = File.Exists(_path) ? File.ReadAllLines(_path).ToList() : new List<string> { "[EncryptedAppTicketKeys]" };
                // A malformed entry of this app (it was ignored when loading) is replaced, not duplicated.
                lines.RemoveAll(line => IsEntryOf(line, appId));
                lines.Add(appId + " = " + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(KeyLength)));
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllLines(temp, lines);
                File.Move(temp, _path, overwrite: true);
                _loadedWriteUtc = DateTime.MinValue;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not create an encrypted app ticket key for AppID {AppId}", appId);
                try { File.Delete(temp); } catch (IOException) { }
                return false;
            }
        }

        _logger.LogInformation("Created an encrypted app ticket key for AppID {AppId}", appId);
        return TryGetKey(appId, out _);
    }

    private static bool IsEntryOf(string rawLine, uint appId)
    {
        var line = rawLine.Trim();
        var separator = line.IndexOf('=');
        return separator > 0 && !line.StartsWith(';') && !line.StartsWith('#') && uint.TryParse(line[..separator].Trim(), out var id) && id == appId;
    }

    public bool TryGetKey(uint appId, out byte[] key)
    {
        EnsureLoaded();
        if (_keys.TryGetValue(appId, out var configured))
        {
            key = configured.ToArray();
            return true;
        }

        key = Array.Empty<byte>();
        return false;
    }

    private void EnsureFile()
    {
        try
        {
            if (File.Exists(_path))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            if (File.Exists(_templatePath))
            {
                File.Copy(_templatePath, _path);
                return;
            }

            File.WriteAllText(
                _path,
                "; Steam AppID = 64 hexadecimal characters (32 bytes)." + Environment.NewLine +
                "[EncryptedAppTicketKeys]" + Environment.NewLine);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not initialize encrypted app ticket key store at {Path}", _path);
        }
    }

    private void EnsureLoaded()
    {
        var writeUtc = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : DateTime.MinValue;
        if (writeUtc == _loadedWriteUtc)
        {
            return;
        }

        lock (_sync)
        {
            writeUtc = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : DateTime.MinValue;
            if (writeUtc == _loadedWriteUtc)
            {
                return;
            }

            var loaded = new Dictionary<uint, byte[]>();
            try
            {
                foreach (var rawLine in File.ReadLines(_path))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith('['))
                    {
                        continue;
                    }

                    var separator = line.IndexOf('=');
                    if (separator <= 0 || !uint.TryParse(line[..separator].Trim(), out var appId))
                    {
                        _logger.LogWarning("Ignoring malformed encrypted ticket key entry in {Path}", _path);
                        continue;
                    }

                    var value = line[(separator + 1)..].Trim();
                    if (value.Length != KeyLength * 2 || !TryDecodeHex(value, out var key))
                    {
                        _logger.LogWarning(
                            "Ignoring encrypted ticket key for AppID {AppId}: expected exactly {Characters} hexadecimal characters",
                            appId,
                            KeyLength * 2);
                        continue;
                    }

                    loaded[appId] = key;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read encrypted app ticket key store at {Path}", _path);
                return;
            }

            _keys = loaded;
            _loadedWriteUtc = writeUtc;
        }
    }

    private static bool TryDecodeHex(string value, out byte[] key)
    {
        try
        {
            key = Convert.FromHexString(value);
            return key.Length == KeyLength;
        }
        catch (FormatException)
        {
            key = Array.Empty<byte>();
            return false;
        }
    }
}
