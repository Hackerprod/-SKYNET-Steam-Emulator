using System.Net;
using System.Text;

namespace SKYNET.Hook;

/// <summary>Run configuration of this process (from steam_api.ini and the launcher arguments).</summary>
internal sealed class Cfg
{
    public string Server = HookConfig.DefaultServer;
    public uint AppId, ReportedAppId, AccountId;
    public string Persona = "", Instance = "", Language = "english", Role = "client";
    public bool UseActiveWebUser = true;
}

/// <summary>
/// Minimal client of the SKYNET server, with these endpoints:
/// POST api/auth/steam/session, GET api/friends, GET api/users/{id}, GET api/events, POST api/gamecoordinator/exchange.
/// </summary>
internal static class Srv
{
    public static Cfg C = new Cfg();
    public static string Token = "";
    public static ulong SelfId;
    public static string SelfName = "";
    /// <summary>The Steam level of this user as the server reports it (ISteamUser::GetPlayerSteamLevel).</summary>
    public static volatile int PlayerLevel;
    public static volatile bool HasSession;
    /// <summary>Bumped every time a new session is established (first login and every relogin): loops that keep server-side cursors compare it to know they must re-sync.</summary>
    private static int _epoch;
    public static int SessionEpoch => Volatile.Read(ref _epoch);
    /// <summary>This process is a dedicated server (role passed by the launcher): all its GC traffic and callbacks are game-server side.</summary>
    public static bool Dedicated => C.Role == "dedicated";
    private static readonly object SessLock = new object();

    /// <summary>The event long poll, lobby worker, P2P sender and avatar downloads share one host: the default limit of 2 connections would queue them behind each other; Nagle/Expect-100 add latency to small POSTs.</summary>
    static Srv() { ServicePointManager.DefaultConnectionLimit = 32; ServicePointManager.UseNagleAlgorithm = false; ServicePointManager.Expect100Continue = false; }

    /// <summary>Per-thread options of the next Send/Call: longest answer read in characters (0 = no limit; beyond it the answer is dropped and Oversize set) and the Retry-After seconds of the last 429.</summary>
    [ThreadStatic] internal static int ReadLimit;
    [ThreadStatic] internal static bool Oversize;
    [ThreadStatic] internal static int RetryAfterSec;

    private static string EndpointOnly(string path) { var i = path.IndexOf('?'); return i < 0 ? path : path.Substring(0, i); }   // the query may carry the user's search text

    public static string? Send(string method, string path, object? body, int timeoutMs, out int status)
    {
        status = 0; Oversize = false; RetryAfterSec = 0;
        try
        {
            var url = C.Server.TrimEnd('/') + "/" + path.TrimStart('/');
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method; req.Proxy = null; req.Accept = "application/json";
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            if (Token.Length > 0) req.Headers[HttpRequestHeader.Authorization] = "Bearer " + Token;
            if (body != null)
            {
                var b = Encoding.UTF8.GetBytes(J.Dump(body));
                req.ContentType = "application/json"; req.ContentLength = b.Length;
                using (var rs = req.GetRequestStream()) rs.Write(b, 0, b.Length);
            }
            else if (method != "GET") req.ContentLength = 0;   // bodyless POST (lobby join/leave): without it some HTTP stacks answer 411
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse()) { status = (int)resp.StatusCode; return Read(resp); }
            }
            catch (WebException wex) when (wex.Response is HttpWebResponse er)
            {
                using (er) { status = (int)er.StatusCode; if (status == 429) int.TryParse(er.Headers["Retry-After"], out RetryAfterSec); return Read(er); }
            }
        }
        catch (Exception ex) { Log.W(DiagMarkers.HttpFailPrefix + method + " " + EndpointOnly(path) + DiagMarkers.FailedInfix + ex.GetType().Name); return null; }
    }

    private static string Read(HttpWebResponse r)
    {
        var limit = ReadLimit;
        using (var s = r.GetResponseStream()) using (var sr = new StreamReader(s, Encoding.UTF8))
        {
            if (limit <= 0) return sr.ReadToEnd();
            var sb = new StringBuilder(); var buf = new char[8192]; int n;
            while ((n = sr.Read(buf, 0, buf.Length)) > 0)
            {
                if (sb.Length + n > limit) { Oversize = true; return null!; }   // a hostile or broken server: stop reading, nothing is kept
                sb.Append(buf, 0, n);
            }
            return sb.ToString();
        }
    }

    /// <summary>Drops the session after a 401, but only if it still is the one that failed: another thread may already have renewed it.</summary>
    public static void Invalidate(string failedToken)
    {
        lock (SessLock) { if (HasSession && Token == failedToken) { HasSession = false; Token = ""; } }
    }

    /// <summary>The one authenticated server call: logs in when needed; on 401 invalidates that token, logs in again and retries once.</summary>
    public static string? Call(string method, string path, object? body, int timeoutMs, out int status)
    {
        EnsureSession(3000);
        var tok = Token;
        var t = Send(method, path, body, timeoutMs, out status);
        if (status == 401)
        {
            Log.W(method + " " + EndpointOnly(path) + " -> 401, session reset");
            Invalidate(tok);
            if (EnsureSession(3000)) t = Send(method, path, body, timeoutMs, out status);
        }
        return t;
    }

    /// <summary>
    /// Streams a binary answer (GET path) into destFile, never into memory: 200 writes the file from scratch, 206 (a Range request from offset, with If-Range = ifRange) appends at offset.
    /// No redirects are followed (the bearer token never leaves the server); 401 logs in again and retries once. Returns the HTTP status (200/206 = file written, anything else the server's status,
    /// 0 = no answer: error holds the exception type, "Timeout" for a timeout). More than maxBytes in the file aborts with error "TooLarge". Cancelling the token aborts the transfer.
    /// </summary>
    /// <summary>Self-test seam: called with the file position before each write of a download; may throw an IOException (disk full).</summary>
    internal static Action<long>? DownloadFault;

    public static int Download(string path, string destFile, long offset, string? ifRange, long maxBytes, int timeoutMs, CancellationToken ct, Action<long> progress, out string etag, out string error)
    {
        etag = ""; error = "";
        EnsureSession(3000);
        for (var pass = 0; pass < 2; pass++)
        {
            var tok = Token;
            HttpWebRequest? req = null;
            try
            {
                var url = C.Server.TrimEnd('/') + "/" + path.TrimStart('/');
                req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET"; req.Proxy = null; req.AllowAutoRedirect = false; req.Accept = "application/zip, application/octet-stream";
                req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
                if (tok.Length > 0) req.Headers[HttpRequestHeader.Authorization] = "Bearer " + tok;
                if (offset > 0) { req.AddRange(offset, Math.Max(offset, maxBytes - 1)); if (!string.IsNullOrEmpty(ifRange)) req.Headers["If-Range"] = ifRange; }
                if (ct.IsCancellationRequested) { error = "Canceled"; return 0; }
                HttpWebResponse resp;
                using (ct.Register(() => { try { req.Abort(); } catch { } }))
                {
                    try { resp = (HttpWebResponse)req.GetResponse(); }
                    catch (WebException wex) when (wex.Response is HttpWebResponse er)
                    {
                        using (er) { var st = (int)er.StatusCode; if (st == 401 && pass == 0) { Log.W("GET " + EndpointOnly(path) + " -> 401, session reset"); Invalidate(tok); EnsureSession(3000); continue; } return st; }
                    }
                    using (resp)
                    {
                        var status = (int)resp.StatusCode;
                        etag = resp.Headers["ETag"] ?? "";
                        if (status != 200 && status != 206) return status;
                        long start = 0;
                        if (status == 206)
                        {
                            var cr = resp.Headers["Content-Range"] ?? "";   // "bytes a-b/total"
                            var m = System.Text.RegularExpressions.Regex.Match(cr, @"^bytes (\d+)-(\d+)/(\d+)$");
                            if (!m.Success || long.Parse(m.Groups[1].Value) != offset) { error = "BadRange"; return 0; }
                            start = offset;
                        }
                        if (resp.ContentLength >= 0 && start + resp.ContentLength > maxBytes) { error = "TooLarge"; return 0; }
                        using (var fs = new FileStream(destFile, start == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.Read))
                        {
                            if (start > 0) { if (fs.Length < start) { error = "ShortPart"; return 0; } fs.SetLength(start); fs.Position = start; }
                            var pos = start; progress(pos);
                            using (var rs = resp.GetResponseStream())
                            {
                                var buf = new byte[65536]; int n;
                                while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                                {
                                    if (ct.IsCancellationRequested) { error = "Canceled"; return 0; }
                                    pos += n;
                                    if (pos > maxBytes) { error = "TooLarge"; return 0; }
                                    DownloadFault?.Invoke(pos); fs.Write(buf, 0, n); progress(pos);
                                }
                            }
                        }
                        return status;
                    }
                }
            }
            catch (Exception ex)
            {
                error = ct.IsCancellationRequested ? "Canceled" : ex is IOException dio && ((dio.HResult & 0xFFFF) == 0x70 || (dio.HResult & 0xFFFF) == 0x27) ? "DiskFull" : ex is WebException w && w.Status == WebExceptionStatus.Timeout || ex is TimeoutException || ex is IOException && ex.InnerException is TimeoutException ? "Timeout" : ex.GetType().Name;
                Log.W(DiagMarkers.GetFailPrefix + EndpointOnly(path) + DiagMarkers.FailedInfix + error);
                return 0;
            }
        }
        return 401;
    }

    public static bool EnsureSession(int timeoutMs = 6000)
    {
        lock (SessLock)
        {
            if (HasSession) return true;
            var steam = 76561197960265728UL + C.AccountId;
            var req = new Dictionary<string, object>
            {
                ["AccountId"] = C.AccountId, ["SteamId"] = steam, ["AppId"] = C.AppId, ["PersonaName"] = C.Persona,
                ["ClientInstanceId"] = C.Instance, ["ProcessRole"] = C.Role, ["UseActiveWebUser"] = C.UseActiveWebUser,
            };
            var txt = Send("POST", "api/auth/steam/session", req, timeoutMs, out var st);
            Log.W(DiagMarkers.SessionPost + st + " bytes=" + (txt?.Length ?? -1));
            var o = txt == null ? null : J.Parse(txt);
            var tok = J.S(o, "AccessToken");
            if (tok.Length == 0) return false;
            Token = tok;
            var user = J.Get(o, "User");
            var id = J.U64(user, "SteamId");
            if (id == 0) { var acc = J.U64(user, "AccountId"); id = acc != 0 ? 76561197960265728UL + acc : steam; }
            SelfId = id;
            PlayerLevel = J.I(user, "PlayerLevel");
            SelfName = J.S(user, "PersonaName"); if (SelfName.Length == 0) SelfName = C.Persona;
            Interlocked.Increment(ref _epoch);
            HasSession = true;
            try { SteamUserStats.Definitions(o); } catch (Exception ex) { Log.W("stats definitions: " + ex.Message); }
            try { SteamUGC.Snapshot(o); } catch (Exception ex) { Log.W("workshop subscriptions: " + ex.Message); }
            Log.W(DiagMarkers.SessionOk + SelfId + " persona=" + SelfName);
            return true;
        }
    }

    public static List<object>? FriendsRaw()
    {
        var t = Send("GET", "api/friends", null, 6000, out var st);
        if (t == null || st / 100 != 2) { Log.W("GET api/friends status=" + st); return null; }
        var o = J.Parse(t) as System.Collections.IEnumerable;
        return o?.Cast<object>().ToList();
    }

    public static string? GetSdrRelayIni()
    {
        var t = Send("GET", "api/networking/sdr/relays", null, 6000, out var st);
        if (t == null || st / 100 != 2) return null;
        var ini = J.S(J.Parse(t), "Ini");
        return string.IsNullOrWhiteSpace(ini) ? null : ini;
    }

    /// <summary>
    /// Anonymous GET of a public server path (no bearer, no redirects, no proxy) read into memory, for the public Workshop preview. status is the HTTP status (0 = no answer); error is "" or
    /// Timeout, TooLarge (the body is longer than maxBytes: nothing is kept) or the exception type. timeoutMs bounds the whole exchange, body included. Never logs in and never throws.
    /// </summary>
    internal static byte[]? GetPublic(string path, int maxBytes, int timeoutMs, out int status, out Dictionary<string, string> headers, out string error)
    {
        status = 0; error = ""; headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HttpWebRequest? req = null; var timedOut = false;
        try
        {
            req = (HttpWebRequest)WebRequest.Create(C.Server.TrimEnd('/') + "/" + path.TrimStart('/'));
            req.Method = "GET"; req.Proxy = null; req.AllowAutoRedirect = false; req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            var rq = req;
            using (new Timer(_ => { timedOut = true; try { rq.Abort(); } catch { } }, null, timeoutMs, System.Threading.Timeout.Infinite))
            {
                HttpWebResponse resp;
                try { resp = (HttpWebResponse)req.GetResponse(); }
                catch (WebException wex) when (wex.Response is HttpWebResponse er) { resp = er; }
                using (resp)
                {
                    status = (int)resp.StatusCode;
                    foreach (var n in new[] { "Content-Type", "Content-Length", "ETag", "Cache-Control", "Last-Modified" })
                    {
                        var v = resp.Headers[n];
                        if (!string.IsNullOrEmpty(v) && v.Length <= 256 && v.IndexOfAny(new[] { '\r', '\n', '\0' }) < 0) headers[n] = v;
                    }
                    if (resp.ContentLength > maxBytes) { error = "TooLarge"; status = 0; return null; }
                    using (var s = resp.GetResponseStream())
                    {
                        var ms = new MemoryStream(); var buf = new byte[8192]; int n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (ms.Length + n > maxBytes) { error = "TooLarge"; status = 0; return null; }
                            ms.Write(buf, 0, n);
                        }
                        return ms.ToArray();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            status = 0; error = timedOut || (ex is WebException w && w.Status == WebExceptionStatus.Timeout) || ex is TimeoutException || (ex is IOException && ex.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut }) ? "Timeout" : ex.GetType().Name;
            return null;
        }
    }

    private static long _webApiDownUntil;

    /// <summary>
    /// The server's answer for a Valve web API URL, or null when it does not serve that path or cannot be reached. Runs on a worker thread, never
    /// logs in (only an existing session is used) and, after a failed call, skips the server for 30 s so unanswered polls cannot pile up on the thread pool.
    /// </summary>
    public static string? WebApi(string url)
    {
        if (!HasSession || DateTime.UtcNow.Ticks < Interlocked.Read(ref _webApiDownUntil)) return null;
        var tok = Token;
        var t = Send("GET", "api/webapi?url=" + Uri.EscapeDataString(url), null, 4000, out var st);
        if (st == 401) { Invalidate(tok); return null; }
        if (st == 0 || st >= 500) { Interlocked.Exchange(ref _webApiDownUntil, DateTime.UtcNow.AddSeconds(30).Ticks); return null; }
        return st / 100 == 2 && !string.IsNullOrWhiteSpace(t) ? t : null;
    }

    /// <summary>The game servers the server lists for an app (logged on, advertised, lease alive), or null when the call failed.</summary>
    public static List<object>? ListGameServers(uint appId)
    {
        var t = Call("GET", "api/gameservers?appId=" + appId, null, 4000, out var st);
        if (t == null || st / 100 != 2) { Log.W("GET api/gameservers status=" + st); return null; }
        var o = J.Parse(t) as System.Collections.IEnumerable;
        return o?.Cast<object>().ToList();
    }

    public static object? UserRaw(ulong id)
    {
        var t = Send("GET", "api/users/" + id, null, 5000, out var st);
        return t == null || st / 100 != 2 ? null : J.Parse(t);
    }

    public static object? Events(string cursor, int waitMs)
    {
        var tok = Token;
        var t = Send("GET", "api/events?since=" + Uri.EscapeDataString(cursor) + "&waitMs=" + waitMs, null, waitMs + 8000, out var st);
        if (st == 401) { Log.W("events -> 401, session reset"); Invalidate(tok); }   // the event loop logs in again and sees the new epoch
        if (t == null || st / 100 != 2) return null;
        var env = J.Parse(t);
        // The server answers a token it does not know (server restarted, session expired) with 200 and an EMPTY cursor; a live session always gets one ("0" at least).
        if (tok.Length > 0 && J.S(env, "Cursor").Length == 0) { Log.W("events: the server does not know this session (restart or expiry): session reset"); Invalidate(tok); return null; }
        return env;
    }

    public static object? GcExchange(uint msgType, byte[] body, ulong sourceJob, bool gs, ulong gsSteam)
    {
        var req = new Dictionary<string, object>
        {
            ["AppId"] = C.AppId, ["MessageType"] = msgType, ["BodyBase64"] = Convert.ToBase64String(body ?? new byte[0]),
            ["SourceJobId"] = sourceJob, ["SteamId"] = gs ? gsSteam : SelfId, ["GameServer"] = gs,
        };
        var t = Call("POST", "api/gamecoordinator/exchange", req, 15000, out var st);   // 401 (server restarted): log in again and retry once
        Log.W(DiagMarkers.GcExchange + msgType + DiagMarkers.GcExchangeStatus + st + DiagMarkers.GcExchangeBytes + (t?.Length ?? -1));
        return t == null ? null : J.Parse(t);
    }
}
