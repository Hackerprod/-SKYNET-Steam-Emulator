using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace SKYNET_server.Services.Networking;

/// <summary>An HTTP/1.1 response as it goes on the wire: the head bytes, the final header list, the status text and the body that is actually sent.</summary>
internal sealed record WireResponse(byte[] Head, List<string[]> Headers, string Reason, byte[] Body);

/// <summary>
/// Builds the response of a backend module. The module owns status, body and headers such as <c>Content-Type</c> or <c>ETag</c>; the relay owns
/// the framing: <c>Content-Length</c>, <c>Transfer-Encoding</c> and <c>Connection</c> of the module are replaced, <c>Date</c> is added when missing.
/// A HEAD response and 1xx, 204 and 304 responses carry no body.
/// </summary>
internal static partial class HttpWireWriter
{
    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex Words();

    public static string Reason(int status)
    {
        return Enum.IsDefined(typeof(HttpStatusCode), status) ? Words().Replace(((HttpStatusCode)status).ToString(), " ") : "Status " + status;
    }

    public static WireResponse Build(int status, IEnumerable<string[]> moduleHeaders, byte[] body, bool head, bool close)
    {
        var headers = moduleHeaders
            .Where(h => !h[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && !h[0].Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                && !h[0].Equals("Connection", StringComparison.OrdinalIgnoreCase))
            .Select(h => new[] { h[0], h[1] })
            .ToList();
        var noBody = status is < 200 or 204 or 304;
        if (!noBody)
        {
            headers.Add(["Content-Length", body.Length.ToString()]);
        }

        if (!headers.Any(h => h[0].Equals("Date", StringComparison.OrdinalIgnoreCase)))
        {
            headers.Add(["Date", DateTime.UtcNow.ToString("R")]);
        }

        if (close)
        {
            headers.Add(["Connection", "close"]);
        }

        var reason = Reason(status);
        var text = new StringBuilder("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        foreach (var header in headers)
        {
            text.Append(header[0]).Append(": ").Append(header[1]).Append("\r\n");
        }

        text.Append("\r\n");
        return new WireResponse(Encoding.Latin1.GetBytes(text.ToString()), headers, reason, head || noBody ? [] : body);
    }
}
