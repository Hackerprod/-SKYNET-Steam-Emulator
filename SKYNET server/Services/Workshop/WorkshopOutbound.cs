using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace SKYNET_server.Services.Workshop;

public sealed class WorkshopRemoteDetails
{
    public ulong PublishedFileId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public uint TimeUpdated { get; init; }
    public string PreviewUrl { get; init; } = string.Empty;
    public string Tags { get; init; } = string.Empty;
    public long FileSize { get; init; }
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

/// <summary>Metadata for one item from the public details endpoint; null on any failure (the admin then edits the fields by hand).</summary>
public sealed class WorkshopMetadataClient
{
    private readonly HttpClient _http;

    public WorkshopMetadataClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? WorkshopOutbound.CreateHandler(), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task<WorkshopRemoteDetails?> GetDetailsAsync(ulong id, CancellationToken cancellationToken = default)
    {
        var uri = new Uri("https://" + WorkshopOutbound.ApiHost + WorkshopOutbound.DetailsPath);
        if (!WorkshopOutbound.IsAllowedDetailsUri(uri))
        {
            return null;
        }

        try
        {
            using var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("itemcount", "1"),
                new KeyValuePair<string, string>("publishedfileids[0]", WorkshopConstants.FormatId(id))
            });
            using var response = await _http.PostAsync(uri, content, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null; // includes every redirect
            }

            var body = await ReadCappedAsync(response, 512 * 1024, cancellationToken).ConfigureAwait(false);
            if (body == null)
            {
                return null;
            }

            using var document = JsonDocument.Parse(body);
            var details = document.RootElement.GetProperty("response").GetProperty("publishedfiledetails")[0];
            if (Number(details, "result") != 1 || Number(details, "consumer_appid") != WorkshopConstants.AllowedApp ||
                Number(details, "publishedfileid") != (long)id)
            {
                return null;
            }

            var tags = new List<string>();
            if (details.TryGetProperty("tags", out var tagArray) && tagArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tagArray.EnumerateArray())
                {
                    if (tag.TryGetProperty("tag", out var text) && text.ValueKind == JsonValueKind.String)
                    {
                        tags.Add(text.GetString()!);
                    }
                }
            }

            return new WorkshopRemoteDetails
            {
                PublishedFileId = id,
                Title = Text(details, "title"),
                Description = Text(details, "description"),
                TimeUpdated = (uint)Math.Clamp(Number(details, "time_updated"), 0, uint.MaxValue),
                PreviewUrl = Text(details, "preview_url"),
                Tags = string.Join(",", tags),
                FileSize = Number(details, "file_size")
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or IOException)
        {
            return null;
        }
    }

    /// <summary>Downloads the preview image when the URL passes the allowlist; png/jpeg by content type AND magic bytes, 2 MB cap.</summary>
    public async Task<byte[]?> GetPreviewAsync(string url, long maxBytes, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !WorkshopOutbound.IsAllowedPreviewUri(uri))
        {
            return null;
        }

        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (response.StatusCode != HttpStatusCode.OK || (type != "image/png" && type != "image/jpeg"))
            {
                return null;
            }

            var bytes = await ReadCappedAsync(response, maxBytes, cancellationToken).ConfigureAwait(false);
            if (bytes == null || bytes.Length < 8)
            {
                return null;
            }

            var png = bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
            var jpg = bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
            return (type == "image/png" && png) || (type == "image/jpeg" && jpg) ? bytes : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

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

    private static long Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return -1;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out var n) ? n : -1,
            JsonValueKind.String => long.TryParse(value.GetString(), out var s) ? s : -1,
            _ => -1
        };
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
}
