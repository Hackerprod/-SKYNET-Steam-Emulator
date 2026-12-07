using System.Security.Cryptography;

namespace SKYNET_server.Services;

/// <summary>
/// State of the first-run setup: whether the server still needs its administrator and the setup sessions the wizard hands out
/// while it does. A session is a random cookie value the server issues to whoever opens the wizard; it only stops a cross-site
/// request from running the wizard's handlers, it does not identify a person.
/// It starts NOT pending: only <see cref="Evaluate"/> (run once at startup, after the state is loaded) can make it pending, and
/// any error there leaves it not pending, so an existing install can never be locked behind the wizard by a fault.
/// </summary>
public sealed class SetupGate
{
    /// <summary>The file an earlier version wrote its one-time code to; it is only ever deleted now.</summary>
    public const string LegacyCodeFileName = "setup-code.txt";
    public const string SessionCookieName = "skynet_setup";
    public const int MaxSessions = 32;
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(60);

    private readonly object _sync = new();
    private readonly string _dataRoot;
    private readonly ILogger? _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<string, DateTime> _sessions = new(StringComparer.Ordinal);
    private volatile bool _pending;

    /// <summary>One lock around the whole Finish request (double click, two tabs).</summary>
    public SemaphoreSlim FinishLock { get; } = new(1, 1);

    public SetupGate(string dataRoot, ILogger? logger = null, Func<DateTime>? utcNow = null)
    {
        _dataRoot = dataRoot;
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool Pending => _pending;

    public string LegacyCodeFilePath => Path.Combine(_dataRoot, LegacyCodeFileName);

    /// <summary>
    /// Decides whether the install needs the wizard. <paramref name="hasAdmin"/> reads the loaded state. Any exception means NOT pending.
    /// A setup-code.txt left by an earlier version is deleted either way.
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
            _sessions.Clear();
            _pending = pending;
        }

        DeleteLegacyCodeFile();
        return pending;
    }

    /// <summary>The wizard finished: the gate closes for good (until the next start with no admin) and the sessions are gone.</summary>
    public void Close()
    {
        lock (_sync)
        {
            _pending = false;
            _sessions.Clear();
        }
    }

    // ---- sessions -------------------------------------------------------------------------------

    /// <summary>A new setup session, or null when the setup is not pending. The table is bounded; the oldest session goes first.</summary>
    public string? IssueSession()
    {
        lock (_sync)
        {
            if (!_pending)
            {
                return null;
            }

            var now = _utcNow();
            foreach (var expired in _sessions.Where(p => now >= p.Value).Select(p => p.Key).ToList())
            {
                _sessions.Remove(expired);
            }

            if (_sessions.Count >= MaxSessions)
            {
                _sessions.Remove(_sessions.MinBy(p => p.Value).Key);
            }

            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _sessions[id] = now + SessionLifetime;
            return id;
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
            return _pending && _sessions.TryGetValue(sessionId, out var expires) && _utcNow() < expires;
        }
    }

    private void DeleteLegacyCodeFile()
    {
        try
        {
            var path = LegacyCodeFilePath;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not delete {Path}.", LegacyCodeFilePath);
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
