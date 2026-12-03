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
        public static readonly Regex Secretish = new Regex(@"bearer|authorization|cookie|api[_\-]?key|x-api|jsessionid|sessionid|sessid|steamlogin|steammachineauth|token|secret|passw|pwd|ticket|eyJ|basic ", RegexOptions.IgnoreCase);
        public static readonly Regex TokenLike = new Regex(@"[A-Za-z0-9_\-\.=+]{40,}");
        public static readonly Regex SteamIdAny = new Regex(@"7656119\d{10}|\d{16,}|0x0?11[0-9a-fA-F]{6,}|STEAM_\d:\d:\d+|U:\d:\d+", RegexOptions.IgnoreCase);
        public static readonly Regex HexRun = new Regex(@"[0-9a-f]{15,}", RegexOptions.IgnoreCase);
        public static readonly Regex CamelWords = new Regex(@"^I?([A-Z][a-z]{2,})+$");
        public static readonly Regex EmbeddedDigit = new Regex(@"[A-Za-z]\d+[A-Za-z]");
        public static readonly Regex Digits13 = new Regex(@"\d{13,}");
        public static readonly Regex OpaqueChars = new Regex(@"^[A-Za-z0-9_\-./]+$");
        public static readonly Regex Run20 = new Regex(@"[A-Za-z0-9]{20,}");
        public static readonly Regex NumericKey = new Regex(@"^(id|ids|appid|publishedfileid|publishedfileids(\[\d+\])?|childpublishedfileid|page|pagesize|numperpage|count|days|steamid|query_type|querytype|type|sort|filetype|mode)$", RegexOptions.IgnoreCase);
        public static readonly Regex LangKey = new Regex(@"^(l|lang|language)$", RegexOptions.IgnoreCase);
        public static readonly Regex Lang = new Regex(@"^[A-Za-z]{2,12}([_\-][A-Za-z]{2,5})?$");
        public static readonly Regex Digits = new Regex(@"^\d{1,20}$");
        public static readonly Regex FileName = new Regex(@"^[A-Za-z0-9_\-]+(\.[A-Za-z0-9_\-]+)*\.[A-Za-z0-9]{1,5}$");
        public static readonly Regex Drive = new Regex(@"^[A-Za-z]:/");
        public static readonly Regex Allow = new Regex(@"^[A-Za-z0-9_.\-/: ]{0,120}$");
        public static readonly Regex SafeVal = new Regex(@"^[A-Za-z0-9_.\-]{1,40}$");
        public static readonly Regex Name = new Regex(@"^[A-Za-z0-9_.\-]{1,32}$");
        public static readonly Regex Scheme = new Regex(@"^([A-Za-z][A-Za-z0-9+.\-]*)://");
        public static readonly Regex SecretWord = new Regex(@"^(token|key|auth|secret|session|sessionid|ticket|password|apikey|api_key|jsessionid)$", RegexOptions.IgnoreCase);
        public static readonly Regex ProfilePath = new Regex(@"(?:[A-Za-z]:|//[^/]+/[^/]+)?/(?:Users|Documents and Settings)/[^/]+", RegexOptions.IgnoreCase);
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

    /// <summary>A free-form diagnostic line (own text only, never game memory).</summary>
    internal static void Note(string text) { try { if (On) Add("  note " + text); } catch { } }

    /// <summary>The non-sensitive flags GetQueryUGCResult wrote, read from our own details buffer (never the game's memory): shows exactly what a row looked like to the game.</summary>
    internal static void Details(uint index, byte[] b, int end)
    {
        try
        {
            if (!On) return;
            int I(int o) => BitConverter.ToInt32(b, o);
            ulong U(int o) => BitConverter.ToUInt64(b, o);
            int Z(int o, int max) { var n = 0; while (n < max && b[o + n] != 0) n++; return n; }
            var tags = Encoding.UTF8.GetString(b, 8187, Z(8187, 1024));
            var sb = new StringBuilder("  details index=" + index + " end=" + end);
            sb.Append(" eResult=").Append(I(8)).Append(" fileType=").Append(I(12)).Append(" creatorApp=").Append(I(16)).Append(" consumerApp=").Append(I(20));
            sb.Append(" titleLen=").Append(Z(24, 128)).Append(" descLen=").Append(Z(153, 7999));
            sb.Append(" ownerValid=").Append((U(8160) >> 32 == 0x01100001UL && (uint)U(8160) != 0) ? "yes" : "no").Append(" created=").Append(I(8168) != 0).Append(" updated=").Append(I(8172) != 0).Append(" addedToList=").Append(I(8176) != 0);
            sb.Append(" visibility=").Append(I(8180)).Append(" banned=").Append(b[8184] != 0).Append(" acceptedForUse=").Append(b[8185] != 0).Append(" tagsTruncated=").Append(b[8186] != 0);
            sb.Append(" tags=").Append(Redact((tags.Length > 80 ? tags.Substring(0, 80) : tags).Replace(',', '/')));
            sb.Append(" hFile=").Append(U(9216) != 0).Append(" hPreview=").Append(U(9224) != 0).Append(" fileNameLen=").Append(Z(9232, 259)).Append(" fileSize=").Append(I(9492)).Append(" previewSize=").Append(I(9496)).Append(" urlLen=").Append(Z(9500, 255));
            sb.Append(" up=").Append(I(9756)).Append(" down=").Append(I(9760)).Append(" children=").Append(I(9768));
            Add(sb.ToString());
        }
        catch { }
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
            if (t == "char*") return isConst ? Str(v, name) : (v == 0 ? "null" : "out");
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

    private static string Str(long p, string name = "")
    {
        if (p == 0) return "null";
        string s;
        try { s = N.ReadStr(p); } catch { return "?"; }
        if (name == "pSearchText" && s.Length > 40) s = s.Substring(0, 40);   // free text cannot be scrubbed: shown cut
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

    /// <summary>
    /// Redaction of one string argument. STRUCTURAL policy: a string is printed only when it is made of [A-Za-z0-9_.\-/: ] (at most 120 characters, trimmed);
    /// anything else is shown as &lt;str len=N&gt; (so no %, &amp;, =, ;, ?, #, @, backslash, comma, bracket, quote, control or non-ASCII character can carry a secret or inject a line).
    /// A string that passes but looks like a secret (bearer, cookie, key, token, JWT, SteamID in any form) is shown as &lt;redacted&gt;.
    /// URLs print scheme, host, path segments (each one allowed or &lt;seg&gt;; ;params dropped) and the query parameter NAMES, with a value only for a few known-harmless keys.
    /// </summary>
    internal static string Redact(string s)
    {
        if (s == null) return "";
        var t = s.Trim();
        if (t.Length == 0) return "";
        var m = Rx.Scheme.Match(t);
        if ((m.Success && !m.Groups[1].Value.Equals("file", StringComparison.OrdinalIgnoreCase)) || t.StartsWith("//", StringComparison.Ordinal))
            return Cap(Url(t, m.Success ? m.Length : 2));
        return Cap(Plain(t));
    }

    private static string Cap(string r) => r.Length > MaxString ? r.Substring(0, MaxString) + "..." : r;

    private static bool Allowed(string x) => x.Length <= 120 && Rx.Allow.IsMatch(x);

    /// <summary>True when the text looks like a credential or a SteamID in any spelling (checked on allowed text only).</summary>
    private static bool Secretish(string x)
    {
        if (Rx.Secretish.IsMatch(x) || Rx.TokenLike.IsMatch(x)) return true;
        if (Rx.HexRun.IsMatch(x) || Rx.SteamIdAny.IsMatch(x.Replace(" ", ""))) return true;
        if (Rx.Digits13.IsMatch(x.Replace(" ", "").Replace("-", ""))) return true;   // card numbers with separators, long ids
        foreach (var tok in x.Split(' ', ':')) if (Opaque(tok)) return true;
        return false;
    }

    /// <summary>An opaque token: 20+ letters/digits/_-./ without spaces that mixes letters and digits (hash, UUID, base64, API key), or any run of 20+ alphanumerics.</summary>
    internal static bool Opaque(string g)
    {
        if (g.Length < 20 || !Rx.OpaqueChars.IsMatch(g)) return false;
        return (g.Any(char.IsLetter) && g.Any(char.IsDigit)) || (Rx.Run20.IsMatch(g) && !Rx.CamelWords.IsMatch(g));
    }

    private static bool ValueOk(string k, string v)
    {
        if (!Rx.SafeVal.IsMatch(v) || Secretish(v) || Opaque(v)) return false;
        if (Rx.NumericKey.IsMatch(k)) return Rx.Digits.IsMatch(v);
        if (Rx.LangKey.IsMatch(k)) return Rx.Lang.IsMatch(v);
        return v.Length <= 24;
    }

    private static string Plain(string t)
    {
        if (!Allowed(t)) return "<str len=" + t.Length + ">";
        var isFile = t.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
        var p = isFile ? t.Substring(7) : t;
        if (isFile || ((Rx.Drive.IsMatch(p) || p.StartsWith("/", StringComparison.Ordinal)) && p.Count(c => c == '/') >= 2))
        {
            p = p.Substring(p.LastIndexOf('/') + 1);   // a path shows only its last segment (no user or folder names)
            if (Secretish(p)) return "<redacted>";
            return Rx.FileName.IsMatch(p) ? p : "<path>";   // only a file name is shown, never a folder (it may be a user name)
        }
        if (Secretish(t)) return "<redacted>";
        return t;
    }

    private static string Dec(string x) { try { return Uri.UnescapeDataString(x.Replace('+', ' ')); } catch { return x; } }

    private static string Url(string url, int afterScheme)
    {
        var scheme = afterScheme > 2 ? url.Substring(0, afterScheme - 3) : "";
        if (scheme.Length > 19) scheme = "<scheme>";
        var rest = url.Substring(afterScheme);
        var slash = rest.IndexOf('/');
        var auth = slash < 0 ? rest : rest.Substring(0, slash);
        var tail = slash < 0 ? "" : rest.Substring(slash);
        var at = auth.LastIndexOf('@');
        if (at >= 0) { var after = auth.Substring(at + 1); var cut = after.IndexOfAny(new[] { '?', '#' }); if (cut >= 0) { tail = after.Substring(cut) + tail; after = after.Substring(0, cut); } auth = after; }   // userinfo, whatever it holds, is dropped
        else { var cut = auth.IndexOfAny(new[] { '?', '#' }); if (cut >= 0) { tail = auth.Substring(cut) + tail; auth = auth.Substring(0, cut); } }
        var host = Allowed(auth) && !Secretish(auth) && !Opaque(auth) ? auth : "<host>";
        var f = tail.IndexOf('#'); if (f >= 0) tail = tail.Substring(0, f);
        var q = tail.IndexOf('?');
        var path = q < 0 ? tail : tail.Substring(0, q);
        var query = q < 0 ? "" : tail.Substring(q + 1);
        var segs = path.Split('/');
        var sb = new StringBuilder();
        var prevSecretWord = false;
        for (var i = 0; i < segs.Length && i < 24; i++)
        {
            var g = segs[i]; var sc = g.IndexOf(';'); if (sc >= 0) g = g.Substring(0, sc);
            string o;
            if (g.Length == 0) o = "";
            else if (!Allowed(g) || Secretish(g) || Opaque(g) || prevSecretWord) o = "<seg>";
            else o = g;
            prevSecretWord = Rx.SecretWord.IsMatch(g);
            if (i > 0) sb.Append('/');
            sb.Append(o);
        }
        // a key with slashes (AWS style) is split by the path: two neighbouring pieces that together look opaque are both hidden
        var outSegs = sb.ToString().Split('/');
        var chain = new List<string> { auth }; chain.AddRange(segs.Skip(1).Select(x => { var c = x.IndexOf(';'); return c >= 0 ? x.Substring(0, c) : x; }));
        var hide = new bool[chain.Count];
        for (var i = 0; i + 1 < chain.Count; i++)
            if (Opaque(chain[i] + "/" + chain[i + 1]) && Rx.EmbeddedDigit.IsMatch(chain[i] + "/" + chain[i + 1])) hide[i] = hide[i + 1] = true;
        if (hide[0]) host = "<host>";
        for (var i = 1; i < chain.Count && i < outSegs.Length; i++) if (hide[i] && outSegs[i].Length > 0) outSegs[i] = "<seg>";
        var r = (scheme.Length > 0 ? scheme + "://" : "//") + host + string.Join("/", outSegs);
        if (query.Length == 0) return r;
        var all = query.Split('&', ';').Where(x => x.Length != 0).ToList();
        var parts = new List<string>();
        foreach (var raw in all.Take(MaxArray))
        {
            var d = Dec(raw);
            var e = d.IndexOf('=');
            var k = (e < 0 ? d : d.Substring(0, e)).Normalize(NormalizationForm.FormKC);
            if (k.Length == 0) continue;
            if (!Rx.Name.IsMatch(k) || Opaque(k) || Rx.SteamIdAny.IsMatch(k) || Rx.HexRun.IsMatch(k) || Rx.Digits13.IsMatch(k.Replace("-", "")) || k.StartsWith("eyJ", StringComparison.Ordinal)) { parts.Add("<key>"); continue; }
            var v = e < 0 ? "" : d.Substring(e + 1);
            if (e >= 0 && Rx.SafeKey.IsMatch(k) && ValueOk(k, v)) parts.Add(k + "=" + v);
            else parts.Add(k);
        }
        return r + "?[" + string.Join(",", parts) + (all.Count > MaxArray ? ",+" + (all.Count - MaxArray) + " more" : "") + "]";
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
