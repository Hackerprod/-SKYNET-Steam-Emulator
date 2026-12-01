using System.Globalization;
using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Captures;

/// <summary>What the sessions list shows for one capture session.</summary>
public sealed record CaptureSessionSummary(string Session, string Name, DateTime DateUtc, List<CaptureFileSummary> Files);

/// <summary>Record count and size of one capture file of a session.</summary>
public sealed record CaptureFileSummary(string Source, long Records, long Bytes);

/// <summary>Entry point of the capture browser: lists sessions and routes list, detail and body requests to the source of each file.</summary>
public sealed class CaptureBrowser
{
    public const int MaxPage = 500;

    private readonly CaptureStore _store;
    private readonly CaptureIndexes _indexes;
    private readonly Dictionary<string, ICaptureSource> _sources;

    public CaptureBrowser(CaptureStore store, CaptureIndexes indexes, FlowCaptureSource flows, GcCaptureSource gc, NetCaptureSource net, GcCaptureDecoder decoder)
    {
        _store = store;
        _indexes = indexes;
        _sources = new[] { (ICaptureSource)flows, gc, net }.ToDictionary(s => s.Name);
        Decoder = decoder;
    }

    public GcCaptureDecoder Decoder { get; }

    public ICaptureSource? Source(string name) => _sources.GetValueOrDefault(name);

    /// <summary>Sources whose file exists in the session, in display order.</summary>
    public List<ICaptureSource> SourcesOf(string session)
    {
        return _sources.Values.Where(s => System.IO.File.Exists(Path.Combine(_store.Root, session, s.File))).ToList();
    }

    public bool Exists(string session) => CaptureStore.IsValidSession(session) && Directory.Exists(Path.Combine(_store.Root, session));

    /// <summary>Deletes a session from disk and from every cache. False when the session does not exist.</summary>
    public bool Delete(string session)
    {
        var deleted = _store.Delete(session);
        _indexes.Forget(session);
        foreach (var source in _sources.Values)
        {
            source.Forget(session);
        }

        return deleted;
    }

    public List<CaptureSessionSummary> List()
    {
        var result = new List<CaptureSessionSummary>();
        foreach (var info in _store.List())
        {
            var session = (string)info["session"]!;
            var files = new List<CaptureFileSummary>();
            var infoFiles = (Dictionary<string, object?>)info["files"]!;
            foreach (var source in _sources.Values)
            {
                var key = Path.GetFileNameWithoutExtension(source.File);
                var entry = (Dictionary<string, object?>)infoFiles[key]!;
                if ((long)entry["records"]! > 0)
                {
                    files.Add(new CaptureFileSummary(source.Name, (long)entry["records"]!, (long)entry["bytes"]!));
                }
            }

            var (name, date) = Describe(session);
            result.Add(new CaptureSessionSummary(session, name, date, files));
        }

        return result;
    }

    /// <summary>Name and date of a session from its folder name (yyyyMMdd-HHmmss-name or name-yyyyMMdd), else from the folder time.</summary>
    public (string Name, DateTime DateUtc) Describe(string session)
    {
        var folder = Path.Combine(_store.Root, session);
        var fallback = Directory.Exists(folder) ? Directory.GetLastWriteTimeUtc(folder) : DateTime.UtcNow;
        if (session.Length > 16 && session[8] == '-' && session[15] == '-'
            && DateTime.TryParseExact(session[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamped))
        {
            return (session[16..], stamped);
        }

        var dash = session.LastIndexOf('-');
        if (dash > 0 && session.Length - dash - 1 == 8
            && DateTime.TryParseExact(session[(dash + 1)..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dated))
        {
            return (session[..dash], dated);
        }

        return (session, fallback);
    }
}
