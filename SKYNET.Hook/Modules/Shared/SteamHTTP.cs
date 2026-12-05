using SKYNET.Iface;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamHTTP (STEAMHTTP_INTERFACE_VERSION001..003; v001 has 15 slots, v002 and v003 have 25): no real network access, like the legacy SteamHTTP.cs. Each request keeps its full state
/// (method, URL, headers, GET/POST parameters, raw body, timeouts, cookie container) and every Set* call answers like Steam does (false for an unknown handle or a refused value),
/// but nothing is sent anywhere. The SDR config fetch is answered from our own config, two web API paths that games poll for event and league data get the legacy empty-result bodies,
/// Valve web API paths (/webapi/...) are answered by the server when it serves them, every other URL gets 200 "{}". Responses carry the Content-Type and Content-Length headers the legacy generated.
/// The one real exchange: a GET to the SKYNET server's own host and port whose path starts with /api/workshop/items/ or /workshop/preview/ (the public Workshop preview) is fetched from the server
/// on a worker thread (anonymous, no redirects, 10 s, 2 MiB, at most 4 at once): the game then sees the real status, Content-Type/Content-Length and body; a failure completes as an unsuccessful request
/// (timeout: WasTimedOut true). The hook never contacts any other host.
/// Handlers are bound by slot name (Find), so a name that a version's spec does not list is never reached for that version. Cookie containers are valid handles whose cookies are ignored;
/// GetHTTPStreamingResponseBodyData answers true without data (the default branch of Call). Every request is described in the log (headers by name only, never their values).
/// </summary>
internal static class Http
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var m = row.Name;
        return Handled.Contains(m) ? (o, r) => Call(m, r, o.Gs) : null;
    }

    private static readonly string[] MethodNames = { "INVALID", "GET", "HEAD", "POST", "PUT", "DELETE", "OPTIONS", "PATCH" };   // EHTTPMethod
    private static readonly string[] RefusedHeaders = { "Content-Length", "Host", "Connection", "Transfer-Encoding" };

    /// <summary>The state of one request, as the game set it.</summary>
    internal sealed class Req
    {
        public string Url = ""; public int Method; public ulong Ctx;
        public readonly List<KeyValuePair<string, string>> Headers = new List<KeyValuePair<string, string>>();   // in call order, one entry per name
        public readonly List<KeyValuePair<string, string>> Params = new List<KeyValuePair<string, string>>();
        public byte[]? RawBody; public string RawType = "";
        public uint NetworkTimeoutSec, AbsoluteTimeoutMs, CookieContainer; public string UserAgentInfo = ""; public bool VerifiedCertificate = true;
        public volatile bool TimedOut;   // true only when a real exchange with the server ran out of time
        public int Status = 200;         // HTTP status of the completed request (200 for every local answer)
        public volatile Dictionary<string, string>? RespHeaders;   // real response headers of a server exchange; null = the synthetic JSON ones
        public byte[] Body = new byte[0];
        public volatile bool Done;       // the response (body and headers) exists only once the request completed
        public readonly List<string> Apis = new List<string>();   // the API calls the game used on this request, in first-use order

        public bool SetHeader(string name, string value)
        {
            if (name.Length == 0 || RefusedHeaders.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase))) return false;
            var i = Headers.FindIndex(x => string.Equals(x.Key, name, StringComparison.OrdinalIgnoreCase));   // last write wins
            var e = new KeyValuePair<string, string>(name, value);
            if (i >= 0) Headers[i] = e; else Headers.Add(e);
            return true;
        }

        public bool AddParam(string name, string value)
        {
            if (RawBody != null) return false;   // a raw body and parameters exclude each other
            Params.Add(new KeyValuePair<string, string>(name, value));
            return true;
        }

        public bool SetRawBody(string type, byte[] body)
        {
            if (Params.Count != 0) return false;
            RawBody = body; RawType = type;
            return true;
        }

        private string Encoded() => string.Join("&", Params.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

        /// <summary>The URL with the parameters of a GET or HEAD request merged into its query (any other method keeps the URL as given).</summary>
        public string FinalUrl
        {
            get
            {
                if (Params.Count == 0 || (Method != 1 && Method != 2)) return Url;
                var hash = Url.IndexOf('#'); var path = hash < 0 ? Url : Url.Substring(0, hash);
                return path + (path.Contains('?') ? (path.EndsWith("?") || path.EndsWith("&") ? "" : "&") : "?") + Encoded() + (hash < 0 ? "" : Url.Substring(hash));
            }
        }

        /// <summary>The body the request would carry: the raw body, or the parameters of a POST request as a form.</summary>
        public byte[]? SendBody => RawBody ?? (Method == 3 && Params.Count != 0 ? System.Text.Encoding.UTF8.GetBytes(Encoded()) : null);
        public string SendBodyType => RawBody != null ? RawType : Method == 3 && Params.Count != 0 ? "application/x-www-form-urlencoded" : "";
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Req> Reqs = new System.Collections.Concurrent.ConcurrentDictionary<uint, Req>();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, bool> Cookies = new System.Collections.Concurrent.ConcurrentDictionary<uint, bool>();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ApisSeen = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
    private static int _h = 100, _ck = 1000;
    private const int CompletedId = 2101;   // HTTPRequestCompleted_t

    internal static bool TryGet(uint h, out Req q) => Reqs.TryGetValue(h, out q!);

    public static readonly HashSet<string> Handled = new HashSet<string>
    {
        "CreateHTTPRequest", "SendHTTPRequest", "SendHTTPRequestAndStreamResponse", "GetHTTPResponseBodySize", "GetHTTPResponseBodyData", "ReleaseHTTPRequest",
        "SetHTTPRequestContextValue", "SetHTTPRequestNetworkActivityTimeout", "SetHTTPRequestHeaderValue", "SetHTTPRequestGetOrPostParameter", "SetHTTPRequestUserAgentInfo",
        "SetHTTPRequestRequiresVerifiedCertificate", "SetHTTPRequestAbsoluteTimeoutMS", "SetHTTPRequestCookieContainer", "SetHTTPRequestRawPostBody",
        "PrioritizeHTTPRequest", "DeferHTTPRequest", "GetHTTPResponseHeaderSize", "GetHTTPResponseHeaderValue", "GetHTTPRequestWasTimedOut",
        "GetHTTPDownloadProgressPct", "CreateCookieContainer", "SetCookie", "ReleaseCookieContainer", "GetHTTPStreamingResponseBodyData",
    };

    private const int MaxLoggedNames = 16, MaxLoggedUrl = 200;

    /// <summary>At most 16 names, then a count of the rest.</summary>
    private static string Names(IEnumerable<string> names)
    {
        var l = names.ToList();
        return string.Join(",", l.Take(MaxLoggedNames)) + (l.Count > MaxLoggedNames ? ",+" + (l.Count - MaxLoggedNames) + " more" : "");
    }

    /// <summary>A URL for the log: no userinfo, no fragment, query values dropped (only the parameter names stay), length bounded.</summary>
    internal static string LogUrl(string url)
    {
        var hash = url.IndexOf('#'); if (hash >= 0) url = url.Substring(0, hash);
        var q = url.IndexOf('?'); var head = q < 0 ? url : url.Substring(0, q);
        head = System.Text.RegularExpressions.Regex.Replace(head, @"^([A-Za-z][A-Za-z0-9+.\-]*://)[^/]*@", "$1");
        var s = head + (q < 0 ? "" : "?[" + Names(url.Substring(q + 1).Split('&').Where(x => x.Length != 0).Select(x => x.Split('=')[0])) + "]");
        return s.Length > MaxLoggedUrl ? s.Substring(0, MaxLoggedUrl) + "..." : s;
    }

    /// <summary>The log description of a request: method, URL, header and parameter names (never values), body size and content type, timeouts, cookie container and the API calls used.</summary>
    internal static string Describe(uint h, Req q)
    {
        var body = q.SendBody;
        string[] apis; lock (q.Apis) apis = q.Apis.ToArray();
        return h + " " + MethodNames[q.Method] + " " + LogUrl(q.Url)
            + " headers=[" + Names(q.Headers.Select(x => x.Key)) + "] params=[" + Names(q.Params.Select(x => x.Key)) + "]"
            + " body=" + (body?.Length ?? 0) + "B type=" + (q.SendBodyType.Length == 0 ? "-" : q.SendBodyType)
            + " timeout=" + q.NetworkTimeoutSec + "s/" + q.AbsoluteTimeoutMs + "ms cookies=" + q.CookieContainer + " apis=" + string.Join(",", apis);
    }

    /// <summary>Records which API calls the game uses: the first use of each name in this process, and the names used on each request.</summary>
    private static void NoteApi(string m, long[] r)
    {
        if (ApisSeen.TryAdd(m, true)) Log.W("HTTP api first use: " + m);
        if (m != "CreateHTTPRequest" && !m.EndsWith("CookieContainer") && m != "SetCookie" && Reqs.TryGetValue((uint)r[1], out var q))
            lock (q.Apis) if (!q.Apis.Contains(m)) q.Apis.Add(m);
    }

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
        NoteApi(m, r);
        switch (m)
        {
            case "CreateHTTPRequest":   // (method, url)
            {
                var method = (int)r[1]; var url = N.ReadStr(r[2]);
                if (method < 1 || method >= MethodNames.Length || !Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) || u.UserInfo.Length != 0)
                {
                    Log.W("HTTP create refused: method=" + method + " url=" + LogUrl(url));
                    return 0;   // k_HTTPRequestHandleInvalid
                }
                var h = (uint)Interlocked.Increment(ref _h);
                var nq = new Req { Method = method, Url = url }; nq.Apis.Add(m); Reqs[h] = nq;
                Log.W("HTTP create " + h + " " + MethodNames[method] + " " + LogUrl(url));
                return h;
            }
            case "SendHTTPRequest": case "SendHTTPRequestAndStreamResponse": return Send((uint)r[1], (IntPtr)r[2], gs);
            case "ReleaseHTTPRequest": return Reqs.TryRemove((uint)r[1], out _) ? 1 : 0;
            case "CreateCookieContainer": { var c = (uint)Interlocked.Increment(ref _ck); Cookies[c] = true; return c; }   // (allowResponsesToModify); the cookies themselves are ignored
            case "ReleaseCookieContainer": return Cookies.TryRemove((uint)r[1], out _) ? 1 : 0;
            case "SetCookie": return Cookies.ContainsKey((uint)r[1]) ? 1 : 0;   // (container, host, url, cookie)
        }
        if (!Reqs.TryGetValue((uint)r[1], out var q)) return 0;   // every other call takes a request handle
        switch (m)
        {
            case "SetHTTPRequestContextValue": q.Ctx = (ulong)r[2]; return 1;
            case "SetHTTPRequestNetworkActivityTimeout": q.NetworkTimeoutSec = (uint)r[2]; return 1;
            case "SetHTTPRequestAbsoluteTimeoutMS": q.AbsoluteTimeoutMs = (uint)r[2]; return 1;
            case "SetHTTPRequestUserAgentInfo": q.UserAgentInfo = N.ReadStr(r[2]); return 1;
            case "SetHTTPRequestRequiresVerifiedCertificate": q.VerifiedCertificate = (byte)r[2] != 0; return 1;
            case "SetHTTPRequestHeaderValue": return q.SetHeader(N.ReadStr(r[2]), N.ReadStr(r[3])) ? 1 : 0;
            case "SetHTTPRequestGetOrPostParameter": return q.AddParam(N.ReadStr(r[2]), N.ReadStr(r[3])) ? 1 : 0;
            case "SetHTTPRequestCookieContainer":
                if (r[2] != 0 && !Cookies.ContainsKey((uint)r[2])) return 0;
                q.CookieContainer = (uint)r[2]; return 1;
            case "SetHTTPRequestRawPostBody":   // (h, contentType, body, len)
            {
                var b = new byte[(int)Math.Min((uint)r[4], 1 << 24)];
                if (b.Length > 0 && r[3] != 0) Marshal.Copy((IntPtr)r[3], b, 0, b.Length);
                return q.SetRawBody(N.ReadStr(r[2]), b) ? 1 : 0;
            }
            case "GetHTTPResponseBodySize":
            {
                if (!q.Done || r[2] == 0) return 0;
                Marshal.WriteInt32((IntPtr)r[2], q.Body.Length); return 1;
            }
            case "GetHTTPResponseBodyData":
            {
                if (!q.Done || r[2] == 0) return 0;
                var body = q.Body; if ((uint)r[3] < body.Length) return 0;
                Marshal.Copy(body, 0, (IntPtr)r[2], body.Length); return 1;
            }
            case "GetHTTPResponseHeaderSize":   // (h, name, uint* size)
            {
                string? v = null;
                var ok = q.Done && (v = ResponseHeader(q, N.ReadStr(r[2]))) != null;
                if (r[3] != 0) Marshal.WriteInt32((IntPtr)r[3], ok ? System.Text.Encoding.UTF8.GetByteCount(v!) + 1 : 0);
                return ok ? 1 : 0;
            }
            case "GetHTTPResponseHeaderValue":  // (h, name, buf, size)
            {
                string? v = null;
                if (!q.Done || (v = ResponseHeader(q, N.ReadStr(r[2]))) == null) return 0;
                var b = System.Text.Encoding.UTF8.GetBytes(v);
                if (r[3] == 0 || (uint)r[4] < b.Length + 1) return 0;
                Marshal.Copy(b, 0, (IntPtr)r[3], b.Length); Marshal.WriteByte((IntPtr)r[3], b.Length, 0); return 1;
            }
            case "GetHTTPRequestWasTimedOut": if (r[2] != 0) Marshal.WriteByte((IntPtr)r[2], (byte)(q.TimedOut ? 1 : 0)); return 1;
            case "GetHTTPDownloadProgressPct": if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], BitConverter.ToInt32(BitConverter.GetBytes(q.Done ? 100f : 0f), 0)); return 1;
            default: return 1;   // DeferHTTPRequest, PrioritizeHTTPRequest, GetHTTPStreamingResponseBodyData
        }
    }

    /// <summary>The headers the legacy generated for every local response.</summary>
    private static string? ResponseHeader(Req q, string name)
    {
        var rh = q.RespHeaders;
        if (rh != null) return rh.TryGetValue(name, out var rv) ? rv : null;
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
        var url = q.FinalUrl; var ctx = q.Ctx; var t0 = Environment.TickCount;
        Log.W("HTTP send " + Describe(h, q) + " call=" + call);
        var own = q.Method == 1 ? OwnPreviewPath(url) : null;
        if (own != null) { ThreadPool.QueueUserWorkItem(_ => FetchOwn(h, q, call, ctx, own)); return 1; }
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

    internal const int PreviewTimeoutMs = 10000, PreviewMaxBytes = 2 << 20, PreviewMaxConcurrent = 4;
    internal static int PreviewTimeoutOverrideMs, PreviewMaxBytesOverride;   // self-test seams (0 = the constants)
    private static readonly SemaphoreSlim PreviewGate = new SemaphoreSlim(PreviewMaxConcurrent);

    /// <summary>
    /// The path and query to fetch from our own server when url points at the configured SKYNET server (same host and port) and its path starts with /api/workshop/items/ or /workshop/preview/
    /// (the public, anonymous preview routes); null for every other URL. Paths that spell a traversal, a backslash or an encoded slash/dot are refused.
    /// </summary>
    internal static string? OwnPreviewPath(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) || u.UserInfo.Length != 0) return null;
            if (!Uri.TryCreate(Srv.C.Server, UriKind.Absolute, out var me) || !string.Equals(u.Host, me.Host, StringComparison.OrdinalIgnoreCase) || u.Port != me.Port) return null;
            var raw = u.AbsolutePath;
            if (raw.Contains("..") || raw.Contains('\\') || raw.IndexOf("%2", StringComparison.OrdinalIgnoreCase) >= 0 || raw.IndexOf("%5c", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            foreach (var p in new[] { "/api/workshop/items/", "/workshop/preview/" })
                if (raw.Length > p.Length && raw.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return raw + u.Query;
            return null;
        }
        catch { return null; }
    }

    /// <summary>The real exchange for an own-server preview, on a pool thread: gate, GET, completion with the real result. Never throws; the gate is always released.</summary>
    private static void FetchOwn(uint h, Req q, ulong call, ulong ctx, string path)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var budget = PreviewTimeoutOverrideMs > 0 ? PreviewTimeoutOverrideMs : PreviewTimeoutMs;
        var max = PreviewMaxBytesOverride > 0 ? PreviewMaxBytesOverride : PreviewMaxBytes;
        byte[]? body = null; var status = 0; var error = ""; Dictionary<string, string>? hdr = null;
        var entered = false;
        var logPath = path.Contains('?') ? path.Substring(0, path.IndexOf('?')) : path;
        try
        {
            entered = PreviewGate.Wait(budget);
            if (!entered) error = "Timeout";
            else
            {
                var left = budget - (int)sw.ElapsedMilliseconds;
                if (left < 1) error = "Timeout";
                else body = Srv.GetPublic(path, max, left, out status, out hdr, out error);
            }
        }
        catch (Exception ex) { body = null; status = 0; error = ex.GetType().Name; }
        finally { if (entered) PreviewGate.Release(); }
        var ok = body != null && status > 0;
        if (ok && !hdr!.ContainsKey("Content-Length")) hdr["Content-Length"] = body!.Length.ToString();
        Log.W("HTTP preview GET " + logPath + " -> " + (ok ? status + " " + body!.Length + "B" : "failed " + error) + " " + sw.ElapsedMilliseconds + "ms");
        if (UgcTrace.On) UgcTrace.Note("HTTP preview GET " + UgcTrace.Redact(logPath) + (ok ? " status=" + status + " bytes=" + body!.Length : " error=" + error) + " ms=" + sw.ElapsedMilliseconds);
        Complete(h, q, call, ctx, ok ? body! : new byte[0], ok, status, error == "Timeout", ok ? hdr : null);
    }

    private static void Complete(uint h, Req q, ulong call, ulong ctx, byte[] body, bool success = true, int status = 200, bool timedOut = false, Dictionary<string, string>? headers = null)
    {
        try
        {
            var d = new byte[32];                               // HTTPRequestCompleted_t (pack 8): hRequest@0, ctx@8, success@16, status@20, bodySize@24
            BitConverter.GetBytes(h).CopyTo(d, 0); BitConverter.GetBytes(ctx).CopyTo(d, 8); d[16] = (byte)(success ? 1 : 0);
            BitConverter.GetBytes(status).CopyTo(d, 20); BitConverter.GetBytes((uint)body.Length).CopyTo(d, 24);
            q.TimedOut = timedOut; q.Status = status; q.RespHeaders = headers;
            q.Body = body; q.Done = success;                    // before the completion: that is what makes the response readable (an unsuccessful request has none)
            Log.W("HTTP done " + h + " body=" + body.Length + " call=" + call);
            Hub.CompleteCall(call, CompletedId, d);
        }
        catch (Exception ex) { Log.W("HTTP completion failed: " + ex.Message); }
    }
}
