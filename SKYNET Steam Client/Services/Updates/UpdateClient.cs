using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SKYNET.Client.Services.Updates;

internal enum ServerAnswer { Ok, Offline, Unauthorized, Forbidden, NotFound, Busy, RateLimited, Gone, Bad }

internal sealed class InfoResult
{
    public ServerAnswer Answer { get; set; }
    public string State { get; set; } = "";
    public string ManifestId { get; set; } = "";
    public uint ClientVersion { get; set; }
    public ulong BuildId { get; set; }
    public long LargestFileBytes { get; set; }
    public long TotalBytes { get; set; }
    public int FileCount { get; set; }
    public string Message { get; set; } = "";
    /// <summary>The server says its index describes an older build than the installed game and is being regenerated: nothing in this answer may be trusted as current.</summary>
    public bool IndexStale { get; set; }
    /// <summary>Steam's state of the served build, validated; null when the server does not publish it or what it published is unusable.</summary>
    public SteamInfo? Steam { get; set; }
}

/// <summary>One depot of Steam's state: all three values are plain decimals.</summary>
internal sealed class SteamDepotInfo
{
    public SteamDepotInfo(string id, string manifest, long size) { Id = id; Manifest = manifest; Size = size; }
    public string Id { get; }
    public string Manifest { get; }
    public long Size { get; }
}

/// <summary>
/// The server's <c>info.steam</c> after validation: build id, depots and sizes are digits only (no quote, brace, sign or line break can get into
/// a state file), the state is Steam's resting one (StateFlags 4, no target build) and the build is the one the server serves.
/// </summary>
internal sealed class SteamInfo
{
    public const int MaxDepots = 64;
    /// <summary>No depot, nor all of them together, can be larger than this (1 PiB): an absurd value is a refusal, not a number to write.</summary>
    public const long MaxSize = 1L << 50;
    public SteamInfo(ulong buildId, IReadOnlyList<SteamDepotInfo> depots) { BuildId = buildId; Depots = depots; }
    public ulong BuildId { get; }
    public IReadOnlyList<SteamDepotInfo> Depots { get; }

    public static bool IsDecimal(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text!.Length > maxLength) return false;
        foreach (var c in text) if (c < '0' || c > '9') return false;
        return true;
    }

    /// <summary>Null when anything is off: the launcher then treats the state as not published.</summary>
    public static SteamInfo? Parse(JsonElement e, ulong servedBuild)
    {
        if (e.ValueKind != JsonValueKind.Object || servedBuild == 0) return null;
        string? Text(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null;
        if (!e.TryGetProperty("buildId", out var bi) || !IsDecimal(Text(bi), 20)
            || !ulong.TryParse(Text(bi), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var build) || build != servedBuild) return null;
        if (!e.TryGetProperty("targetBuildId", out var tb) || Text(tb) != "0") return null;
        if (!e.TryGetProperty("stateFlags", out var sf) || sf.ValueKind != JsonValueKind.Number || !sf.TryGetInt32(out var flags) || flags != 4) return null;
        if (!e.TryGetProperty("depots", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var count = arr.GetArrayLength();
        if (count == 0 || count > MaxDepots) return null;
        var list = new List<SteamDepotInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long sum = 0;
        foreach (var d in arr.EnumerateArray())
        {
            if (d.ValueKind != JsonValueKind.Object) return null;
            if (!d.TryGetProperty("id", out var id) || !d.TryGetProperty("manifest", out var mf) || !d.TryGetProperty("size", out var sz)) return null;
            var idText = Text(id); var mText = Text(mf); var sText = Text(sz);
            if (!IsDecimal(idText, 10) || !IsDecimal(mText, 20) || !IsDecimal(sText, 18)) return null;
            if (!ulong.TryParse(mText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)) return null;
            if (!long.TryParse(sText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size) || size > MaxSize) return null;
            try { sum = checked(sum + size); } catch (OverflowException) { return null; }
            if (sum > MaxSize) return null;
            idText = idText!.TrimStart('0'); if (idText.Length == 0) return null;
            if (!seen.Add(idText)) return null;
            list.Add(new SteamDepotInfo(idText, mText!.TrimStart('0').Length == 0 ? "0" : mText.TrimStart('0'), size));
        }
        return new SteamInfo(build, list);
    }
}

internal sealed class ManifestResult
{
    public ServerAnswer Answer { get; set; }
    public ClientManifest? Manifest { get; set; }
    public string Error { get; set; } = "";
}

/// <summary>
/// Read-only HTTP client of the server's content API: GET only. It has its own HttpClient with no global timeout; every request carries a
/// deadline of its own (the server client's short one does not suit a manifest).
/// </summary>
internal sealed class UpdateClient : IDisposable
{
    public const int InfoTimeoutSeconds = 15;
    public const int ManifestTimeoutSeconds = 60;
    public const long MaxManifestJsonBytes = 64L * 1024 * 1024;

    /// <summary>Per-request deadlines; the self-check shortens them.</summary>
    public int InfoTimeout { get; set; } = InfoTimeoutSeconds;
    public int ManifestTimeout { get; set; } = ManifestTimeoutSeconds;

    /// <summary>Deadline for the headers of a file range, and the longest a body may go without a single byte; the self-check shortens them.</summary>
    public int RangeHeaderTimeout { get; set; } = 60;
    public int StallTimeout { get; set; } = 30;

    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public UpdateClient(string baseUrl, HttpMessageHandler? handler = null)
    {
        _baseUrl = baseUrl.EndsWith("/") ? baseUrl : baseUrl + "/";
        _http = handler != null
            ? new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan }
            : new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public void Dispose() => _http.Dispose();

    private static ServerAnswer Map(HttpStatusCode code)
    {
        switch ((int)code)
        {
            case 401: return ServerAnswer.Unauthorized;
            case 403: return ServerAnswer.Forbidden;
            case 404: return ServerAnswer.NotFound;
            case 409:
            case 503: return ServerAnswer.Busy;
            case 410: return ServerAnswer.Gone;
            case 429: return ServerAnswer.RateLimited;
            default: return ServerAnswer.Bad;
        }
    }

    private async Task<(ServerAnswer Answer, byte[]? Body)> GetAsync(string path, string token, int timeoutSeconds, long maxBytes, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (Map(resp.StatusCode), null);
            // Reading the body does not observe the token on .NET Framework: disposing the response on cancel/timeout is what aborts a server that sent headers and went quiet.
            using (cts.Token.Register(() => { try { resp.Dispose(); } catch (Exception) { } }))
            {
                var read = ReadBodyAsync(resp, maxBytes, cts.Token);
                var gone = Task.Delay(System.Threading.Timeout.Infinite, cts.Token);
                if (await Task.WhenAny(read, gone).ConfigureAwait(false) != read)
                {
                    _ = read.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    cts.Token.ThrowIfCancellationRequested();
                }
                var body = await read.ConfigureAwait(false);
                return body == null ? (ServerAnswer.Bad, null) : (ServerAnswer.Ok, body);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // a deadline that expired (or a connection that failed) reads as "cannot reach the server"
            return (ServerAnswer.Offline, null);
        }
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpResponseMessage resp, long maxBytes, CancellationToken token)
    {
        using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(chunk, 0, chunk.Length, token).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > maxBytes) return null;
        }
        return buffer.ToArray();
    }

    public async Task<InfoResult> GetInfoAsync(uint appId, string token, CancellationToken ct)
    {
        var (answer, body) = await GetAsync("api/updates/" + appId + "/info", token, InfoTimeout, 1024 * 1024, ct).ConfigureAwait(false);
        var result = new InfoResult { Answer = answer };
        if (answer != ServerAnswer.Ok || body == null) return result;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            string Str(string n) => r.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";
            result.State = Str("state");
            result.ManifestId = Str("manifestId");
            result.Message = Str("message");
            result.IndexStale = r.TryGetProperty("indexStale", out var stale) && stale.ValueKind == JsonValueKind.True;
            if (r.TryGetProperty("clientVersion", out var cv) && cv.ValueKind == JsonValueKind.Number && cv.TryGetUInt32(out var v)) result.ClientVersion = v;
            if (r.TryGetProperty("buildId", out var bi))
            {
                if (bi.ValueKind == JsonValueKind.Number && bi.TryGetUInt64(out var bn)) result.BuildId = bn;
                else if (bi.ValueKind == JsonValueKind.String && ulong.TryParse(bi.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bs)) result.BuildId = bs;
            }
            if (r.TryGetProperty("largestFileBytes", out var lf) && lf.ValueKind == JsonValueKind.Number && lf.TryGetInt64(out var lb)) result.LargestFileBytes = lb;
            if (r.TryGetProperty("totalBytes", out var tb) && tb.ValueKind == JsonValueKind.Number) result.TotalBytes = tb.GetInt64();
            if (r.TryGetProperty("fileCount", out var fc) && fc.ValueKind == JsonValueKind.Number) result.FileCount = fc.GetInt32();
            if (r.TryGetProperty("steam", out var st) && st.ValueKind == JsonValueKind.Object) result.Steam = SteamInfo.Parse(st, result.BuildId);
        }
        catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException || ex is FormatException)
        {
            result.Answer = ServerAnswer.Bad;
        }
        return result;
    }

    public async Task<ManifestResult> GetManifestAsync(uint appId, string manifestId, string token, CancellationToken ct)
    {
        var (answer, body) = await GetAsync("api/updates/" + appId + "/manifest/" + Uri.EscapeDataString(manifestId), token, ManifestTimeout, MaxManifestJsonBytes, ct).ConfigureAwait(false);
        var result = new ManifestResult { Answer = answer };
        if (answer != ServerAnswer.Ok || body == null) return result;
        if (!ClientManifest.TryParse(body, out var manifest, out var error) || manifest == null)
        {
            result.Answer = ServerAnswer.Bad;
            result.Error = error;
            return result;
        }
        if (!string.Equals(manifest.ManifestId, manifestId, StringComparison.Ordinal))
        {
            result.Answer = ServerAnswer.Gone;
            return result;
        }
        result.Manifest = manifest;
        return result;
    }

    /// <summary>
    /// GET of one byte range of a file of the published manifest. Cancelling (the caller's token) or a body that stays silent for
    /// <see cref="StallTimeout"/> disposes the response, which is what really aborts the socket on .NET Framework.
    /// </summary>
    public async Task<RangeResponse> OpenRangeAsync(uint appId, string manifestId, string path, long start, long end, string token, CancellationToken ct)
    {
        var url = _baseUrl + "api/updates/" + appId + "/file?manifest=" + Uri.EscapeDataString(manifestId) + "&path=" + Uri.EscapeDataString(path);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(RangeHeaderTimeout));
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Range = new RangeHeaderValue(start, end);
        HttpResponseMessage? resp = null;
        try
        {
            var send = _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var gone = Task.Delay(System.Threading.Timeout.Infinite, cts.Token);
            if (await Task.WhenAny(send, gone).ConfigureAwait(false) != send)
            {
                _ = send.ContinueWith(t => { var ignored = t.Exception; if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose(); }, TaskContinuationOptions.ExecuteSynchronously);
                ct.ThrowIfCancellationRequested();
                return new RangeResponse(ServerAnswer.Offline, null, StallTimeout, ct);
            }
            resp = await send.ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.PartialContent)
            {
                var answer = Map(resp.StatusCode);
                var status = (int)resp.StatusCode;
                var served = "";
                try { if (resp.Headers.TryGetValues("X-Content-Manifest", out var vals)) served = vals.FirstOrDefault() ?? ""; } catch (Exception) { }
                resp.Dispose();
                return new RangeResponse(answer, null, StallTimeout, ct, null, status, served);
            }
            var range = resp.Content.Headers.ContentRange;
            if (range == null || range.From != start || range.To != end || resp.Content.Headers.ContentLength != end - start + 1)
            {
                resp.Dispose();
                return new RangeResponse(ServerAnswer.Bad, null, StallTimeout, ct);
            }
            var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return new RangeResponse(ServerAnswer.Ok, resp, StallTimeout, ct, stream);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            resp?.Dispose();
            throw;
        }
        catch (Exception)
        {
            resp?.Dispose();
            return new RangeResponse(ServerAnswer.Offline, null, StallTimeout, ct);
        }
        finally
        {
            req.Dispose();
        }
    }
}

/// <summary>The body of one range request. <see cref="ReadAsync"/> returns 0 at the end, throws on a stall or a broken connection.</summary>
internal sealed class RangeResponse : IDisposable
{
    private readonly HttpResponseMessage? _resp;
    private readonly Stream? _stream;
    private readonly int _stallSeconds;
    private readonly CancellationToken _ct;

    public RangeResponse(ServerAnswer answer, HttpResponseMessage? resp, int stallSeconds, CancellationToken ct, Stream? stream = null, int status = 0, string served = "")
    {
        Answer = answer;
        Status = status;
        ServedManifest = served;
        _resp = resp;
        _stream = stream;
        _stallSeconds = stallSeconds;
        _ct = ct;
    }

    public ServerAnswer Answer { get; }
    /// <summary>The HTTP status of a refused range (409 and 503 both map to Busy); 0 when there was none.</summary>
    public int Status { get; }
    /// <summary>The manifest id the server named in X-Content-Manifest on a refusal; empty when it did not.</summary>
    public string ServedManifest { get; }

    public async Task<int> ReadAsync(byte[] buffer, int offset, int count)
    {
        if (_stream == null || _resp == null) throw new InvalidOperationException("no body");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_stallSeconds));
        using (cts.Token.Register(() => { try { _resp.Dispose(); } catch (Exception) { } }))
        {
            var read = _stream.ReadAsync(buffer, offset, count, cts.Token);
            var gone = Task.Delay(System.Threading.Timeout.Infinite, cts.Token);
            if (await Task.WhenAny(read, gone).ConfigureAwait(false) != read)
            {
                _ = read.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                _ct.ThrowIfCancellationRequested();
                throw new TimeoutException("the server stopped sending data");
            }
            return await read.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        try { _resp?.Dispose(); } catch (Exception) { }
    }
}
