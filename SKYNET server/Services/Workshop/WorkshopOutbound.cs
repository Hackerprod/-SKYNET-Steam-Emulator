using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SKYNET_server.Services.Workshop;

public sealed class WorkshopRemoteDetails
{
    public ulong PublishedFileId { get; init; }
    /// <summary>Already sanitised (code-point safe, byte-capped, no bidi/control characters); the description has its BBCode stripped.</summary>
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public uint TimeCreated { get; init; }
    public uint TimeUpdated { get; init; }
    public string PreviewUrl { get; init; } = string.Empty;
    public string Tags { get; init; } = string.Empty;
    /// <summary>Steam's own file size (display only; the package size is what the download check uses).</summary>
    public long FileSize { get; init; }
    public ulong CreatorSteamId { get; init; }
    public uint Subscriptions { get; init; }
    public uint Favorited { get; init; }
    public uint Views { get; init; }
    public bool Banned { get; init; }
    public int Visibility { get; init; }
}

/// <summary>
/// The only outbound HTTP the Workshop code makes (besides steamcmd itself): the public no-key details call and the preview
/// image that call returns. Strict allowlist, https on 443, no userinfo, no redirects, every connected address must be public.
/// Used only inside the admin action; no URL ever comes from a client.
/// </summary>
public static class WorkshopOutbound
{
    public const string ApiHost = "api.steampowered.com";
    public const string DetailsPath = "/ISteamRemoteStorage/GetPublishedFileDetails/v1/";

    // Exact suffixes (and the one exact name for akamaihd) a preview URL host may have.
    private static readonly string[] PreviewHostSuffixes = { ".steamusercontent.com", ".steamstatic.com", ".steamcdn-a.akamaihd.net" };
    private static readonly string[] PreviewHostExact = { "steamuserimages-a.akamaihd.net", "steamcdn-a.akamaihd.net" };

    public static bool IsAllowedDetailsUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && string.IsNullOrEmpty(uri.UserInfo) &&
        string.Equals(uri.IdnHost, ApiHost, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.AbsolutePath, DetailsPath, StringComparison.Ordinal);

    public static bool IsAllowedPreviewUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return PreviewHostExact.Contains(host) || PreviewHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal));
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
            {
                return false;
            }

            var v6 = address.GetAddressBytes();
            if ((v6[0] & 0xFE) == 0xFC)
            {
                return false; // unique local fc00::/7
            }

            if (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0D && v6[3] == 0xB8)
            {
                return false; // documentation 2001:db8::/32
            }

            var zeros4to11 = v6.Skip(4).Take(8).All(x => x == 0);
            // NAT64 64:ff9b::/96 (embedded IPv4 is checked) and the local-use 64:ff9b:1::/48 (refused).
            if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xFF && v6[3] == 0x9B)
            {
                if (v6[4] == 0x00 && v6[5] == 0x01)
                {
                    return false;
                }

                return zeros4to11 ? IsPublicAddress(new IPAddress(v6[12..16])) : true;
            }

            // 6to4 2002::/16 carries the IPv4 in bytes 2..5.
            if (v6[0] == 0x20 && v6[1] == 0x02)
            {
                return IsPublicAddress(new IPAddress(v6[2..6]));
            }

            // IPv4-compatible ::/96.
            if (v6.Take(12).All(x => x == 0))
            {
                return IsPublicAddress(new IPAddress(v6[12..16]));
            }

            return true;
        }

        var b = address.GetAddressBytes();
        return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 ||
                 (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                 (b[0] == 169 && b[1] == 254) ||
                 (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                 (b[0] == 192 && b[1] == 168) ||
                 (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) ||
                 (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||
                 (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
                 (b[0] == 203 && b[1] == 0 && b[2] == 113));
    }

    /// <summary>Handler that never follows redirects and refuses to connect to a non-public address (checked on the connected IP).</summary>
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0 || addresses.Any(a => !IsPublicAddress(a)))
            {
                throw new IOException("host resolves to a non-public address");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(addresses[0], context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };
}


/// <summary>What the details call produced: the item, or the reason there is none (short text, safe to show the admin).</summary>
public sealed class WorkshopDetailsResult
{
    public WorkshopRemoteDetails? Details { get; init; }
    public string Reason { get; init; } = string.Empty;
}

/// <summary>What the preview download produced: png/jpeg bytes, or the reason there are none.</summary>
public sealed class WorkshopPreviewResult
{
    public byte[]? Bytes { get; init; }
    public string Extension { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}

/// <summary>Metadata for one item from the public details endpoint; no result means the admin edits the fields by hand.</summary>
public sealed class WorkshopMetadataClient
{
    public const int MaxDetailsBytes = 512 * 1024;
    private readonly HttpClient _http;

    public WorkshopMetadataClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? WorkshopOutbound.CreateHandler(), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task<WorkshopRemoteDetails?> GetDetailsAsync(ulong id, CancellationToken cancellationToken = default) =>
        (await FetchDetailsAsync(id, cancellationToken).ConfigureAwait(false)).Details;

    public async Task<WorkshopDetailsResult> FetchDetailsAsync(ulong id, CancellationToken outer = default)
    {
        // HttpClient.Timeout covers the headers only; this bounds the whole exchange including the body.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(outer);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var cancellationToken = limit.Token;
        var uri = new Uri("https://" + WorkshopOutbound.ApiHost + WorkshopOutbound.DetailsPath);
        if (!WorkshopOutbound.IsAllowedDetailsUri(uri))
        {
            return Fail("the details address is not allowed");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("itemcount", "1"),
                    new KeyValuePair<string, string>("publishedfileids[0]", WorkshopConstants.FormatId(id))
                })
            };
            // Headers first: the body is read in bounded pieces below, so a chunked answer without Content-Length cannot fill memory.
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return Fail($"Steam answered HTTP {(int)response.StatusCode}");
            }

            var body = await ReadCappedAsync(response, MaxDetailsBytes, cancellationToken).ConfigureAwait(false);
            if (body == null)
            {
                return Fail("Steam's answer was larger than the limit");
            }

            // Invalid UTF-8 becomes U+FFFD here instead of failing the whole answer.
            var text = new UTF8Encoding(false, false).GetString(body);
            using var document = JsonDocument.Parse(text);
            var details = document.RootElement.GetProperty("response").GetProperty("publishedfiledetails")[0];
            var result = Number(details, "result");
            if (result == 9)
            {
                return Fail("Steam does not know this item");
            }

            if (result != 1 || Number(details, "publishedfileid") != (long)id)
            {
                return Fail("Steam's answer does not describe this item");
            }

            // Steam's real field is consumer_app_id; the old spelling is still accepted.
            var app = Number(details, "consumer_app_id");
            if (app < 0)
            {
                app = Number(details, "consumer_appid");
            }

            if (app != WorkshopConstants.AllowedApp)
            {
                return Fail("not a Dota 2 item");
            }

            var tags = new List<string>();
            if (details.TryGetProperty("tags", out var tagArray) && tagArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tagArray.EnumerateArray().Take(200))
                {
                    if (tag.ValueKind == JsonValueKind.Object && tag.TryGetProperty("tag", out var tagText))
                    {
                        var value = ReadString(tagText);
                        if (value.Length > 0)
                        {
                            tags.Add(value);
                        }
                    }
                }
            }

            return new WorkshopDetailsResult
            {
                Details = new WorkshopRemoteDetails
                {
                    PublishedFileId = id,
                    Title = WorkshopMetaText.Sanitize(Text(details, "title"), WorkshopMetaText.TitleBytes, false),
                    Description = WorkshopMetaText.Sanitize(Text(details, "description"), WorkshopMetaText.DescriptionBytes, true, stripBBCode: true),
                    TimeCreated = Clamp32(Number(details, "time_created")),
                    TimeUpdated = Clamp32(Number(details, "time_updated")),
                    PreviewUrl = Text(details, "preview_url"),
                    Tags = WorkshopMetaText.SanitizeTags(tags),
                    FileSize = Math.Max(0, Number(details, "file_size")),
                    CreatorSteamId = (ulong)Math.Max(0, Number(details, "creator")),
                    Subscriptions = Clamp32(Number(details, "subscriptions")),
                    Favorited = Clamp32(Number(details, "favorited")),
                    Views = Clamp32(Number(details, "views")),
                    Banned = Number(details, "banned") == 1,
                    Visibility = (int)Math.Clamp(Number(details, "visibility"), 0, 3)
                }
            };
        }
        catch (OperationCanceledException)
        {
            return Fail("no network answer in time");
        }
        catch (HttpRequestException)
        {
            return Fail("no network");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or IOException)
        {
            return Fail("Steam's answer could not be read");
        }
    }

    /// <summary>Downloads the preview image when the URL passes the allowlist; png/jpeg by content type, magic bytes AND header (dimensions), 2 MB cap.</summary>
    public async Task<byte[]?> GetPreviewAsync(string url, long maxBytes, CancellationToken cancellationToken = default) =>
        (await FetchPreviewAsync(url, maxBytes, cancellationToken).ConfigureAwait(false)).Bytes;

    public async Task<WorkshopPreviewResult> FetchPreviewAsync(string url, long maxBytes, CancellationToken outer = default)
    {
        // HttpClient.Timeout covers the headers only; this bounds the whole exchange including the body.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(outer);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var cancellationToken = limit.Token;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !WorkshopOutbound.IsAllowedPreviewUri(uri))
        {
            return new WorkshopPreviewResult { Reason = "preview skipped: the address is not on the allowed list" };
        }

        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return new WorkshopPreviewResult { Reason = $"preview skipped: the image host answered HTTP {(int)response.StatusCode}" };
            }

            var type = response.Content.Headers.ContentType?.MediaType;
            if (type == "image/gif" || type == "image/webp")
            {
                return new WorkshopPreviewResult { Reason = $"preview skipped: the image is {type[6..].ToUpperInvariant()}, only png/jpeg are kept" };
            }

            if (type != "image/png" && type != "image/jpeg")
            {
                return new WorkshopPreviewResult { Reason = "preview skipped: not a png or jpeg image" };
            }

            var bytes = await ReadCappedAsync(response, maxBytes, cancellationToken).ConfigureAwait(false);
            if (bytes == null)
            {
                return new WorkshopPreviewResult { Reason = "preview skipped: over the " + (maxBytes >= 1024 * 1024 ? $"{maxBytes / (1024 * 1024)} MB" : $"{maxBytes} byte") + " cap" };
            }

            var reject = WorkshopImageHeader.Reject(bytes, out var extension);
            if (reject != null)
            {
                return new WorkshopPreviewResult { Reason = "preview skipped: " + reject };
            }

            // The declared type and the real bytes must agree.
            if ((type == "image/png") != (extension == "png"))
            {
                return new WorkshopPreviewResult { Reason = "preview skipped: the content type does not match the image" };
            }

            return new WorkshopPreviewResult { Bytes = bytes, Extension = extension };
        }
        catch (OperationCanceledException)
        {
            return new WorkshopPreviewResult { Reason = "preview skipped: no answer in time" };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new WorkshopPreviewResult { Reason = "preview skipped: no network" };
        }
    }

    private static WorkshopDetailsResult Fail(string reason) => new() { Reason = reason };

    // Reads at most maxBytes: with Content-Length above the cap nothing is read; without it (chunked) the count is enforced while reading.
    private static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > maxBytes)
            {
                return null;
            }
        }

        return buffer.ToArray();
    }

    private static uint Clamp32(long value) => (uint)Math.Clamp(value, 0, uint.MaxValue);

    private static long Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return -1;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return value.TryGetInt64(out var n) ? n : -1;
            case JsonValueKind.String:
                var text = ReadString(value);
                return long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : -1;
            default:
                return -1;
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? ReadString(value) : string.Empty;

    /// <summary>A JSON string; an escaped lone surrogate (which makes GetString throw) becomes U+FFFD for that field only.</summary>
    private static string ReadString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        try
        {
            return value.GetString() ?? string.Empty;
        }
        catch (InvalidOperationException)
        {
            return WorkshopMetaText.FixSurrogates(DecodeRawJsonString(value.GetRawText()));
        }
    }

    private static string DecodeRawJsonString(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        var end = raw.Length - 1; // the closing quote
        for (var i = 1; i < end; i++)
        {
            var c = raw[i];
            if (c != '\\' || i + 1 >= end)
            {
                builder.Append(c);
                continue;
            }

            var next = raw[++i];
            switch (next)
            {
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'b': builder.Append('\b'); break;
                case 'f': builder.Append('\f'); break;
                case 'u' when i + 4 < raw.Length && ushort.TryParse(raw.AsSpan(i + 1, 4), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var code):
                    builder.Append((char)code);
                    i += 4;
                    break;
                default: builder.Append(next); break;
            }
        }

        return builder.ToString();
    }
}
