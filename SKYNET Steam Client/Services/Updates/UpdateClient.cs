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
    public const long MaxManifestJsonBytes = 256L * 1024 * 1024;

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
            using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, 0, chunk.Length, cts.Token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > maxBytes) return (ServerAnswer.Bad, null);
            }
            return (ServerAnswer.Ok, buffer.ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (ServerAnswer.Offline, null);
        }
    }

    public async Task<InfoResult> GetInfoAsync(uint appId, string token, CancellationToken ct)
    {
        var (answer, body) = await GetAsync("api/updates/" + appId + "/info", token, InfoTimeoutSeconds, 1024 * 1024, ct).ConfigureAwait(false);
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
        var (answer, body) = await GetAsync("api/updates/" + appId + "/manifest/" + Uri.EscapeDataString(manifestId), token, ManifestTimeoutSeconds, MaxManifestJsonBytes, ct).ConfigureAwait(false);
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
}
