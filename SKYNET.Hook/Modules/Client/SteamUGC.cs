using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// ISteamUGC (STEAMUGC_INTERFACE_VERSION001..021), a Workshop client following the legacy steam_api SteamUGC + WorkshopManager (tag legacy-steam-api).
///  - State: the subscriptions the session response carries (WorkshopSubscriptions; only items of this app), ordered by subscription time then id (GetSubscribedItems, item state).
///  - Queries (SteamUGC.Query.cs): handles start at 1 (invalid = 0xFFFFFFFFFFFFFFFF); the setters keep their state per live handle; SendQueryUGCRequest asks the server (GET api/workshop/query)
///    on a pool thread and completes SteamUGCQueryCompleted_t (3401) after the rows are stored in the handle; GetQueryUGCResult writes a SteamUGCDetails_t and the tag, key/value tag, preview,
///    metadata, statistic accessors read the stored rows. A failure completes with no rows and an EResult. Votes, subscriptions, favorites and views are the server's read-only snapshot.
///    RequestUGCDetails completes 3402 on the worker (cached item or GET api/workshop/items/{id}).
///  - SubscribeItem: for an item the server reports as hosted only POST .../subscribe; otherwise it registers a locally installed item (workshop-item.json) with PUT api/workshop/items/{id} first.
///    It completes RemoteStorageSubscribePublishedFileResult_t (1313), posting ItemInstalled_t (3405) when the content folder exists; UnsubscribeItem completes 1315.
///    Start/StopPlaytimeTracking complete 3410/3411. GetItemState / GetItemInstallInfo resolve the content folder on disk, except for hosted items, which count as installed only with the SKYNET marker.
///  - Hosted items download and install through SteamUGC.Download.cs (DownloadItem, GetItemDownloadInfo); publishing, voting, favorites and dependencies stay default slots: the legacy refused them and a default slot answers the same 0 / false / invalid call.
/// SteamUGCDetails_t grew over the SDK releases and a caller of an OLD interface version allocated the OLD size, so the writer never writes past a prefix that is
/// valid for the version (rule, verified against the SDK 1.65 header for the full struct): the full 9784 bytes only for version 021 (through m_ulTotalFilesSize);
/// versions 009..020 stop after m_unNumChildren (9772, the struct is at least 9776 bytes: votes, score and children exist since the voting/collection releases and
/// m_ulTotalFilesSize came last); versions 001..008 and every slot named *_old (a displaced older slot) stop after m_rgchURL (9756). Where the exact release is not
/// verifiable the smaller prefix is used; a field beyond the prefix reads as zero because the caller zeroes nothing for it and the callback buffer is zero filled.
/// r[0] = this; handles are the full register; bool results are the low byte.
/// </summary>
internal static partial class SteamUGC
{
    private const ulong InvalidQuery = ulong.MaxValue;
    private const int EOk = 1, ENoConnection = 3, EFail = 2, EFileNotFound = 9;

    public sealed class Item
    {
        public ulong Id, Owner; public long PreviewSize; public uint Creator, Consumer, Created, Updated, Up, Down; public int FileType, Visibility; public long FileSize, TotalFilesSize;
        public string Title = "", Description = "", Tags = "", FileName = "", Metadata = "", PreviewUrl = ""; public bool Banned, Accepted = true; public float Score;
        /// <summary>Hosted by the server (carries a Package or says Hosted); Revision = the package revision; the counters are the server's read-only snapshot (0 when absent).</summary>
        public bool Hosted; public int Revision; public ulong Subscriptions, Favorited, Views; public string PackageSha = ""; public long PackageSize;
        public List<string>? TagList; public List<KeyValuePair<string, string>> Kv = new List<KeyValuePair<string, string>>(); public List<string> Previews = new List<string>();
        public Dictionary<int, ulong> Stats = new Dictionary<int, ulong>();

        public static Item? From(object? o)
        {
            if (!(o is IDictionary<string, object>)) return null;
            var it = new Item
            {
                Id = J.U64(o, "PublishedFileId"), Creator = (uint)J.U64(o, "CreatorAppId"), Consumer = (uint)J.U64(o, "ConsumerAppId"), Owner = J.U64(o, "OwnerSteamId"),
                FileType = J.I(o, "FileType"), Title = J.S(o, "Title"), Description = J.S(o, "Description"), Tags = J.S(o, "Tags"), FileName = J.S(o, "FileName"),
                Metadata = J.S(o, "Metadata"), PreviewUrl = J.S(o, "PreviewUrl"), Visibility = J.I(o, "Visibility"), Banned = J.B(o, "Banned"), PreviewSize = (long)Math.Min(J.U64(o, "PreviewSize"), int.MaxValue),
                Created = U32(J.U64(o, "TimeCreated")), Updated = U32(J.U64(o, "TimeUpdated")), Up = U32(J.U64(o, "VotesUp")), Down = U32(J.U64(o, "VotesDown")),
            };
            it.Title = Cap(it.Title, 256); it.Description = Cap(it.Description, 8000); it.Tags = Cap(it.Tags, 1100); it.FileName = Cap(it.FileName, 300); it.Metadata = Cap(it.Metadata, 4096); it.PreviewUrl = UrlOk(Cap(it.PreviewUrl, 512));
            var pkg = J.Get(o, "Package");
            it.Hosted = J.B(o, "Hosted") || pkg is IDictionary<string, object>;
            it.Revision = J.I(pkg, "Revision"); it.PackageSha = Cap(J.S(pkg, "Sha256"), 64); it.PackageSize = (long)Math.Min(J.U64(pkg, "Size"), long.MaxValue);
            it.Subscriptions = J.U64(o, "Subscriptions"); if (it.Subscriptions == 0) it.Subscriptions = J.U64(o, "Subscribers");
            it.Favorited = J.U64(o, "Favorited"); it.Views = J.U64(o, "Views");
            if (J.Get(o, "Stats") is IDictionary<string, object> st)
                foreach (var kv in st) if (it.Stats.Count < 32 && int.TryParse(kv.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var k)) { try { var v = Convert.ToDecimal(kv.Value, CultureInfo.InvariantCulture); if (v >= 0 && v <= ulong.MaxValue) it.Stats[k] = (ulong)v; } catch { } }
            if (J.Get(o, "TagList") is System.Collections.IEnumerable tl && !(J.Get(o, "TagList") is string))
            {
                it.TagList = new List<string>();
                foreach (var t in tl) { if (it.TagList.Count >= 32) break; var ts = Cap(t?.ToString() ?? "", 128); if (ts.Length > 0) it.TagList.Add(ts); }
                if (it.Tags.Length == 0) it.Tags = Cap(string.Join(",", it.TagList), 1100);
            }
            foreach (var kv in J.L(o, "KeyValueTags"))
            {
                if (it.Kv.Count >= 16) break;
                var k = Cap(J.S(kv, "k").Length > 0 ? J.S(kv, "k") : J.S(kv, "Key"), 128); var v = Cap(J.Get(kv, "v") != null ? J.S(kv, "v") : J.S(kv, "Value"), 512);
                if (k.Length > 0) it.Kv.Add(new KeyValuePair<string, string>(k, v));
            }
            foreach (var pv in J.L(o, "Previews"))
            {
                if (it.Previews.Count >= 8) break;
                var u = UrlOk(Cap(pv is string ps ? ps : J.S(pv, "Url"), 512)); if (u.Length > 0) it.Previews.Add(u);
            }
            if (J.Get(o, "AcceptedForUse") is bool b) it.Accepted = b;
            try { it.FileSize = Convert.ToInt64(J.Get(o, "FileSize") ?? 0, CultureInfo.InvariantCulture); it.TotalFilesSize = Convert.ToInt64(J.Get(o, "TotalFilesSize") ?? 0, CultureInfo.InvariantCulture); } catch { }
            try { it.Score = Convert.ToSingle(J.Get(o, "Score") ?? 0, CultureInfo.InvariantCulture); } catch { }
            if (J.Get(o, "Score") == null && it.Up + (ulong)it.Down > 0) it.Score = (float)((double)it.Up / ((double)it.Up + it.Down));   // P1c sends the votes but no score
            return it;
        }

        /// <summary>Characters of text this row keeps (memory accounting of a query).</summary>
        internal long Weight() => Title.Length + Description.Length + Tags.Length + FileName.Length + Metadata.Length + PreviewUrl.Length + 64
            + (TagList?.Sum(x => x.Length + 8) ?? 0) + Kv.Sum(x => x.Key.Length + x.Value.Length + 16) + Previews.Sum(x => x.Length + 8);

        /// <summary>A preview address is kept only when it is server-relative ("/...") or an absolute http(s) URL; anything else is dropped.</summary>
        internal static string UrlOk(string u) => u.StartsWith("/", StringComparison.Ordinal) && !u.StartsWith("//", StringComparison.Ordinal) || u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? u : "";

        internal static uint U32(ulong v) => v > uint.MaxValue ? uint.MaxValue : (uint)v;
        internal static string Cap(string s, int n) => s.Length > n ? s.Substring(0, n) : s;

        public Dictionary<string, object> ToDict()
        {
            var d = ToDict0();
            if (Hosted) { d["Hosted"] = true; d["Package"] = new Dictionary<string, object> { ["Revision"] = Revision, ["Sha256"] = PackageSha, ["Size"] = PackageSize }; d["Subscriptions"] = Subscriptions; d["Favorited"] = Favorited; d["Views"] = Views; }
            return d;
        }

        private Dictionary<string, object> ToDict0() => new Dictionary<string, object>
        {
            ["PublishedFileId"] = Id, ["CreatorAppId"] = Creator, ["ConsumerAppId"] = Consumer, ["OwnerSteamId"] = Owner, ["FileType"] = FileType, ["Title"] = Title,
            ["Description"] = Description, ["Tags"] = Tags, ["FileName"] = FileName, ["Metadata"] = Metadata, ["PreviewUrl"] = PreviewUrl, ["Visibility"] = Visibility,
            ["Banned"] = Banned, ["PreviewSize"] = PreviewSize, ["AcceptedForUse"] = Accepted, ["TimeCreated"] = Created, ["TimeUpdated"] = Updated, ["FileSize"] = FileSize, ["TotalFilesSize"] = TotalFilesSize,
            ["VotesUp"] = Up, ["VotesDown"] = Down, ["Score"] = Score,
        };
    }

    private sealed class Sub { public ulong Id; public DateTime At; public bool Disabled; public Item Item = null!; }

    private static readonly object L = new object();
    private static Dictionary<ulong, Sub> _subs = new Dictionary<ulong, Sub>();
    private static readonly Dictionary<ulong, (string Folder, ulong Size, uint Time)> Installs = new Dictionary<ulong, (string, ulong, uint)>();
    private static readonly BlockingCollection<Action> Work = new BlockingCollection<Action>();
    private static int _started;

    /// <summary>The server round trip (method, path, body -> parsed JSON or null); a self-test replaces it.</summary>
    /// <summary>Always calls DefaultServer through a lambda: a plain `= DefaultServer` would capture null (static initializers run in text order, DefaultServer is declared below).</summary>
    internal static Func<string, string, object?, object?> Server = (method, path, body) => DefaultServer(method, path, body);

    internal static readonly Func<string, string, object?, object?> DefaultServer = (method, path, body) =>
    {
        LastStatus = 0; LastRetryAfter = 0;
        var query = path.StartsWith("api/workshop/query", StringComparison.Ordinal);
        string? t; int st;
        try { Srv.ReadLimit = query ? MaxAnswerChars : 0; t = Srv.Call(method, path, body, 8000, out st); }
        finally { Srv.ReadLimit = 0; }
        LastStatus = Srv.Oversize ? 413 : st; LastRetryAfter = Srv.RetryAfterSec;
        if (t == null || st / 100 != 2) { Log.W(DiagMarkers.UgcPrefix + method + " " + (path.IndexOf('?') < 0 ? path : path.Substring(0, path.IndexOf('?'))) + DiagMarkers.UgcHttpInfix + LastStatus); return null; }   // endpoint only: the query carries the user's search text
        return J.Parse(t) ?? new Dictionary<string, object>();
    };

    /// <summary>HTTP status / Retry-After seconds of the last Server call on this thread (0 when the server could not be reached; a self-test fake may set them).</summary>
    [ThreadStatic] internal static int LastStatus, LastRetryAfter;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;   // the Workshop client completes its calls on the client queue
        var old = row.Name.EndsWith("_old", StringComparison.Ordinal);
        var m = old ? row.Name.Substring(0, row.Name.Length - 4) : row.Name;
        switch (m)
        {
            case "CreateQueryUserUGCRequest": return (o, r) => NewUserQuery((uint)r[1], (int)r[2], (int)r[3], (int)r[4], (uint)r[5], (uint)r[6], (uint)r[7]);
            case "CreateQueryAllUGCRequest": case "CreateQueryAllUGCRequestPage": case "CreateQueryAllUGCRequestCursor":
            {
                var cursor = row.ParamTypes.Length > 4 && row.ParamTypes[4].Contains("char");   // the 012+ specs have both overloads under one name: the last parameter tells
                return (o, r) => NewAllQuery((int)r[1], (int)r[2], (uint)r[3], (uint)r[4], cursor ? N.ReadStr(r[5]) : null, cursor ? 0 : (uint)r[5]);
            }
            case "CreateQueryUGCDetailsRequest": return (o, r) => r[1] == 0 || (uint)r[2] == 0 ? unchecked((long)InvalidQuery) : NewIdsQuery(Ids(r[1], (uint)r[2]));
            case "SendQueryUGCRequest": return (o, r) => SendQuery(o, (ulong)r[1]);
            case "GetQueryUGCResult": return (o, r) => GetResult((ulong)r[1], (uint)r[2], (IntPtr)r[3], DetailsEnd(o.Spec, old));
            case "ReleaseQueryUGCRequest": return (o, r) => { lock (L) return Queries.Remove((ulong)r[1]) ? 1 : 0; };
            case "GetQueryUGCNumTags": return (o, r) => TagsOf(ItemAt((ulong)r[1], (uint)r[2])).Count;
            case "GetQueryUGCTag": case "GetQueryUGCTagDisplayName": return (o, r) => { var t = TagsOf(ItemAt((ulong)r[1], (uint)r[2])); var i = (uint)r[3]; return i < (uint)t.Count && PutStr((IntPtr)r[4], (uint)r[5], t[(int)i]) ? 1 : 0; };
            case "GetQueryUGCPreviewURL": return (o, r) => { var it = ItemAt((ulong)r[1], (uint)r[2]); var u = it == null ? "" : AbsoluteUrl(it.PreviewUrl); var ok = u.Length > 0 && PutStr((IntPtr)r[3], (uint)r[4], u); if (UgcTrace.On) UgcTrace.Note("PreviewURL index=" + (uint)r[2] + " len=" + u.Length + " cch=" + (uint)r[4] + " -> " + ok); return ok ? 1 : 0; };
            case "GetQueryUGCMetadata": return (o, r) => { var it = ItemAt((ulong)r[1], (uint)r[2]); return it != null && it.Metadata.Length > 0 && PutStr((IntPtr)r[3], (uint)r[4], it.Metadata) ? 1 : 0; };
            case "GetQueryUGCChildren": return (o, r) => 0;   // the server has no collections
            case "GetQueryUGCStatistic": { var w = row.ParamTypes.Length > 3 && row.ParamTypes[3].Replace(" ", "").StartsWith("uint32", StringComparison.Ordinal) ? 4 : 8; return (o, r) => Statistic((ulong)r[1], (uint)r[2], (uint)r[3], (IntPtr)r[4], w); }
            case "GetQueryUGCNumAdditionalPreviews": return (o, r) => ItemAt((ulong)r[1], (uint)r[2])?.Previews.Count ?? 0;
            case "GetQueryUGCAdditionalPreview": return (o, r) => AdditionalPreview((ulong)r[1], (uint)r[2], (uint)r[3], (IntPtr)r[4], (uint)r[5], (IntPtr)r[6], (uint)r[7], (IntPtr)r[8]) ? 1 : 0;
            case "GetQueryUGCNumKeyValueTags": return (o, r) => KvOf((ulong)r[1], (uint)r[2])?.Count ?? 0;
            case "GetQueryFirstUGCKeyValueTag": return (o, r) => { var kv = KvOf((ulong)r[1], (uint)r[2]); var k = N.ReadStr(r[3]); if (kv == null) return 0; foreach (var p in kv) if (p.Key == k) return PutStr((IntPtr)r[4], (uint)r[5], p.Value) ? 1 : 0; return 0; };
            case "GetQueryUGCKeyValueTag": return (o, r) => { var kv = KvOf((ulong)r[1], (uint)r[2]); var i = (uint)r[3]; return kv != null && i < (uint)kv.Count && PutStr((IntPtr)r[4], (uint)r[5], kv[(int)i].Key) & PutStr((IntPtr)r[6], (uint)r[7], kv[(int)i].Value) ? 1 : 0; };
            case "RequestUGCDetails": return (o, r) => RequestDetails(o, (ulong)r[1], DetailsEnd(o.Spec, old));
            case "SubscribeItem": return (o, r) => Subscribe(o, (ulong)r[1]);
            case "UnsubscribeItem": return (o, r) => Unsubscribe(o, (ulong)r[1]);
            case "GetNumSubscribedItems": { var f = row.ParamNames.Length == 1; return (o, r) => { AutoSyncSoon(); return Subscribed(f && (r[1] & 0xFF) != 0).Count; }; }
            case "GetSubscribedItems": { var f = row.ParamNames.Length == 3; return (o, r) => { AutoSyncSoon(); return GetSubscribed((IntPtr)r[1], (uint)r[2], f && (r[3] & 0xFF) != 0); }; }
            case "GetItemState": return (o, r) => ItemState((ulong)r[1]);
            case "GetItemInstallInfo": { var legacy = Array.IndexOf(row.ParamNames, "pbLegacyItem") >= 0; var stamp = Array.IndexOf(row.ParamNames, "punTimeStamp") >= 0; return (o, r) => InstallInfo((ulong)r[1], (IntPtr)r[2], (IntPtr)r[3], (uint)r[4], row.ParamNames.Length > 4 ? (IntPtr)r[5] : IntPtr.Zero, stamp, legacy); }
            case "DownloadItem": return (o, r) => StartDownload((ulong)r[1], o.Gs) ? 1 : 0;
            case "GetItemDownloadInfo": return (o, r) => DownloadInfo((ulong)r[1], (IntPtr)r[2], (IntPtr)r[3]);
            case "StartPlaytimeTracking": return (o, r) => Immediate(o, 3410);
            case "StopPlaytimeTracking": case "StopPlaytimeTrackingForAllItems": return (o, r) => Immediate(o, 3411);
            // query setters: true for any handle (as the legacy); the state of a live, unsent query is kept for the server request
            case "AddRequiredTag": return (o, r) => Mut(r[1], q => { var t = N.ReadStr(r[2]); if (t.Length > 0 && q.Required.Count < 64) q.Required.Add(t); });
            case "AddExcludedTag": return (o, r) => Mut(r[1], q => { var t = N.ReadStr(r[2]); if (t.Length > 0 && q.Excluded.Count < 64) q.Excluded.Add(t); });
            case "AddRequiredTagGroup": return (o, r) => Mut(r[1], q => { var g = ReadStringArray(r[2]); if (g.Count > 0 && q.Groups.Count < 16) q.Groups.Add(g); });
            case "AddRequiredKeyValueTag": return (o, r) => Mut(r[1], q => { if (q.KvFilters < 64) q.KvFilters++; });
            case "SetReturnOnlyIDs": return (o, r) => Mut(r[1], q => q.OnlyIds = (r[2] & 0xFF) != 0);
            case "SetReturnKeyValueTags": return (o, r) => Mut(r[1], q => q.KvTags = (r[2] & 0xFF) != 0);
            case "SetReturnLongDescription": return (o, r) => Mut(r[1], q => q.LongDesc = (r[2] & 0xFF) != 0);
            case "SetReturnMetadata": return (o, r) => Mut(r[1], q => q.Metadata = (r[2] & 0xFF) != 0);
            case "SetReturnChildren": return (o, r) => Mut(r[1], q => q.Children = (r[2] & 0xFF) != 0);
            case "SetReturnAdditionalPreviews": return (o, r) => Mut(r[1], q => q.Previews = (r[2] & 0xFF) != 0);
            case "SetReturnTotalOnly": return (o, r) => Mut(r[1], q => q.TotalOnly = (r[2] & 0xFF) != 0);
            case "SetMatchAnyTag": return (o, r) => Mut(r[1], q => q.MatchAny = (r[2] & 0xFF) != 0);
            case "SetSearchText": return (o, r) => Mut(r[1], q => q.Search = CleanSearch(N.ReadStr(r[2])));
            case "SetLanguage": return (o, r) => Mut(r[1], q => q.Language = Item.Cap(N.ReadStr(r[2]), 32));
            case "SetRankedByTrendDays": return (o, r) => Mut(r[1], q => q.TrendDays = (uint)r[2]);
            case "SetTimeCreatedDateRange": return (o, r) => Mut(r[1], q => { q.CreatedFrom = (uint)r[2]; q.CreatedTo = (uint)r[3]; });
            case "SetTimeUpdatedDateRange": return (o, r) => Mut(r[1], q => { q.UpdatedFrom = (uint)r[2]; q.UpdatedTo = (uint)r[3]; });
            case "SetReturnPlaytimeStats": case "SetAllowCachedResponse": case "SetAdminQuery": case "SetCloudFileNameFilter": return (o, r) => 1;
        }
        return null;
    }

    // ---- subscriptions (session snapshot) ----

    /// <summary>Called with the session response: keeps the subscriptions of this app that carry their item (WorkshopManager.IsValidSubscription).</summary>
    public static void Snapshot(object? session) { SnapshotCore(session); AutoSyncSoon(); }

    private static void SnapshotCore(object? session)
    {
        var subs = new Dictionary<ulong, Sub>();
        foreach (var s in J.L(session, "WorkshopSubscriptions"))
        {
            var id = J.U64(s, "PublishedFileId"); var item = Item.From(J.Get(s, "Hosted") is IDictionary<string, object> hd ? hd : J.Get(s, "Item"));   // P1c: a hosted item's fields come in "hosted" (the old "item" DTO has no Package/tags/previews)
            if (id == 0 || item == null || item.Id != id || item.Consumer != Srv.C.AppId) continue;
            DateTime.TryParse(J.S(s, "SubscribedAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at);
            subs[id] = new Sub { Id = id, At = at, Disabled = J.B(s, "DisabledLocally"), Item = item };
            if (item.Hosted) NoteHosted(id);
        }
        lock (L) { _subs = subs; Installs.Clear(); }
        Log.W("[UGC] subscriptions: " + subs.Count);
    }

    private static List<Sub> Subscribed(bool includeDisabled)
    {
        lock (L) return _subs.Values.Where(s => includeDisabled || !s.Disabled).OrderBy(s => s.At).ThenBy(s => s.Id).ToList();
    }

    private static long GetSubscribed(IntPtr buf, uint max, bool includeDisabled)
    {
        if (buf == IntPtr.Zero || max == 0) return 0;
        var l = Subscribed(includeDisabled);
        var n = (int)Math.Min(max, (uint)l.Count);
        for (var i = 0; i < n; i++) Marshal.WriteInt64(buf, i * 8, (long)l[i].Id);
        return n;
    }

    private static long ItemState(ulong id)
    {
        Sub? s; lock (L) _subs.TryGetValue(id, out s);
        if (s == null) return 0;
        if (s.Disabled) return 1;                       // Subscribed
        if (IsHosted(id, s)) return HostedState(id, s);   // marker only, never the folder probe (a real Steam folder of the same id is not our install)
        return TryInstall(id, out _) ? 1 | 4 : 1 | 8;   // + Installed, or + NeedsUpdate
    }

    // ---- install folder ----

    private static IEnumerable<string> Candidates(ulong id)
    {
        var app = Srv.C.AppId.ToString(); var item = id.ToString(); var dir = SteamApps.GameDir;
        if (dir.Length == 0) yield break;
        yield return Path.Combine(dir, "SKYNET", "Workshop", "Content", app, item);
        yield return Path.Combine(dir, "workshop", "content", app, item);
        yield return Path.Combine(dir, "workshop", item);
        for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
            if (string.Equals(d.Name, "steamapps", StringComparison.OrdinalIgnoreCase)) { yield return Path.Combine(d.FullName, "workshop", "content", app, item); break; }
    }

    private static string ResolveFolder(ulong id)
    {
        foreach (var c in Candidates(id)) { try { if (Directory.Exists(c)) return Path.GetFullPath(c); } catch { } }
        return "";
    }

    private static bool TryInstall(ulong id, out (string Folder, ulong Size, uint Time) info)
    {
        Sub? s; lock (L) { _subs.TryGetValue(id, out s); if (s != null && !IsHosted(id, s) && Installs.TryGetValue(id, out info) && Directory.Exists(info.Folder)) return true; }
        info = default;
        if (s == null || s.Disabled) return false;
        if (IsHosted(id, s)) return HostedInstall(id, out info);
        var folder = ResolveFolder(id);
        if (folder.Length == 0) return false;
        uint t; try { t = (uint)new DateTimeOffset(Directory.GetLastWriteTimeUtc(folder)).ToUnixTimeSeconds(); } catch { t = 0; }
        info = (folder, (ulong)Math.Max(0, Math.Max(s.Item.FileSize, s.Item.TotalFilesSize)), t);
        lock (L) Installs[id] = info;
        return true;
    }

    /// <summary>bool GetItemInstallInfo(id, uint64* size, char* folder, uint32 cch[, uint32* timestamp | bool* legacy]).</summary>
    private static long InstallInfo(ulong id, IntPtr pSize, IntPtr folder, uint cch, IntPtr extra, bool stamp, bool legacy)
    {
        if (folder == IntPtr.Zero || cch == 0 || !TryInstall(id, out var info)) return 0;
        var b = Encoding.UTF8.GetBytes(info.Folder);
        if (b.Length + 1 > cch) return 0;
        Marshal.Copy(b, 0, folder, b.Length); Marshal.WriteByte(folder, b.Length, 0);
        if (pSize != IntPtr.Zero) Marshal.WriteInt64(pSize, (long)info.Size);
        if (extra != IntPtr.Zero) { if (stamp) Marshal.WriteInt32(extra, (int)info.Time); else if (legacy) Marshal.WriteByte(extra, 0); }
        return 1;
    }

    // ---- queries ----

    private static List<ulong> Ids(long p, uint n)
    {
        var l = new List<ulong>();
        for (var i = 0; i < Math.Min(n, 4096u); i++) l.Add((ulong)Marshal.ReadInt64((IntPtr)p, i * 8));
        return l;
    }

    private static long Immediate(IfaceObj o, int id)
    {
        var c = Hub.NewCall(o.Gs); Hub.CompleteCall(c, id, N.Struct(4, b => N.W32(b, 0, EOk)));
        return (long)c;
    }

    // ---- SteamUGCDetails_t ----

    /// <summary>The prefix of SteamUGCDetails_t that is valid for this interface version (see the class comment).</summary>
    internal static int DetailsEnd(string spec, bool old)
    {
        var v = 0; var i = spec.Length; while (i > 0 && char.IsDigit(spec[i - 1])) i--;
        int.TryParse(spec.Substring(i), out v);
        if (old || v < 9) return 9756;
        return v >= 21 ? 9784 : 9772;
    }

    /// <summary>sizeof(SteamUGCDetails_t) of the version (the 8-byte aligned end of the prefix; the call-result struct puts its flag right after it).</summary>
    internal static int DetailsSize(int end) => end >= 9784 ? 9784 : end >= 9772 ? 9776 : 9760;

    /// <summary>A stable nonzero UGCHandle_t derived from the item id, its revision and what it names (1 file, 2 preview); never 0 and never the invalid handle (all ones).</summary>
    internal static ulong UgcHandle(ulong id, int rev, int kind)
    {
        unchecked
        {
            var h = (id ^ 0x9E3779B97F4A7C15UL) * 0xBF58476D1CE4E5B9UL;
            h ^= (ulong)(uint)rev * 0x94D049BB133111EBUL + (ulong)kind; h ^= h >> 31; h *= 0xD6E8FEB86659FD93UL; h ^= h >> 32;
            return (h & 0x7FFFFFFFFFFFFFFFUL) | 0x0100000000000000UL;
        }
    }

    private static void Str(byte[] b, int at, int size, string s)
    {
        var u = Encoding.UTF8.GetBytes(s ?? "");
        var n = Math.Min(u.Length, size - 1);
        while (n > 0 && n < u.Length && (u[n] & 0xC0) == 0x80) n--;   // do not cut a character
        Array.Copy(u, 0, b, at, n);
    }

    /// <summary>The full 9784-byte SteamUGCDetails_t of an item (not found = eResult 9 and the id only), pack 8 offsets of the SDK 1.65 header.</summary>
    internal static byte[] Details(ulong id, Item? it, bool descLong = true)
    {
        var b = new byte[9784];
        N.W64(b, 0, id);
        if (it == null) { N.W32(b, 8, EFileNotFound); N.W32(b, 16, (int)Srv.C.ReportedAppId); N.W32(b, 20, (int)Srv.C.ReportedAppId); return b; }
        N.W32(b, 8, EOk);
        N.W32(b, 12, it.FileType >= 0 && it.FileType <= 15 ? it.FileType : 0);
        N.W32(b, 16, (int)(it.Creator != 0 ? it.Creator : Srv.C.ReportedAppId)); N.W32(b, 20, (int)(it.Consumer != 0 ? it.Consumer : Srv.C.ReportedAppId));
        Str(b, 24, 129, it.Title); Str(b, 153, 8000, descLong ? it.Description : Item.Cap(it.Description ?? "", 255));
        N.W64(b, 8160, it.Owner); N.W32(b, 8168, (int)it.Created); N.W32(b, 8172, (int)it.Updated);
        N.W32(b, 8180, it.Visibility >= 0 && it.Visibility <= 3 ? it.Visibility : 0);
        b[8184] = (byte)(it.Banned ? 1 : 0); b[8185] = (byte)(it.Accepted ? 1 : 0);
        Str(b, 8187, 1025, it.Tags); b[8186] = (byte)(Encoding.UTF8.GetByteCount(it.Tags ?? "") > 1024 ? 1 : 0); Str(b, 9232, 260, it.FileName);
        N.W64(b, 9216, UgcHandle(id, it.Revision, 1));                                   // m_hFile: nonzero for every real item
        if (it.PreviewUrl.Length > 0) { N.W64(b, 9224, UgcHandle(id, it.Revision, 2)); N.W32(b, 9496, (int)(it.PreviewSize > 0 ? it.PreviewSize : 4096)); }   // m_hPreviewFile, m_nPreviewFileSize
        N.W32(b, 9492, (int)Math.Max(0, Math.Min(it.FileSize, int.MaxValue)));
        Str(b, 9500, 256, AbsoluteUrl(it.PreviewUrl));
        N.W32(b, 9756, (int)it.Up); N.W32(b, 9760, (int)it.Down); BitConverter.GetBytes(it.Score).CopyTo(b, 9764);
        N.W64(b, 9776, (ulong)Math.Max(0, it.TotalFilesSize));
        return b;
    }

    // ---- worker ----

    private static void Enqueue(Action work)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() => { foreach (var w in Work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[UGC] work failed: " + ex.Message); } } }) { IsBackground = true, Name = "skynet-ugc" }.Start();
        Work.Add(work);
    }

    /// <summary>Blocks until everything queued so far ran (self-test).</summary>
    internal static void Drain() { var done = new ManualResetEventSlim(false); Enqueue(done.Set); done.Wait(5000); DrainQueries(); }

    private static long RequestDetails(IfaceObj o, ulong id, int end)
    {
        var c = Hub.NewCall(o.Gs); var gs = o.Gs;
        Enqueue(() =>
        {
            Item? it; bool cached;
            lock (L) { cached = _subs.TryGetValue(id, out var s) && s.Item != null; it = cached ? _subs[id].Item : null; }
            if (it == null) it = Item.From(Server("GET", "api/workshop/items/" + id, null));
            var size = DetailsSize(end);
            var d = new byte[size + 8];                                 // SteamUGCRequestUGCDetailsResult_t { SteamUGCDetails_t details; bool cachedData }
            Array.Copy(Details(id, it), d, end);
            d[size] = (byte)(cached ? 1 : 0);
            Hub.CompleteCall(c, 3402, d);
        });
        return (long)c;
    }

    private static long Subscribe(IfaceObj o, ulong id)
    {
        var c = Hub.NewCall(o.Gs); var gs = o.Gs;
        byte[] Done(int result) => N.Struct(16, b => { N.W32(b, 0, result); N.W64(b, 8, id); });   // RemoteStorageSubscribePublishedFileResult_t
        Enqueue(() =>
        {
            var pre = Item.From(Server("GET", "api/workshop/items/" + id, null));   // a hosted item is never registered from this PC: no local file, no PUT
            if (pre != null && pre.Hosted && pre.Id == id) NoteHosted(id);
            var local = pre != null && pre.Hosted ? null : ReadInstalledItem(id);
            if (local != null && Server("PUT", "api/workshop/items/" + id, local.ToDict()) == null) { Hub.CompleteCall(c, 1313, Done(ENoConnection)); return; }
            LastStatus = 0;
            var res = Server("POST", "api/workshop/items/" + id + "/subscribe", null);
            var sub = J.Get(res, "Subscription");
            if (res == null) { Hub.CompleteCall(c, 1313, Done(LastStatus >= 400 && LastStatus < 500 ? EFileNotFound : ENoConnection)); return; }   // 4xx: the server refused this item (hidden / not served)
            if (!J.B(res, "Success") || sub == null) { Hub.CompleteCall(c, 1313, Done(EFileNotFound)); return; }
            SnapshotCore(new Dictionary<string, object> { ["WorkshopSubscriptions"] = Merged(sub) });
            lock (L) Installs.Remove(id);
            if (TryInstall(id, out _)) Hub.Post(3405, N.Struct(32, b => { N.W32(b, 0, (int)Srv.C.ReportedAppId); N.W64(b, 8, id); }), gs);   // ItemInstalled_t
            Hub.CompleteCall(c, 1313, Done(EOk));
            if (AutoStartOnSubscribe && IsHosted(id, null)) StartDownload(id, gs);                               // like Steam: a new subscription starts its download (the game also calls DownloadItem)
        });
        return (long)c;
    }

    /// <summary>The current subscriptions plus the new one, in the shape of the session response.</summary>
    private static List<object> Merged(object newSub)
    {
        var l = new List<object>();
        lock (L) foreach (var s in _subs.Values) l.Add(new Dictionary<string, object> { ["PublishedFileId"] = s.Id, ["SubscribedAtUtc"] = s.At.ToString("o", CultureInfo.InvariantCulture), ["DisabledLocally"] = s.Disabled, ["Item"] = s.Item.ToDict() });
        l.RemoveAll(x => J.U64(x, "PublishedFileId") == J.U64(newSub, "PublishedFileId"));
        l.Add(newSub);
        return l;
    }

    private static long Unsubscribe(IfaceObj o, ulong id)
    {
        var c = Hub.NewCall(o.Gs);
        Enqueue(() =>
        {
            var res = Server("DELETE", "api/workshop/items/" + id + "/subscription", null);
            var result = res == null ? ENoConnection : !J.B(res, "Success") ? EFail : EOk;
            if (result == EOk) { var hosted = IsHosted(id, null); lock (L) { hosted |= _subs.TryGetValue(id, out var ss) && ss.Item.Hosted; _subs.Remove(id); Installs.Remove(id); } if (hosted) { CancelDownload(id); RemoveInstall(id); } }
            Hub.CompleteCall(c, 1315, N.Struct(16, b => { N.W32(b, 0, result); N.W64(b, 8, id); }));   // RemoteStorageUnsubscribePublishedFileResult_t
        });
        return (long)c;
    }

    /// <summary>The item metadata file an installed item may carry (workshop-item.json / .workshop.json), completed the way the legacy did.</summary>
    private static Item? ReadInstalledItem(ulong id)
    {
        var folder = ResolveFolder(id);
        if (folder.Length == 0) return null;
        foreach (var name in new[] { "workshop-item.json", ".workshop.json" })
        {
            var p = Path.Combine(folder, name);
            if (!File.Exists(p)) continue;
            try
            {
                var it = Item.From(J.Parse(File.ReadAllText(p)));
                if (it == null) continue;
                it.Id = id; it.Consumer = Srv.C.ReportedAppId;
                if (it.Creator == 0) it.Creator = Srv.C.ReportedAppId;
                if (it.Owner == 0) it.Owner = Srv.SelfId;
                if (it.Created == 0) it.Created = (uint)new DateTimeOffset(File.GetCreationTimeUtc(p)).ToUnixTimeSeconds();
                if (it.Updated == 0) it.Updated = (uint)new DateTimeOffset(File.GetLastWriteTimeUtc(p)).ToUnixTimeSeconds();
                return it;
            }
            catch (Exception ex) { Log.W("[UGC] ignoring invalid metadata " + p + ": " + ex.Message); }
        }
        return null;
    }
}
