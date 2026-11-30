using SKYNET.Iface;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamHTTP (STEAMHTTP_INTERFACE_VERSION001..003): no real network access, like the legacy SteamHTTP.cs. The SDR config fetch is answered from
/// our own config, two web API paths that games poll for event and league data get the legacy empty-result bodies, Valve web API paths (/webapi/...) are answered by the server when it serves them, every other URL gets 200 "{}".
/// Responses carry the Content-Type and Content-Length headers the legacy generated.
/// SetCookie, ReleaseCookieContainer and GetHTTPStreamingResponseBodyData answer true (the default branch of Call).
/// </summary>
internal static class Http
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var m = row.Name;
        return Handled.Contains(m) ? (o, r) => Call(m, r, o.Gs) : null;
    }

    private sealed class Req
    {
        public string Url = ""; public int Method; public ulong Ctx; public byte[] Body = new byte[0];
        public byte[] PostBody = new byte[0]; public string PostType = "";
        public volatile bool Done;   // the response (body and headers) exists only once the request completed
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Req> Reqs = new System.Collections.Concurrent.ConcurrentDictionary<uint, Req>();
    private static int _h = 100;
    private const int CompletedId = 2101;   // HTTPRequestCompleted_t

    public static readonly HashSet<string> Handled = new HashSet<string>
    {
        "CreateHTTPRequest", "SendHTTPRequest", "SendHTTPRequestAndStreamResponse", "GetHTTPResponseBodySize", "GetHTTPResponseBodyData", "ReleaseHTTPRequest",
        "SetHTTPRequestContextValue", "SetHTTPRequestNetworkActivityTimeout", "SetHTTPRequestHeaderValue", "SetHTTPRequestGetOrPostParameter", "SetHTTPRequestUserAgentInfo",
        "SetHTTPRequestRequiresVerifiedCertificate", "SetHTTPRequestAbsoluteTimeoutMS", "SetHTTPRequestCookieContainer", "SetHTTPRequestRawPostBody",
        "PrioritizeHTTPRequest", "DeferHTTPRequest", "GetHTTPResponseHeaderSize", "GetHTTPResponseHeaderValue", "GetHTTPRequestWasTimedOut",
        "GetHTTPDownloadProgressPct", "SetCookie", "ReleaseCookieContainer", "GetHTTPStreamingResponseBodyData",
    };

    /// <summary>Local response body for a URL (the legacy BuildLocalResponseBody).</summary>
    internal static string BodyFor(string url)
    {
        if (string.IsNullOrEmpty(url)) return "{}";
        if (url.IndexOf("ISteamApps/GetSDRConfig", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            try { return SdrConfig.Json; } catch (Exception ex) { Log.W("SDR config build failed: " + ex.Message); return "{}"; }
        }
        // two web API paths that games poll: the legacy answered them with these empty results
        if (url.IndexOf("events/ajaxgetpartnereventspageable", StringComparison.OrdinalIgnoreCase) >= 0)
            return "{\"success\":1,\"events\":[],\"results_html\":\"\",\"last_time\":0,\"more_events\":false,\"total_count\":0}";
        if (url.IndexOf("proregistration/getdpcdata", StringComparison.OrdinalIgnoreCase) >= 0)
            return "{\"success\":true,\"leagues\":[],\"teams\":[],\"players\":[]}";
        // Valve web API calls (paths under /webapi/) are answered by the server when it serves them, otherwise with the same empty object
        if (IsServerAnswered(url))
        {
            var b = Srv.WebApi(url);
            if (b != null) return b;
        }
        return "{}";
    }

    /// <summary>An absolute http(s) URL whose path, with repeated slashes collapsed, starts with /webapi/ (the host does not matter).</summary>
    private static bool IsServerAnswered(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) return false;
        var path = System.Text.RegularExpressions.Regex.Replace(u.AbsolutePath, "/{2,}", "/");
        return path.StartsWith("/webapi/", StringComparison.OrdinalIgnoreCase);
    }

    public static long Call(string m, long[] r, bool gs = false)
    {
        switch (m)
        {
            case "CreateHTTPRequest":
            {
                var h = (uint)Interlocked.Increment(ref _h);
                Reqs[h] = new Req { Method = (int)r[1], Url = N.ReadStr(r[2]) };
                Log.W("HTTP create " + h + " " + Reqs[h].Url);
                return h;
            }
            case "SetHTTPRequestContextValue": { if (Reqs.TryGetValue((uint)r[1], out var q)) q.Ctx = (ulong)r[2]; return 1; }
            case "SetHTTPRequestRawPostBody":   // (h, contentType, body, len)
            {
                if (!Reqs.TryGetValue((uint)r[1], out var q)) return 0;
                var b = new byte[(int)Math.Min((uint)r[4], 1 << 24)];
                if (b.Length > 0 && r[3] != 0) Marshal.Copy((IntPtr)r[3], b, 0, b.Length);
                q.PostBody = b; q.PostType = N.ReadStr(r[2]);
                return 1;
            }
            case "SendHTTPRequest": case "SendHTTPRequestAndStreamResponse": return Send((uint)r[1], (IntPtr)r[2], gs);
            case "GetHTTPResponseBodySize":
            {
                if (!Reqs.TryGetValue((uint)r[1], out var q) || !q.Done || r[2] == 0) return 0;
                var body = q.Body; Marshal.WriteInt32((IntPtr)r[2], body.Length); return 1;
            }
            case "GetHTTPResponseBodyData":
            {
                if (!Reqs.TryGetValue((uint)r[1], out var q) || !q.Done || r[2] == 0) return 0;
                var body = q.Body; if ((uint)r[3] < body.Length) return 0;
                Marshal.Copy(body, 0, (IntPtr)r[2], body.Length); return 1;
            }
            case "GetHTTPResponseHeaderSize":   // (h, name, uint* size)
            {
                string? v = null;
                var ok = Reqs.TryGetValue((uint)r[1], out var q) && q.Done && (v = ResponseHeader(q, N.ReadStr(r[2]))) != null;
                if (r[3] != 0) Marshal.WriteInt32((IntPtr)r[3], ok ? System.Text.Encoding.UTF8.GetByteCount(v!) + 1 : 0);
                return ok ? 1 : 0;
            }
            case "GetHTTPResponseHeaderValue":  // (h, name, buf, size)
            {
                string? v = null;
                if (!Reqs.TryGetValue((uint)r[1], out var q) || !q.Done || (v = ResponseHeader(q, N.ReadStr(r[2]))) == null) return 0;
                var b = System.Text.Encoding.UTF8.GetBytes(v);
                if (r[3] == 0 || (uint)r[4] < b.Length + 1) return 0;
                Marshal.Copy(b, 0, (IntPtr)r[3], b.Length); Marshal.WriteByte((IntPtr)r[3], b.Length, 0); return 1;
            }
            case "ReleaseHTTPRequest": Reqs.TryRemove((uint)r[1], out _); return 1;
            case "GetHTTPRequestWasTimedOut": if (r[2] != 0) Marshal.WriteByte((IntPtr)r[2], 0); return 1;
            case "GetHTTPDownloadProgressPct": if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], BitConverter.ToInt32(BitConverter.GetBytes(100f), 0)); return 1;
            default: return 1;   // the other Set* calls
        }
    }

    /// <summary>The headers the legacy generated for every local response.</summary>
    private static string? ResponseHeader(Req q, string name)
    {
        if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase)) return "application/json; charset=utf-8";
        if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)) return q.Body.Length.ToString();
        return null;
    }

    private static long Send(uint h, IntPtr pCall, bool gs)
    {
        if (!Reqs.TryGetValue(h, out var q)) return 0;
        q.Done = false;
        var call = Hub.NewCall(gs);
        if (pCall != IntPtr.Zero) Marshal.WriteInt64(pCall, (long)call);
        var url = q.Url; var ctx = q.Ctx; var t0 = Environment.TickCount;
        Log.W("HTTP send " + h + " url=" + url + " call=" + call);
        // The response exists only when the request completes, as on Steam: the body (the SDR config may need a server round trip) is built here, off the caller's thread,
        // and the call always completes, with an empty JSON object if anything fails.
        ThreadPool.QueueUserWorkItem(q0 =>
        {
            byte[] body;
            try { body = System.Text.Encoding.UTF8.GetBytes(BodyFor(url)); }
            catch (Exception ex) { Log.W("HTTP body failed: " + ex.Message); body = System.Text.Encoding.UTF8.GetBytes("{}"); }
            var rest = 250 - unchecked(Environment.TickCount - t0);
            Task.Delay(rest > 0 ? rest : 0).ContinueWith(_ => Complete(h, q, call, ctx, body), TaskScheduler.Default);
        });
        return 1;
    }

    private static void Complete(uint h, Req q, ulong call, ulong ctx, byte[] body)
    {
        try
        {
            var d = new byte[32];                               // HTTPRequestCompleted_t (pack 8): hRequest@0, ctx@8, success@16, status@20, bodySize@24
            BitConverter.GetBytes(h).CopyTo(d, 0); BitConverter.GetBytes(ctx).CopyTo(d, 8); d[16] = 1;
            BitConverter.GetBytes(200).CopyTo(d, 20); BitConverter.GetBytes((uint)body.Length).CopyTo(d, 24);
            q.Body = body; q.Done = true;                       // before the completion: that is what makes the response readable
            Log.W("HTTP done " + h + " body=" + body.Length + " call=" + call);
            Hub.CompleteCall(call, CompletedId, d);
        }
        catch (Exception ex) { Log.W("HTTP completion failed: " + ex.Message); }
    }
}
