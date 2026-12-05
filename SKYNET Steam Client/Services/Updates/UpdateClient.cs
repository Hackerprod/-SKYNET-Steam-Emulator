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
            if (r.TryGetProperty("clientVersion", out var cv) && cv.ValueKind == JsonValueKind.Number && cv.TryGetUInt32(out var v)) result.ClientVersion = v;
            if (r.TryGetProperty("buildId", out var bi))
            {
                if (bi.ValueKind == JsonValueKind.Number && bi.TryGetUInt64(out var bn)) result.BuildId = bn;
                else if (bi.ValueKind == JsonValueKind.String && ulong.TryParse(bi.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bs)) result.BuildId = bs;
            }
            if (r.TryGetProperty("largestFileBytes", out var lf) && lf.ValueKind == JsonValueKind.Number && lf.TryGetInt64(out var lb)) result.LargestFileBytes = lb;
            if (r.TryGetProperty("totalBytes", out var tb) && tb.ValueKind == JsonValueKind.Number) result.TotalBytes = tb.GetInt64();
            if (r.TryGetProperty("fileCount", out var fc) && fc.ValueKind == JsonValueKind.Number) result.FileCount = fc.GetInt32();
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
                resp.Dispose();
                return new RangeResponse(answer, null, StallTimeout, ct);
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

    public RangeResponse(ServerAnswer answer, HttpResponseMessage? resp, int stallSeconds, CancellationToken ct, Stream? stream = null)
    {
        Answer = answer;
        _resp = resp;
        _stream = stream;
        _stallSeconds = stallSeconds;
        _ct = ct;
    }

    public ServerAnswer Answer { get; }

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
