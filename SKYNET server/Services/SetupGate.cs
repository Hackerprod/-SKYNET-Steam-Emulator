using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace SKYNET_server.Services;

public enum SetupVerifyStatus
{
    Ok,
    Wrong,
    Blocked
}

public readonly record struct SetupVerifyOutcome(SetupVerifyStatus Status, string? SessionId, TimeSpan Delay);

/// <summary>
/// State of the first-run setup: whether the server still needs its administrator, the one-time code that proves the person
/// has access to the host, the per-client failure limit on that code and the single setup session a correct code opens.
/// It starts NOT pending: only <see cref="Evaluate"/> (run once at startup, after the state is loaded) can make it pending, and
/// any error there leaves it not pending, so an existing install can never be locked behind the wizard by a fault.
/// </summary>
public sealed class SetupGate
{
    public const string CodeFileName = "setup-code.txt";
    public const string SessionCookieName = "skynet_setup";
    public const int CodeLength = 8;
    public const int MaxSubmittedCodeLength = 32;
    public const int MaxFailuresPerWindow = 5;
    public const int MaxTrackedKeys = 1024;
    public const int GlobalSoftCap = 60;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan SoftCapDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(60);

    // 32 unambiguous characters (no I, O, 0, 1): 5 bits each, so 8 characters are 40 bits and `& 31` is unbiased.
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private sealed class Attempts
    {
        public readonly Queue<DateTime> Failures = new();
        public DateTime LastSeenUtc;
    }

    private readonly object _sync = new();
    private readonly string _dataRoot;
    private readonly ILogger? _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<string, Attempts> _attempts = new(StringComparer.Ordinal);
    private readonly Queue<DateTime> _globalFailures = new();
    private volatile bool _pending;
    private string _code = string.Empty;
    private string? _sessionId;
    private DateTime _sessionExpiresUtc;

    /// <summary>One lock around the whole Finish request (double click, two tabs).</summary>
    public SemaphoreSlim FinishLock { get; } = new(1, 1);

    public SetupGate(string dataRoot, ILogger? logger = null, Func<DateTime>? utcNow = null)
    {
        _dataRoot = dataRoot;
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool Pending => _pending;

    public string CodeFilePath => Path.Combine(_dataRoot, CodeFileName);

    /// <summary>Test hook: the current code in the form the owner types it (XXXX-XXXX); empty when not pending.</summary>
    internal string DisplayCode
    {
        get { lock (_sync) { return FormatCode(_code); } }
    }

    /// <summary>
    /// Decides whether the install needs the wizard. <paramref name="hasAdmin"/> reads the loaded state. Any exception means NOT pending.
    /// Pending: a new code is generated and written to the log and to the code file. Not pending: a leftover code file is deleted.
    /// </summary>
    public bool Evaluate(Func<bool> hasAdmin)
    {
        bool pending;
        try
        {
            pending = !hasAdmin();
        }
        catch (Exception ex)
        {
            pending = false;
            _logger?.LogError(ex, "Could not evaluate whether the first-run setup is needed; treating the install as set up.");
        }

        lock (_sync)
        {
            _sessionId = null;
            if (pending)
            {
                _code = GenerateCode();
                _pending = true;
            }
            else
            {
                _code = string.Empty;
                _pending = false;
            }
        }

        if (pending)
        {
            WriteCodeFile();
            _logger?.LogWarning("First-run setup is pending: no administrator account exists. Setup code: {Code} (also in {File}).", DisplayCode, CodeFilePath);
        }
        else
        {
            DeleteCodeFile();
        }

        return pending;
    }

    /// <summary>The wizard finished: the gate closes for good (until the next start with no admin), the code and the session are gone.</summary>
    public void Close()
    {
        lock (_sync)
        {
            _pending = false;
            _code = string.Empty;
            _sessionId = null;
        }

        DeleteCodeFile();
    }

    // ---- code, limit, session -------------------------------------------------------------------

    /// <summary>
    /// Checks a submitted code for one client. A blocked client gets <see cref="SetupVerifyStatus.Blocked"/> even with the right code
    /// and that answer is not a new failure. A wrong code is one failure for that client only; the code is never rotated or
    /// invalidated by failures. Past the global soft cap a failed attempt only carries a delay the caller must wait.
    /// </summary>
    public SetupVerifyOutcome TryVerify(string? submitted, IPAddress? remote)
    {
        var key = KeyFor(remote);
        var now = _utcNow();
        lock (_sync)
        {
            if (!_pending)
            {
                return new SetupVerifyOutcome(SetupVerifyStatus.Wrong, null, TimeSpan.Zero);
            }

            _attempts.TryGetValue(key, out var attempts);
            if (attempts != null)
            {
                Prune(attempts.Failures, now);
                if (attempts.Failures.Count >= MaxFailuresPerWindow)
                {
                    return new SetupVerifyOutcome(SetupVerifyStatus.Blocked, null, TimeSpan.Zero);
                }
            }

            if (CodeMatches(submitted, _code))
            {
                _sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                _sessionExpiresUtc = now + SessionLifetime;
                if (attempts != null)
                {
                    _attempts.Remove(key);
                }

                return new SetupVerifyOutcome(SetupVerifyStatus.Ok, _sessionId, TimeSpan.Zero);
            }

            if (attempts == null)
            {
                if (_attempts.Count >= MaxTrackedKeys)
                {
                    EvictLocked(now);
                }

                attempts = new Attempts();
                _attempts[key] = attempts;
            }

            attempts.Failures.Enqueue(now);
            attempts.LastSeenUtc = now;
            Prune(_globalFailures, now);
            _globalFailures.Enqueue(now);
            var delay = _globalFailures.Count > GlobalSoftCap ? SoftCapDelay : TimeSpan.Zero;
            _logger?.LogWarning("Setup code rejected for {Client} ({Count}/{Max} in the window).", key, attempts.Failures.Count, MaxFailuresPerWindow);
            return new SetupVerifyOutcome(SetupVerifyStatus.Wrong, null, delay);
        }
    }

    public bool IsSessionValid(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || sessionId.Length > 64)
        {
            return false;
        }

        lock (_sync)
        {
            if (!_pending || _sessionId == null || _utcNow() >= _sessionExpiresUtc)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(sessionId), Encoding.ASCII.GetBytes(_sessionId));
        }
    }

    public int TrackedKeys
    {
        get { lock (_sync) { return _attempts.Count; } }
    }

    private void Prune(Queue<DateTime> failures, DateTime now)
    {
        while (failures.Count > 0 && now - failures.Peek() >= FailureWindow)
        {
            failures.Dequeue();
        }
    }

    // Drops expired entries first; if the table is still full the least recently seen key goes.
    private void EvictLocked(DateTime now)
    {
        foreach (var expired in _attempts.Where(p => { Prune(p.Value.Failures, now); return p.Value.Failures.Count == 0; }).Select(p => p.Key).ToList())
        {
            _attempts.Remove(expired);
        }

        if (_attempts.Count < MaxTrackedKeys)
        {
            return;
        }

        var oldest = _attempts.MinBy(p => p.Value.LastSeenUtc).Key;
        _attempts.Remove(oldest);
    }

    /// <summary>Rate-limit key: IPv4 as is (also when mapped into IPv6), IPv6 grouped by its /64.</summary>
    public static string KeyFor(IPAddress? address)
    {
        if (address == null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return "v6:" + Convert.ToHexString(bytes, 0, 8);
        }

        return address.ToString();
    }

    private static string GenerateCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(CodeLength);
        var chars = new char[CodeLength];
        for (var i = 0; i < CodeLength; i++)
        {
            chars[i] = Alphabet[bytes[i] & 31];
        }

        return new string(chars);
    }

    internal static string FormatCode(string code) =>
        code.Length == CodeLength ? $"{code[..4]}-{code[4..]}" : code;

    internal static bool CodeMatches(string? submitted, string code)
    {
        if (code.Length != CodeLength || submitted == null || submitted.Length > MaxSubmittedCodeLength)
        {
            return false;
        }

        var normalized = new StringBuilder(submitted.Length);
        foreach (var c in submitted)
        {
            if (c != '-' && !char.IsWhiteSpace(c))
            {
                normalized.Append(char.ToUpperInvariant(c));
            }
        }

        // Always compare two buffers of the same length so the comparison time does not depend on the guess.
        var guess = new byte[CodeLength];
        var fits = normalized.Length == CodeLength;
        if (fits)
        {
            for (var i = 0; i < CodeLength; i++)
            {
                guess[i] = (byte)(normalized[i] & 0x7F);
            }
        }

        var equal = CryptographicOperations.FixedTimeEquals(guess, Encoding.ASCII.GetBytes(code));
        return fits && equal;
    }

    // ---- the code file -------------------------------------------------------------------------------

    private void WriteCodeFile()
    {
        var path = CodeFilePath;
        try
        {
            Directory.CreateDirectory(_dataRoot);
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            var text = Encoding.UTF8.GetBytes(
                $"SKYNET first-run setup code: {DisplayCode}{Environment.NewLine}" +
                $"Open http://localhost:<port>/setup on this machine and enter it. The file is deleted when setup finishes.{Environment.NewLine}");

            FileStream stream;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    stream = CreateRestricted(path);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger?.LogWarning(ex, "Could not restrict the access rights of {Path}; writing it with the inherited ones.", path);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }
            }
            else
            {
                stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }

            using (stream)
            {
                stream.Write(text);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not write {Path}; the code is only in the log.", path);
        }
    }

    // The access rights are part of the creation call, so the file is never readable by other users, not even for an instant.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static FileStream CreateRestricted(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var current = WindowsIdentity.GetCurrent().User;
        if (current != null)
        {
            security.AddAccessRule(new FileSystemAccessRule(current, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security);
    }

    private void DeleteCodeFile()
    {
        try
        {
            var path = CodeFilePath;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not delete {Path}.", CodeFilePath);
        }
    }

    // ---- where to open the wizard ----------------------------------------------------------------------

    /// <summary>
    /// The URLs the owner can open: localhost first, then one per host IPv4. The port comes from the address the server really
    /// listens on (never from configuration), and never a wildcard host.
    /// </summary>
    public static List<string> BuildSetupUrls(IEnumerable<string> listenAddresses, IReadOnlyList<string> hostIPv4)
    {
        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string url)
        {
            if (seen.Add(url))
            {
                urls.Add(url);
            }
        }

        var wildcard = new System.Text.RegularExpressions.Regex(@"^(?<scheme>https?)://(?<host>\*|\+|0\.0\.0\.0|\[::0?\]):(?<port>\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var localFirst = new List<string>();
        var rest = new List<string>();
        foreach (var address in listenAddresses)
        {
            var match = wildcard.Match(address);
            if (match.Success)
            {
                var scheme = match.Groups["scheme"].Value.ToLowerInvariant();
                var port = match.Groups["port"].Value;
                localFirst.Add($"{scheme}://localhost:{port}/setup");
                rest.AddRange(hostIPv4.Select(ip => $"{scheme}://{ip}:{port}/setup"));
            }
            else if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https") && uri.Port > 0)
            {
                var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host.Trim('[', ']')}]" : uri.Host;
                (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? localFirst : rest).Add($"{uri.Scheme}://{host}:{uri.Port}/setup");
            }
        }

        foreach (var url in localFirst.Concat(rest))
        {
            Add(url);
        }

        return urls;
    }

    public void Announce(IEnumerable<string> listenAddresses, IReadOnlyList<string> hostIPv4)
    {
        if (!_pending)
        {
            return;
        }

        var urls = BuildSetupUrls(listenAddresses, hostIPv4);
        if (urls.Count == 0)
        {
            _logger?.LogWarning("Open /setup on this server to finish the first-run setup.");
            return;
        }

        _logger?.LogWarning("Finish the first-run setup at: {Urls}", string.Join("  ", urls));
    }
}
