using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// ISteamUGC queries (listing only). A query handle keeps the state its setters give; SendQueryUGCRequest asks the server (GET api/workshop/query) on a pool thread,
/// stores the rows in the handle and only then completes SteamUGCQueryCompleted_t (3401), so a read inside the callback works and a release at any moment is harmless.
/// A failure completes the same call with no rows and an EResult (3 no connection, 2 fail/malformed, 16 timeout). At most MaxLiveQueries handles are kept (oldest evicted).
/// The server counters (votes, subscriptions, favorites, views) are a read-only snapshot shown as they are; nothing here votes.
/// </summary>
internal static partial class SteamUGC
{
    internal const int MaxLiveQueries = 256, PageSize = 50, MaxIds = 4096, IdsPerRequest = 50, MaxConcurrentQueries = 4;
    /// <summary>Limits the server enforces (a violation is a 400): tags and cursor 64 characters without control characters, search text 128.</summary>
    private const int MaxTagChars = 64, MaxCursorChars = 64, MaxSearchChars = 128;
    /// <summary>Memory kept by finished queries, in characters of row text (a hostile server could otherwise fill 256 handles): per handle and in total; the oldest handles are dropped first.</summary>
    internal static int MaxHandleChars = 2_000_000, MaxTotalChars = 24_000_000;
    /// <summary>The server takes at most 32 tags per list (required and excluded each).</summary>
    private const int MaxTags = 32;
    /// <summary>Queued queries wait here for the dedicated workers (the shared thread pool is never blocked); a full queue fails the query at once.</summary>
    internal const int MaxQueuedQueries = 64;
    private static readonly BlockingCollection<Action> QueryWork = new BlockingCollection<Action>(MaxQueuedQueries);
    private static int _workersStarted;

    private static bool QueueQuery(Action work)
    {
        if (Interlocked.Exchange(ref _workersStarted, 1) == 0)
            for (var i = 0; i < MaxConcurrentQueries; i++)
                new Thread(() => { foreach (var w in QueryWork.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[UGC] query worker: " + ex.GetType().Name); } } }) { IsBackground = true, Name = "skynet-ugc-q" + i }.Start();
        return QueryWork.TryAdd(work);
    }
    private const int ETimeout = 16;

    /// <summary>Upper bound for one whole query (all requests of it), in ms; a self-test lowers it.</summary>
    internal static int QueryDeadlineMs = 12000;
    /// <summary>Longest server answer taken as data (characters; at most MaxConcurrentQueries are parsed at once).</summary>
    internal const int MaxAnswerChars = 4 * 1024 * 1024;

    private enum Kind { All, User, Ids }

    private sealed class Row { public ulong Id; public Item? It; }   // It == null: the id the server did not return (eResult 9 details)
    private sealed class Data { public int Result = EOk; public Row[] Rows = new Row[0]; public uint Total; public string Next = ""; public long Chars; }

    private sealed class Query
    {
        public Kind Kind; public int QueryType, Matching, ListType, SortOrder; public uint Creator, Consumer, Page, Account; public string Cursor = "";
        public List<ulong> Ids = new List<ulong>(); public List<string> Required = new List<string>(), Excluded = new List<string>(); public List<List<string>> Groups = new List<List<string>>();
        public int KvFilters; public bool MatchAny, OnlyIds, KvTags, LongDesc, Metadata, Children, Previews, TotalOnly; public string Search = "", Language = "";
        public uint TrendDays, CreatedFrom, CreatedTo, UpdatedFrom, UpdatedTo;
        public bool Sent; public Data? Done;
    }

    private static readonly Dictionary<ulong, Query> Queries = new Dictionary<ulong, Query>();
    private static ulong _nextQuery;
    internal static int LiveQueries { get { lock (L) return Queries.Count; } }
    private static int _qPending;
    private static readonly HashSet<ulong> HostedIds = new HashSet<ulong>();
    /// <summary>Explicit install root (a self-test or the launcher); null = Root() decides: SKYNET_WORKSHOP_ROOT, else DefaultRoot (game\\dota\\scripts\\vscripts\\skynet_ws, or GameDir\\SKYNET\\Workshop).</summary>
    internal static string? WorkshopRoot;

    // ---- handles ----

    private static long Add(Query q)
    {
        lock (L)
        {
            while (Queries.Count >= MaxLiveQueries) Queries.Remove(Queries.Keys.Min());   // the game never releases the by-id handles: oldest first
            var h = ++_nextQuery; Queries[h] = q; return (long)h;
        }
    }

    private static long NewAllQuery(int type, int matching, uint creator, uint consumer, string? cursor, uint page) =>
        Add(new Query { Kind = Kind.All, QueryType = type, Matching = matching, Creator = creator, Consumer = consumer, Page = Math.Max(1, Math.Min(page, 100000)), Cursor = cursor == null || cursor == "*" ? "" : Item.Cap(cursor, 256) });

    private static long NewUserQuery(uint account, int list, int matching, int sort, uint creator, uint consumer, uint page) =>
        Add(new Query { Kind = Kind.User, Account = account != 0 ? account : SessionAccount(), ListType = list, Matching = matching, SortOrder = sort, Creator = creator, Consumer = consumer, Page = Math.Max(1, Math.Min(page, 100000)) });

    /// <summary>The account of this session: derived from the SteamID the server answered (it may remap the account, UseActiveWebUser), else the configured one.</summary>
    private static uint SessionAccount() => Srv.SelfId > 76561197960265728UL && Srv.SelfId - 76561197960265728UL <= uint.MaxValue ? (uint)(Srv.SelfId - 76561197960265728UL) : Srv.C.AccountId;

    private static int _warmed;
    /// <summary>Called once when the game asks for ISteamUGC: starts the query workers and compiles the query path on a background thread (no network), so the first Send on the game thread does not pay for it.</summary>
    internal static void WarmUp()
    {
        if (Interlocked.Exchange(ref _warmed, 1) != 0) return;
        var t = new Thread(() =>
        {
            try
            {
                QueueQuery(() => { });
                var q = new Query { Kind = Kind.All, QueryType = 10, Matching = 10, Page = 1 }; q.Required.Add("warm"); q.Search = "warm";
                BuildPaths(q);
                var it = Item.From(J.Parse("{\"PublishedFileId\":1,\"Title\":\"w\",\"hosted\":true,\"tagList\":[\"a\"],\"keyValueTags\":[{\"key\":\"k\",\"value\":\"v\"}],\"previews\":[\"/p\"],\"package\":{\"revision\":1}}"));
                Details(1, it); Item.UrlOk("/x"); AbsoluteUrl("/x"); CleanSearch("w");
                var b = Marshal.AllocHGlobal(16); try { PutStr(b, 16, "w"); } finally { Marshal.FreeHGlobal(b); }
                new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite).Dispose();
            }
            catch { }
        }) { IsBackground = true, Name = "skynet-ugc-warm" };
        t.Start();
    }

    private static long NewIdsQuery(List<ulong> ids) => Add(new Query { Kind = Kind.Ids, Ids = ids });

    private static long Mut(long handle, Action<Query> a)
    {
        lock (L) if (Queries.TryGetValue((ulong)handle, out var q) && !q.Sent) a(q);
        return 1;
    }

    private static List<string> ReadStringArray(long p)   // SteamParamStringArray_t { const char **m_ppStrings; int32 m_nNumStrings; }
    {
        var l = new List<string>();
        if (p == 0) return l;
        var pp = Marshal.ReadIntPtr((IntPtr)p, 0); var n = Marshal.ReadInt32((IntPtr)p, 8);
        if (pp == IntPtr.Zero || n <= 0) return l;
        for (var i = 0; i < Math.Min(n, 64); i++) { var t = N.ReadStr((long)Marshal.ReadIntPtr(pp, i * 8)); if (t.Length > 0) l.Add(Item.Cap(t, 255)); }
        return l;
    }

    // ---- request ----

    private static bool ItemsType(int m) => m == -1 || m == 0 || m == 1 || m == 2 || m == 10;   // everything else (collections, art, videos, guides...) has no rows

    private static string Esc(string s) => Uri.EscapeDataString(s);
    private static bool Clean(string s, int max) => s.Length <= max && !s.Any(char.IsControl);
    /// <summary>Search text as the server accepts it: control characters become spaces, at most 128 characters.</summary>
    internal static string CleanSearch(string s) { var b = new StringBuilder(); foreach (var c in s) { if (b.Length >= MaxSearchChars) break; b.Append(char.IsControl(c) ? ' ' : c); } return b.ToString(); }

    /// <summary>The GET paths of a query (several only for by-id queries, IdsPerRequest ids each); null = nothing to ask (empty answer).</summary>
    private static List<string>? BuildPaths(Query q)
    {
        var l = new List<string>();
        if (q.Kind == Kind.Ids)
        {
            for (var i = 0; i < q.Ids.Count; i += IdsPerRequest)
                l.Add("api/workshop/query?pageSize=" + PageSize + "&ids=" + string.Join(",", q.Ids.Skip(i).Take(IdsPerRequest).Select(x => x.ToString(CultureInfo.InvariantCulture))));
            return l;
        }
        if (!ItemsType(q.Matching)) return null;
        var reqTags = q.Required.Concat(q.Groups.Where(g => g.Count == 1).Select(g => g[0])).Distinct().ToList();   // a one-tag group is a required tag; wider groups are not sent (the contract has no field)
        if (reqTags.Count > MaxTags || q.Excluded.Count > MaxTags || reqTags.Concat(q.Excluded).Any(t => t.IndexOf(',') >= 0 || !Clean(t, MaxTagChars))) return null;   // a comma cannot be carried by the list parameter and the server refuses long / control-character / too many tags: such a query matches nothing
        if (q.Cursor.Length > 0 && !Clean(q.Cursor, MaxCursorChars)) return null;
        var sb = new StringBuilder("api/workshop/query?");
        if (q.Kind == Kind.User)
        {
            string list;
            switch (q.ListType) { case 6: list = "subscribed"; break; case 5: list = "favorited"; break; case 0: list = "published"; break; default: return null; }
            sb.Append("list=").Append(list).Append("&userSort=").Append(q.SortOrder).Append("&accountId=").Append(q.Account).Append("&page=").Append(q.Page).Append("&pageSize=").Append(PageSize);
        }
        else
        {
            sb.Append("kind=botscript&sort=").Append(q.QueryType);
            if (q.Cursor.Length > 0) sb.Append("&cursor=").Append(Esc(q.Cursor)); else sb.Append("&page=").Append(q.Page);
            sb.Append("&pageSize=").Append(PageSize);
        }
        // filters (the server applies them to the all-items query and to user lists)
        if (reqTags.Count > 0) sb.Append("&tags=").Append(Esc(string.Join(",", reqTags)));
        if (q.MatchAny) sb.Append("&tagsAny=1");
        if (q.Excluded.Count > 0) sb.Append("&exclude=").Append(Esc(string.Join(",", q.Excluded)));
        if (q.Search.Length > 0) sb.Append("&q=").Append(Esc(q.Search));
        if (q.TotalOnly) sb.Append("&totalOnly=1");
        if (q.UpdatedFrom > 0) sb.Append("&updatedFrom=").Append(q.UpdatedFrom);
        if (q.UpdatedTo > 0) sb.Append("&updatedTo=").Append(q.UpdatedTo);
        l.Add(sb.ToString());
        return l;
    }

    private static long SendQuery(IfaceObj o, ulong handle)
    {
        Query? q; List<string>? paths;
        lock (L)
        {
            if (!Queries.TryGetValue(handle, out q) || q.Sent) return 0;
            q.Sent = true;
            paths = BuildPaths(q);
        }
        var call = Hub.NewCall(o.Gs);
        Interlocked.Increment(ref _qPending);
        var gate = 0; Timer? timer = null;
        void Finish(Data d)
        {
            if (Interlocked.Exchange(ref gate, 1) != 0) return;   // the first of the answer and the deadline wins
            try
            {
                timer?.Dispose();
                lock (L)
                {
                    if (Queries.TryGetValue(handle, out var live)) live.Done = d;   // BEFORE the call result: a read in the callback sees the rows; a released handle is simply gone
                    while (Queries.Count > 1 && Queries.Values.Sum(x => x.Done?.Chars ?? 0) > MaxTotalChars) { var old = Queries.Keys.Min(); if (old == handle) break; Queries.Remove(old); }   // memory budget: oldest handles go first
                }
                var n = (uint)d.Rows.Length; var total = Math.Max(d.Total, n);
                var nb = Encoding.UTF8.GetBytes(d.Next); var nl = Math.Min(nb.Length, 255);
                while (nl > 0 && nl < nb.Length && (nb[nl] & 0xC0) == 0x80) nl--;
                var data = N.Struct(280, b => { N.W64(b, 0, handle); N.W32(b, 8, d.Result); N.W32(b, 12, (int)n); N.W32(b, 16, unchecked((int)total)); Array.Copy(nb, 0, b, 21, nl); });   // SteamUGCQueryCompleted_t
                Hub.CompleteCall(call, 3401, data);
            }
            catch (Exception ex) { Log.W("[UGC] query completion failed: " + ex.Message); }
            finally { Interlocked.Decrement(ref _qPending); }
        }
        if (paths == null) { Finish(new Data()); return (long)call; }
        var until = Environment.TickCount + QueryDeadlineMs;
        timer = new Timer(_ => { Log.W("[UGC] query timed out"); Finish(new Data { Result = ETimeout }); }, null, QueryDeadlineMs, Timeout.Infinite);
        var queued = QueueQuery(() =>
        {
            Data d;
            try { d = Volatile.Read(ref gate) == 0 ? Fetch(q, paths, until, () => Volatile.Read(ref gate) != 0) : new Data { Result = ETimeout }; }   // a query that waited past its deadline is skipped
            catch (TimeoutException) { d = new Data { Result = ETimeout }; }
            catch (Exception ex) { Log.W("[UGC] query failed: " + ex.GetType().Name); d = new Data { Result = EFail }; }
            Finish(d);
        });
        if (!queued) { Log.W("[UGC] query queue full"); Finish(new Data { Result = ETimeout }); }   // overloaded: fail fast, never block the game or the pool
        return (long)call;
    }

    private static Data Fail(int r) => new Data { Result = r };

    /// <summary>One server call with the HTTP outcome mapped: unreachable / 5xx = null (no connection), other 4xx = exception (fail), 429 = one short wait then Timeout.</summary>
    private static object? Ask(string path, int until, Func<bool> cancelled)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (cancelled() || Environment.TickCount - until >= 0) throw new TimeoutException();
            LastStatus = 0; LastRetryAfter = 0;
            var o = Server("GET", path, null);
            if (o != null) return o;
            var st = LastStatus;
            if (st == 429)
            {
                var wait = Math.Max(1, LastRetryAfter);
                if (attempt > 0 || wait > 3 || Environment.TickCount + wait * 1000 - until >= 0) throw new TimeoutException();   // never hammer: one retry, only after a short Retry-After
                Thread.Sleep(wait * 1000); continue;
            }
            if (st >= 400 && st < 500) throw new InvalidOperationException("HTTP " + st);   // the server refused the request: a failure, not a lost connection
            return null;
        }
    }

    private static Data Fetch(Query q, List<string> paths, int until, Func<bool> cancelled)
    {
        var rows = new List<Row>(); uint total = 0; var next = ""; long chars = 0;
        var byId = new Dictionary<ulong, Item>();
        foreach (var path in paths)
        {
            var o = Ask(path, until, cancelled);
            if (o == null) return Fail(ENoConnection);
            var items = J.Get(o, "items");
            if (!(o is IDictionary<string, object>) || !(items is System.Collections.IEnumerable) || items is string || items is IDictionary<string, object>) return Fail(EFail);   // malformed
            var got = 0;
            foreach (var x in (System.Collections.IEnumerable)items)
            {
                if (got++ >= PageSize) break;
                var it = Item.From(x);
                if (it == null || it.Id == 0) continue;
                if (it.Hosted) { NoteHosted(it.Id); NoteRevision(it); }
                if (chars > MaxHandleChars) continue;   // enough kept for one handle
                chars += it.Weight();
                if (q.Kind == Kind.Ids) byId[it.Id] = it; else if (!q.TotalOnly && rows.Count < PageSize) rows.Add(new Row { Id = it.Id, It = it });
            }
            if (q.Kind != Kind.Ids) { total = Item.U32(J.U64(o, "total")); next = Item.Cap(J.S(o, "nextCursor"), 255); }
        }
        if (q.Kind == Kind.Ids)
        {
            foreach (var id in q.Ids) rows.Add(new Row { Id = id, It = byId.TryGetValue(id, out var f) ? f : null });
            total = (uint)rows.Count;
        }
        AutoSyncSoon();   // the rows may have shown a newer revision or the subscriptions of the account: start what is missing
        return new Data { Rows = rows.ToArray(), Total = total, Next = next, Chars = chars };
    }

    /// <summary>Blocks until every sent query completed (self-test).</summary>
    private static void DrainQueries() { var t = Environment.TickCount; while (Volatile.Read(ref _qPending) > 0 && Environment.TickCount - t < 15000) Thread.Sleep(2); }

    // ---- readers ----

    private static Item? ItemAt(ulong handle, uint index)
    {
        lock (L) return Queries.TryGetValue(handle, out var q) && q.Done != null && index < (uint)q.Done.Rows.Length ? q.Done.Rows[index].It : null;
    }

    private static long GetResult(ulong handle, uint index, IntPtr dest, int end)
    {
        Row row; bool longDesc;
        lock (L)
        {
            if (!Queries.TryGetValue(handle, out var q) || q.Done == null || index >= (uint)q.Done.Rows.Length || dest == IntPtr.Zero) return 0;
            row = q.Done.Rows[index]; longDesc = q.LongDesc;
        }
        var det = Details(row.Id, row.It, longDesc);
        Marshal.Copy(det, 0, dest, end);
        if (UgcTrace.On) UgcTrace.Details(index, det, end);
        return 1;
    }

    private static List<string> TagsOf(Item? it)
    {
        if (it == null) return new List<string>();
        return it.TagList ?? it.Tags.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
    }

    private static List<KeyValuePair<string, string>>? KvOf(ulong handle, uint index)
    {
        bool kv; lock (L) kv = Queries.TryGetValue(handle, out var q) && q.KvTags;
        return kv ? ItemAt(handle, index)?.Kv : null;
    }

    private static string AbsoluteUrl(string u) => u.StartsWith("/", StringComparison.Ordinal) ? Srv.C.Server.TrimEnd('/') + u : u;

    /// <summary>Copies s as UTF-8 plus a NUL into a caller buffer of cch bytes, cutting between characters; false for a null/empty buffer.</summary>
    internal static bool PutStr(IntPtr dst, uint cch, string s)
    {
        if (dst == IntPtr.Zero || cch == 0) return false;
        var u = Encoding.UTF8.GetBytes(s ?? "");
        var n = (int)Math.Min((uint)u.Length, cch - 1);
        while (n > 0 && n < u.Length && (u[n] & 0xC0) == 0x80) n--;
        if (n > 0) Marshal.Copy(u, 0, dst, n);
        Marshal.WriteByte(dst, n, 0);
        return true;
    }

    private static bool AdditionalPreview(ulong handle, uint index, uint pi, IntPtr url, uint cchUrl, IntPtr name, uint cchName, IntPtr type)
    {
        var it = ItemAt(handle, index);
        if (it == null || pi >= (uint)it.Previews.Count) return false;
        PutStr(url, cchUrl, AbsoluteUrl(it.Previews[(int)pi])); PutStr(name, cchName, "");
        if (type != IntPtr.Zero) Marshal.WriteInt32(type, 0);   // k_EItemPreviewType_Image
        return true;
    }

    /// <summary>EItemStatistic -> the server snapshot: 0 and 3 subscriptions, 1 and 4 favorites, 6 views; the others from the DTO Stats map or 0. Written with the width of the spec (4 or 8 bytes).</summary>
    private static long Statistic(ulong handle, uint index, uint stat, IntPtr dst, int width)
    {
        var it = ItemAt(handle, index);
        if (it == null || stat > 12 || dst == IntPtr.Zero) return 0;
        ulong v;
        switch (stat) { case 0: case 3: v = it.Subscriptions; break; case 1: case 4: v = it.Favorited; break; case 6: v = it.Views; break; default: v = 0; break; }
        if (v == 0 && it.Stats.TryGetValue((int)stat, out var sv)) v = sv;   // an older server's Stats map
        if (width == 4) Marshal.WriteInt32(dst, unchecked((int)(uint)Math.Min(v, uint.MaxValue)));
        else Marshal.WriteInt64(dst, unchecked((long)v));
        return 1;
    }

    // ---- hosted items: installed only with the ownership marker ----

    /// <summary>A newer revision seen in a listing makes a subscribed item NeedsUpdate (the marker revision is compared with it).</summary>
    private static void NoteRevision(Item it)
    {
        lock (L) if (_subs.TryGetValue(it.Id, out var s) && s.Item != null && it.Revision > s.Item.Revision) { s.Item.Revision = it.Revision; if (it.PackageSha.Length > 0) s.Item.PackageSha = it.PackageSha; if (it.PackageSize > 0) s.Item.PackageSize = it.PackageSize; }
    }

    private static void NoteHosted(ulong id) { lock (HostedIds) { if (HostedIds.Count < 8192) HostedIds.Add(id); } }

    private static bool IsHosted(ulong id, Sub? s) { if (s != null && s.Item != null && s.Item.Hosted) return true; lock (HostedIds) return HostedIds.Contains(id); }

    /// <summary>How long a marker read is reused (ms). P3 writes the marker: it must call InvalidateMarker(id) after writing or removing one.</summary>
    internal static int MarkerTtlMs = 2000;
    private static readonly Dictionary<ulong, (int Tick, bool Ok, int Rev, (string Folder, ulong Size, uint Time) Info)> MarkerCache = new Dictionary<ulong, (int, bool, int, (string, ulong, uint))>();
    internal static void InvalidateMarker(ulong id) { lock (MarkerCache) MarkerCache.Remove(id); }

    private static bool Marker(ulong id, out int rev, out (string Folder, ulong Size, uint Time) info)
    {
        lock (MarkerCache)
            if (MarkerTtlMs > 0 && MarkerCache.TryGetValue(id, out var c) && Environment.TickCount - c.Tick < MarkerTtlMs) { rev = c.Rev; info = c.Info; return c.Ok; }
        var ok = ReadMarker(id, out rev, out info);
        lock (MarkerCache) { if (MarkerCache.Count > 1024) MarkerCache.Clear(); MarkerCache[id] = (Environment.TickCount, ok, rev, info); }
        return ok;
    }

    private static bool ReadMarker(ulong id, out int rev, out (string Folder, ulong Size, uint Time) info)
    {
        rev = 0; info = default;
        var root = Root();
        if (string.IsNullOrEmpty(root)) return false;
        try
        {
            var file = Path.Combine(root!, "_skynet-state", id.ToString(CultureInfo.InvariantCulture) + ".json");
            if (!File.Exists(file) || new FileInfo(file).Length > 65536) return false;
            var m = J.Parse(File.ReadAllText(file));
            if (!(m is IDictionary<string, object>) || !MarkerIsOurs(root!, id, out _)) return false;   // same ownership rule as the install and the removal (source, id, app)
            var folder = Path.Combine(root!, "Content", Srv.C.AppId.ToString(CultureInfo.InvariantCulture), id.ToString(CultureInfo.InvariantCulture));   // derived, never read from the marker
            if (!Directory.Exists(folder) || WorkshopPackage.IsReparse(folder) || WorkshopPackage.IsReparse(root!) || WorkshopPackage.IsReparse(Path.Combine(root!, "Content")) || WorkshopPackage.IsReparse(Path.GetDirectoryName(folder)!) || WorkshopPackage.IsReparse(Path.GetDirectoryName(file)!)) return false;
            rev = J.I(m, "revision");
            info = (Path.GetFullPath(folder), J.U64(m, "size"), (uint)Math.Min(J.U64(m, "installedAt"), uint.MaxValue));
            return true;
        }
        catch { return false; }
    }

    private static long HostedState(ulong id, Sub s)
    {
        var dl = DlFlags(id);                                                     // 32 queued, 16 running
        if (!Marker(id, out var rev, out _)) return 1 | 8 | dl;
        return (s.Item.Revision > 0 && rev < s.Item.Revision ? 1 | 4 | 8 : 1 | 4) | dl;
    }

    private static bool HostedInstall(ulong id, out (string Folder, ulong Size, uint Time) info) => Marker(id, out _, out info);
}
