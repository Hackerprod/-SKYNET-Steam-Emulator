using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// Optional diagnostic trace of the Workshop dialog (ugc-trace[.suffix].log), OFF by default: only the environment variable SKYNET_UGC_TRACE=1 of the launcher turns it on (the ini is rewritten on every launch).
/// Logs every call of ISteamUGC (client and game-server objects, every version, default slots included) and the calls that reveal what a page-link click or a download asks for:
/// ISteamFriends.ActivateGameOverlay*, ISteamHTTP requests whose URL names the Workshop, all ISteamApps calls, interface creation and the Workshop callbacks / call results (13xx, 34xx).
/// The trace only reads arguments after the call ran: it never changes a return value, and a failure in it is swallowed. Off = one volatile bool read per interface call, and no regex or queue is built (they live in nested holders touched only when on).
/// Redaction: input strings only (out buffers and struct pointers are never read), capped at 120 characters and 8 array elements; SteamIDs shown as the last 4 digits; user profile
/// paths as %USERPROFILE%; URLs without userinfo and fragment, values of token/key/auth-like query parameters dropped; arguments named like a token, cookie, auth, password, ticket,
/// secret (and, for ISteamHTTP, a value or body) are never printed; strings that look like a bearer/JWT token or mention Authorization/Cookie are replaced. Bounded: the 5 MB file drops
/// its oldest half when full, a slot is logged in full for its first calls and then only at powers of two, and the queue to the writer thread is capped.
/// </summary>
internal static class UgcTrace
{
    public static volatile bool On;

    internal static long MaxFileBytes = 5L << 20;
    internal static int MaxQueued = 8192, MaxString = 120, MaxArray = 8, FullCallsUgc = 2000, FullCallsOther = 50;

    internal static bool RxInit;   // set when the regexes were built (the check proves it stays false while off)

    private static class S
    {
        public static string Path = "";
        public static readonly ConcurrentQueue<string> Q = new ConcurrentQueue<string>();
        public static readonly AutoResetEvent Wake = new AutoResetEvent(false);
        public static readonly object FileLock = new object();
        public static Thread? Thread;
        public static int Queued, Dropped;
        public static long Enq, Done;
        public static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        public static readonly HashSet<uint> HttpHandles = new HashSet<uint>();
    }

    /// <summary>Regexes, built on first use (never while the trace is off); plain, not compiled.</summary>
    private static class Rx
    {
        static Rx() { RxInit = true; }
        public static readonly Regex UgcSpec = new Regex(@"^STEAMUGC_INTERFACE_VERSION\d+$");
        public static readonly Regex FriendsSpec = new Regex(@"^SteamFriends\d+$");
        public static readonly Regex HttpSpec = new Regex(@"^STEAMHTTP_INTERFACE_VERSION\d+$");
        public static readonly Regex AppsSpec = new Regex(@"^STEAMAPPS_INTERFACE_VERSION\d+$");
        public static readonly Regex WorkshopUrl = new Regex(@"ugc|workshop|sharedfiles|IPublishedFileService|steamusercontent|RemoteStorage", RegexOptions.IgnoreCase);
        public static readonly Regex SensitiveName = new Regex(@"token|cookie|auth|password|ticket|secret|passwd", RegexOptions.IgnoreCase);
        public static readonly Regex SensitiveHttpName = new Regex(@"value|body", RegexOptions.IgnoreCase);
        // query keys whose value may be shown (everything else is dropped): a whitelist, so an unknown or disguised key never leaks
        public static readonly Regex SafeKey = new Regex(@"^(id|ids|appid|l|lang|language|page|pagesize|numperpage|cursor|query_type|querytype|type|sort|filetype|publishedfileid|publishedfileids(\[\d+\])?|childpublishedfileid|steamid|mode|count|days|tag|tags|requiredtags|excludedtags)$", RegexOptions.IgnoreCase);
        public static readonly Regex Secretish = new Regex(@"bearer\s+\S|(authorization|cookie|set-cookie)\s*:|(access|refresh|api|auth|id)_?token|(sessionid|sessid|steamLoginSecure|steamLogin|steamMachineAuth\w*|steamRememberLogin|webcookie)\s*=|eyJ[A-Za-z0-9_\-]+\.", RegexOptions.IgnoreCase);
        public static readonly Regex TokenLike = new Regex(@"^[A-Za-z0-9_\-\.=+]{40,}$");
        public static readonly Regex ProfilePath = new Regex(@"(?:[A-Za-z]:|\\\\[^\\/\s]+\\[^\\/\s]+)[\\/](Users|Documents and Settings)[\\/][^\\/:*?""<>|]+", RegexOptions.IgnoreCase);
        public static readonly Regex Userinfo = new Regex(@"//[^/\s]*@");
        public static readonly Regex SteamId = new Regex(@"7656119\d{10}");
        public static readonly Regex PathSecret = new Regex(@"/(token|key|auth|secret|session|sessionid|ticket|password)/[^/?#]+", RegexOptions.IgnoreCase);
    }

    /// <summary>Turns the trace on, writing to path (created at the first line). Safe to call once per process; a second call only changes the path.</summary>
    public static void Start(string path)
    {
        try
        {
            S.Path = path;
            if (S.Thread == null)
            {
                S.Thread = new Thread(Pump) { IsBackground = true, Name = "skynet-ugctrace" };
                S.Thread.Start();
                try { AppDomain.CurrentDomain.ProcessExit += (s, e) => Flush(1000); } catch { }
            }
            On = true;
            Add("ugc-trace on pid " + System.Diagnostics.Process.GetCurrentProcess().Id);
        }
        catch { On = false; }
    }

    /// <summary>Test seam: stops the trace (lines already queued are written).</summary>
    internal static void Stop() { On = false; Flush(2000); lock (S.HttpHandles) S.HttpHandles.Clear(); }

    /// <summary>Waits until everything queued so far is in the file.</summary>
    public static bool Flush(int timeoutMs)
    {
        var end = Environment.TickCount + timeoutMs;
        S.Wake.Set();
        while (Volatile.Read(ref S.Done) < Volatile.Read(ref S.Enq))
        {
            if (unchecked(Environment.TickCount - end) > 0) return false;
            S.Wake.Set();
            Thread.Sleep(5);
        }
        return true;
    }

    // ---- which slots ----

    private static readonly string[] HttpNames = { "CreateHTTPRequest", "SendHTTPRequest", "SendHTTPRequestAndStreamResponse", "SetHTTPRequestHeaderValue", "SetHTTPRequestGetOrPostParameter", "SetHTTPRequestRawPostBody", "ReleaseHTTPRequest" };

    /// <summary>True for the slots the trace follows (decided once when the slot is built).</summary>
    public static bool Wants(string spec, string method)
    {
        if (Rx.UgcSpec.IsMatch(spec) || Rx.AppsSpec.IsMatch(spec)) return true;
        if (Rx.FriendsSpec.IsMatch(spec)) return method.StartsWith("ActivateGameOverlay", StringComparison.Ordinal);
        if (Rx.HttpSpec.IsMatch(spec)) return Array.IndexOf(HttpNames, method) >= 0;
        return false;
    }

    /// <summary>True for the interface versions whose creation is noted.</summary>
    public static bool WantsSpec(string spec) => Rx.UgcSpec.IsMatch(spec) || Rx.AppsSpec.IsMatch(spec) || Rx.FriendsSpec.IsMatch(spec) || Rx.HttpSpec.IsMatch(spec);

    /// <summary>A Workshop callback (13xx) or call result (34xx) posted to the game; only its id and size are logged.</summary>
    public static void Callback(string kind, int id, int len, ulong call = 0)
    {
        try
        {
            if (!On || !((id >= 1300 && id < 1400) || (id >= 3400 && id < 3500))) return;
            Add(kind + " id=" + id + " bytes=" + len + (call != 0 ? " call=" + call : ""));
        }
        catch { }
    }

    /// <summary>The interface the game was handed.</summary>
    public static void Interface(string version, bool gs)
    {
        try { if (On && WantsSpec(version)) Add("interface requested " + (gs ? "GS " : "") + version); } catch { }
    }

    // ---- one call ----

    /// <summary>Logs a finished call. Never throws, never reads an out buffer.</summary>
    public static void Call(ObjSlot s, long[] r, long ret)
    {
        try
        {
            var o = s.Owner; var row = s.Row; var spec = o.Spec; var isHttp = Rx.HttpSpec.IsMatch(spec);
            if (s.Traced == 0) s.Traced = (byte)(Wants(spec, row.Name) ? 1 : 2);
            if (s.Traced != 1) return;
            var n = Volatile.Read(ref s.Hits);
            var full = Rx.UgcSpec.IsMatch(spec) ? FullCallsUgc : FullCallsOther;
            if (n > full && (n & (n - 1)) != 0) return;
            var p0 = s.Plan.Hidden ? 2 : 1;
            string[] types = row.ParamTypes, names = row.ParamNames;
            if (isHttp)
            {
                if (row.Name == "CreateHTTPRequest")
                {
                    var url = r.Length > p0 + 1 ? N.ReadStr(r[p0 + 1]) : "";
                    if (!Rx.WorkshopUrl.IsMatch(url)) return;
                    lock (S.HttpHandles) { if (S.HttpHandles.Count < 64) S.HttpHandles.Add((uint)ret); }
                }
                else
                {
                    lock (S.HttpHandles) if (!S.HttpHandles.Contains((uint)r[p0])) return;
                    if (row.Name == "ReleaseHTTPRequest") lock (S.HttpHandles) S.HttpHandles.Remove((uint)r[p0]);
                }
            }
            var sb = new StringBuilder();
            sb.Append(o.Gs ? "GS " : "").Append(spec.Replace("STEAMUGC_INTERFACE_VERSION", "UGC").Replace("STEAMHTTP_INTERFACE_VERSION", "HTTP").Replace("STEAMAPPS_INTERFACE_VERSION", "APPS"))
              .Append('.').Append(row.Name).Append('(');
            for (var i = 0; i < types.Length && p0 + i < r.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                var nm = i < names.Length ? names[i] : "p" + i;
                sb.Append(nm).Append('=').Append(Arg(spec, row.Name, types, names, i, r, p0, isHttp));
            }
            sb.Append(')');
            var rt = row.Ret.Replace(" ", "");
            if (rt != "void") sb.Append(" -> ").Append(Value(rt, "", ret, true));
            sb.Append(n > full ? " #" + n : "");
            Add(sb.ToString());
        }
        catch { }
    }

    private static string Arg(string spec, string method, string[] types, string[] names, int i, long[] r, int p0, bool isHttp)
    {
        var raw = types[i]; var nm = i < names.Length ? names[i] : "";
        var v = r[p0 + i];
        var t = raw.Replace(" ", "");
        var isConst = t.StartsWith("const", StringComparison.Ordinal);
        if (Rx.SensitiveName.IsMatch(nm) || (isHttp && Rx.SensitiveHttpName.IsMatch(nm) && t.IndexOf('*') >= 0 && t.Contains("char"))) return "<redacted>";
        if (t.Contains("SteamParamStringArray_t*")) return StringArray(v);
        if (method == "CreateQueryUGCDetailsRequest" && t.Contains("PublishedFileId_t*") && i + 1 < types.Length && p0 + i + 1 < r.Length) return IdArray(v, (uint)r[p0 + i + 1]);
        return Value(t.StartsWith("const", StringComparison.Ordinal) ? t.Substring(5) : t, nm, v, isConst);
    }

    private static string Value(string t, string name, long v, bool isConst)
    {
        if (t.IndexOf('*') >= 0)
        {
            if (t == "char*") return isConst ? Str(v) : (v == 0 ? "null" : "out");
            if (t == "constchar*") return Str(v);
            return v == 0 ? "null" : "ptr";
        }
        if (t == "bool") return (v & 0xFF) != 0 ? "true" : "false";
        if (t == "float") return BitConverter.ToSingle(BitConverter.GetBytes((int)v), 0).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (t == "double") return BitConverter.Int64BitsToDouble(v).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (t == "CSteamID" || (t == "uint64" && Regex.IsMatch(name, "steamid", RegexOptions.IgnoreCase)) || Regex.IsMatch(name, "^steamid", RegexOptions.IgnoreCase) && (t == "uint64" || t == "int64"))
        {
            var d = ((ulong)v).ToString();
            return v == 0 ? "0" : "sid*" + d.Substring(Math.Max(0, d.Length - 4));
        }
        if (t == "uint64" || t == "int64" || t == "PublishedFileId_t" || t == "UGCQueryHandle_t" || t == "UGCUpdateHandle_t" || t == "SteamAPICall_t") return ((ulong)v).ToString();
        if (t == "int32" || t == "int") return ((int)v).ToString();
        if (t == "constchar*") return Str(v);
        return ((uint)v).ToString();
    }

    private static string Str(long p)
    {
        if (p == 0) return "null";
        string s;
        try { s = N.ReadStr(p); } catch { return "?"; }
        return "\"" + Redact(s) + "\"";
    }

    private static string StringArray(long p)
    {
        if (p == 0) return "null";
        var arr = (long)Mem.ReadU64((IntPtr)p);
        var cnt = (int)(Mem.ReadU64((IntPtr)(p + 8)) & 0xFFFFFFFF);
        if (arr == 0 || cnt < 0 || cnt > 100000) return "[]";
        var l = new List<string>();
        for (var i = 0; i < cnt && i < MaxArray; i++) l.Add(Str((long)Mem.ReadU64((IntPtr)(arr + i * 8))));
        return "[" + string.Join(",", l) + (cnt > MaxArray ? ",+" + (cnt - MaxArray) + " more" : "") + "]";
    }

    private static string IdArray(long p, uint count)
    {
        if (p == 0) return "null";
        var l = new List<string>();
        for (var i = 0; i < count && i < MaxArray; i++) l.Add(Mem.ReadU64((IntPtr)(p + i * 8)).ToString());
        return "[" + string.Join(",", l) + (count > MaxArray ? ",+" + (count - MaxArray) + " more" : "") + "]";
    }

    /// <summary>Redaction of one string argument (see the class remarks); internal for the check.</summary>
    internal static string Redact(string s)
    {
        if (s.Length == 0) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(c < 32 || c == 127 || char.IsSurrogate(c) ? '?' : c);
        s = sb.ToString();
        s = Rx.Userinfo.Replace(s, "//");   // user:password@ anywhere, before any split on ? or # (a password may hold them)
        if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return "data:<redacted:" + s.Length + ">";
        var at = s.IndexOf("://", StringComparison.Ordinal);
        if ((at > 0 && at < 12) || s.StartsWith("//", StringComparison.Ordinal)) s = Url(s);
        else if (Secretish(s) || Rx.TokenLike.IsMatch(s)) return "<redacted:" + s.Length + ">";
        s = Rx.ProfilePath.Replace(s, "%USERPROFILE%");
        try { var up = Environment.GetEnvironmentVariable("USERPROFILE"); if (!string.IsNullOrEmpty(up)) s = s.Replace(up, "%USERPROFILE%").Replace(up.Replace('\\', '/'), "%USERPROFILE%"); } catch { }
        s = Rx.SteamId.Replace(s, m => "sid*" + m.Value.Substring(m.Value.Length - 4));
        return s.Length > MaxString ? s.Substring(0, MaxString) + "...(+" + (s.Length - MaxString) + ")" : s;
    }

    private static bool Secretish(string s) => Rx.Secretish.IsMatch(s) || Rx.TokenLike.IsMatch(s) || s.IndexOf("Cookie", StringComparison.OrdinalIgnoreCase) >= 0 && s.IndexOf(':') >= 0;

    private static string Dec(string x) { try { return Uri.UnescapeDataString(x.Replace('+', ' ')); } catch { return x; } }

    private static string Url(string url)
    {
        var h = url.IndexOf('#'); if (h >= 0) url = url.Substring(0, h);
        var q = url.IndexOf('?');
        var head = q < 0 ? url : url.Substring(0, q);
        head = Rx.PathSecret.Replace(head, m => m.Value.Substring(0, m.Value.LastIndexOf('/') + 1) + "<redacted>");
        if (head.Split('/').Any(seg => Rx.TokenLike.IsMatch(Dec(seg)) || Secretish(Dec(seg)))) head = Regex.Replace(head, @"/[^/]{40,}", "/<redacted>");
        if (q < 0) return head;
        var all = url.Substring(q + 1).Split('&', ';').Where(x => x.Length != 0).ToList();
        var parts = all.Take(MaxArray).Select(x =>
        {
            var d = Dec(x);                       // percent-encoded keys and "key%3Dvalue" are decoded before the key is judged
            var e = d.IndexOf('=');
            var k = (e < 0 ? d : d.Substring(0, e)).Normalize(NormalizationForm.FormKC);
            if (k.Length > 32) k = k.Substring(0, 32) + "..";
            if (e < 0) return Rx.SafeKey.IsMatch(k) ? k : (k.Length > 0 ? "<redacted>" : "");
            var val = d.Substring(e + 1);
            var kk = k.TrimEnd('.');
            if (!Rx.SafeKey.IsMatch(kk) || Secretish(val) || val.Length > 40) return k + "=<redacted>";
            return k + "=" + val;
        }).Where(x => x.Length != 0);
        return head + "?" + string.Join("&", parts) + (all.Count > MaxArray ? "&+" + (all.Count - MaxArray) + " more" : "");
    }

    // ---- file ----

    private static void Add(string line)
    {
        if (Interlocked.Increment(ref S.Queued) > MaxQueued) { Interlocked.Decrement(ref S.Queued); Interlocked.Increment(ref S.Dropped); return; }
        var t = S.Clock.Elapsed.TotalSeconds;
        S.Q.Enqueue(t.ToString("F3") + " [" + Environment.CurrentManagedThreadId + "] " + line + "\r\n");
        Interlocked.Increment(ref S.Enq);
        S.Wake.Set();
    }

    private static void Pump()
    {
        while (true)
        {
            S.Wake.WaitOne(500);
            try
            {
                var sb = new StringBuilder(); var n = 0;
                while (S.Q.TryDequeue(out var l)) { sb.Append(l); n++; Interlocked.Decrement(ref S.Queued); }
                var d = Interlocked.Exchange(ref S.Dropped, 0);
                if (d > 0) { sb.Append("--- dropped ").Append(d).Append(" lines (writer too slow) ---\r\n"); }
                if (sb.Length > 0) Write(sb.ToString());
                if (n > 0) Interlocked.Add(ref S.Done, n);
            }
            catch { try { Interlocked.Exchange(ref S.Done, Volatile.Read(ref S.Enq)); } catch { } }
        }
    }

    private static void Write(string text)
    {
        lock (S.FileLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(S.Path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var bytes = new UTF8Encoding(false).GetBytes(text);
                using (var fs = new FileStream(S.Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    if (fs.Length > MaxFileBytes) { fs.Dispose(); for (var i = 0; i < 4 && new FileInfo(S.Path).Length > MaxFileBytes; i++) Halve(); }
                }
            }
            catch { }
        }
    }

    /// <summary>Drops the oldest half of the file, cutting at a line start.</summary>
    private static void Halve()
    {
        try
        {
            var all = File.ReadAllBytes(S.Path);
            var cut = all.Length / 2;
            while (cut < all.Length && all[cut - 1] != (byte)'\n') cut++;
            var keep = new byte[all.Length - cut];
            Array.Copy(all, cut, keep, 0, keep.Length);
            var hdr = "--- oldest half dropped ---\r\n"; var headB = Encoding.UTF8.GetBytes(hdr);
            while (keep.Length >= headB.Length && keep.Take(headB.Length).SequenceEqual(headB)) keep = keep.Skip(headB.Length).ToArray();
            var head = headB;
            using (var fs = new FileStream(S.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { fs.Write(head, 0, head.Length); fs.Write(keep, 0, keep.Length); }
        }
        catch { }
    }
}
