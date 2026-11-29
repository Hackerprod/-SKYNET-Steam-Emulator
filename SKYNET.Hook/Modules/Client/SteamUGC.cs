using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// ISteamUGC (STEAMUGC_INTERFACE_VERSION001..021), a read-mostly Workshop client following the legacy steam_api SteamUGC + WorkshopManager (tag legacy-steam-api).
///  - State: the subscriptions the session response carries (WorkshopSubscriptions; only items of this app), ordered by subscription time then id. Queries only ever
///    return those items (the user's lists) or the ids a caller asks for; a query for everything returns no results. The server has no search/vote/favorite model.
///  - Query handles start at 1 (invalid = 0xFFFFFFFFFFFFFFFF); every query setter answers true, nothing filters the results. SendQueryUGCRequest completes
///    SteamUGCQueryCompleted_t (3401) at once; GetQueryUGCResult writes a SteamUGCDetails_t, RequestUGCDetails completes 3402 on the worker (cached item or GET api/workshop/items/{id}).
///  - SubscribeItem registers a locally installed item (workshop-item.json) with PUT api/workshop/items/{id}, subscribes with POST .../subscribe and completes
///    RemoteStorageSubscribePublishedFileResult_t (1313), posting ItemInstalled_t (3405) when the content folder exists; UnsubscribeItem completes 1315.
///    Start/StopPlaytimeTracking complete 3410/3411. GetItemState / GetItemInstallInfo resolve the content folder on disk.
///  - Publishing, voting, favorites, dependencies, downloads and the result accessors (tags, metadata, children, previews, statistics) stay default slots: the legacy
///    refused them and a default slot answers the same 0 / false / invalid call.
/// SteamUGCDetails_t grew over the SDK releases and a caller of an OLD interface version allocated the OLD size, so the writer never writes past a prefix that is
/// valid for the version (rule, verified against the SDK 1.65 header for the full struct): the full 9784 bytes only for version 021 (through m_ulTotalFilesSize);
/// versions 009..020 stop after m_unNumChildren (9772, the struct is at least 9776 bytes: votes, score and children exist since the voting/collection releases and
/// m_ulTotalFilesSize came last); versions 001..008 and every slot named *_old (a displaced older slot) stop after m_rgchURL (9756). Where the exact release is not
/// verifiable the smaller prefix is used; a field beyond the prefix reads as zero because the caller zeroes nothing for it and the callback buffer is zero filled.
/// r[0] = this; handles are the full register; bool results are the low byte.
/// </summary>
internal static class SteamUGC
{
    private const ulong InvalidQuery = ulong.MaxValue;
    private const int EOk = 1, ENoConnection = 3, EFail = 2, EFileNotFound = 9;

    public sealed class Item
    {
        public ulong Id, Owner; public uint Creator, Consumer, Created, Updated, Up, Down; public int FileType, Visibility; public long FileSize, TotalFilesSize;
        public string Title = "", Description = "", Tags = "", FileName = "", Metadata = "", PreviewUrl = ""; public bool Banned, Accepted = true; public float Score;

        public static Item? From(object? o)
        {
            if (!(o is IDictionary<string, object>)) return null;
            var it = new Item
            {
                Id = J.U64(o, "PublishedFileId"), Creator = (uint)J.U64(o, "CreatorAppId"), Consumer = (uint)J.U64(o, "ConsumerAppId"), Owner = J.U64(o, "OwnerSteamId"),
                FileType = J.I(o, "FileType"), Title = J.S(o, "Title"), Description = J.S(o, "Description"), Tags = J.S(o, "Tags"), FileName = J.S(o, "FileName"),
                Metadata = J.S(o, "Metadata"), PreviewUrl = J.S(o, "PreviewUrl"), Visibility = J.I(o, "Visibility"), Banned = J.B(o, "Banned"),
                Created = (uint)J.U64(o, "TimeCreated"), Updated = (uint)J.U64(o, "TimeUpdated"), Up = (uint)J.U64(o, "VotesUp"), Down = (uint)J.U64(o, "VotesDown"),
            };
            if (J.Get(o, "AcceptedForUse") is bool b) it.Accepted = b;
            try { it.FileSize = Convert.ToInt64(J.Get(o, "FileSize") ?? 0, CultureInfo.InvariantCulture); it.TotalFilesSize = Convert.ToInt64(J.Get(o, "TotalFilesSize") ?? 0, CultureInfo.InvariantCulture); } catch { }
            try { it.Score = Convert.ToSingle(J.Get(o, "Score") ?? 0, CultureInfo.InvariantCulture); } catch { }
            return it;
        }

        public Dictionary<string, object> ToDict() => new Dictionary<string, object>
        {
            ["PublishedFileId"] = Id, ["CreatorAppId"] = Creator, ["ConsumerAppId"] = Consumer, ["OwnerSteamId"] = Owner, ["FileType"] = FileType, ["Title"] = Title,
            ["Description"] = Description, ["Tags"] = Tags, ["FileName"] = FileName, ["Metadata"] = Metadata, ["PreviewUrl"] = PreviewUrl, ["Visibility"] = Visibility,
            ["Banned"] = Banned, ["AcceptedForUse"] = Accepted, ["TimeCreated"] = Created, ["TimeUpdated"] = Updated, ["FileSize"] = FileSize, ["TotalFilesSize"] = TotalFilesSize,
            ["VotesUp"] = Up, ["VotesDown"] = Down, ["Score"] = Score,
        };
    }

    private sealed class Sub { public ulong Id; public DateTime At; public bool Disabled; public Item Item = null!; }
    private sealed class Query { public bool ReturnAll; public List<ulong> Only = new List<ulong>(); public List<ulong> Results = new List<ulong>(); }

    private static readonly object L = new object();
    private static Dictionary<ulong, Sub> _subs = new Dictionary<ulong, Sub>();
    private static readonly Dictionary<ulong, Query> Queries = new Dictionary<ulong, Query>();
    private static readonly Dictionary<ulong, (string Folder, ulong Size, uint Time)> Installs = new Dictionary<ulong, (string, ulong, uint)>();
    private static ulong _nextQuery;
    private static readonly BlockingCollection<Action> Work = new BlockingCollection<Action>();
    private static int _started;

    /// <summary>The server round trip (method, path, body -> parsed JSON or null); a self-test replaces it.</summary>
    internal static Func<string, string, object?, object?> Server = (method, path, body) =>
    {
        var t = Srv.Call(method, path, body, 8000, out var st);
        if (t == null || st / 100 != 2) { Log.W("[UGC] " + method + " " + path + " -> HTTP " + st); return null; }
        return J.Parse(t) ?? new Dictionary<string, object>();
    };

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;   // the Workshop client completes its calls on the client queue
        var old = row.Name.EndsWith("_old", StringComparison.Ordinal);
        var m = old ? row.Name.Substring(0, row.Name.Length - 4) : row.Name;
        switch (m)
        {
            case "CreateQueryUserUGCRequest": return (o, r) => NewQuery((int)r[2] == 6 || (int)r[2] == 0, null);   // the user's subscribed or published list = the subscriptions
            case "CreateQueryAllUGCRequest": case "CreateQueryAllUGCRequestPage": case "CreateQueryAllUGCRequestCursor": return (o, r) => NewQuery(false, null);   // page or cursor: no global search
            case "CreateQueryUGCDetailsRequest": return (o, r) => r[1] == 0 || (uint)r[2] == 0 ? unchecked((long)InvalidQuery) : NewQuery(false, Ids(r[1], (uint)r[2]));
            case "SendQueryUGCRequest": return (o, r) => SendQuery(o, (ulong)r[1]);
            case "GetQueryUGCResult": return (o, r) => GetResult((ulong)r[1], (uint)r[2], (IntPtr)r[3], DetailsEnd(o.Spec, old));
            case "ReleaseQueryUGCRequest": return (o, r) => { lock (L) return Queries.Remove((ulong)r[1]) ? 1 : 0; };
            case "RequestUGCDetails": return (o, r) => RequestDetails(o, (ulong)r[1], DetailsEnd(o.Spec, old));
            case "SubscribeItem": return (o, r) => Subscribe(o, (ulong)r[1]);
            case "UnsubscribeItem": return (o, r) => Unsubscribe(o, (ulong)r[1]);
            case "GetNumSubscribedItems": { var f = row.ParamNames.Length == 1; return (o, r) => Subscribed(f && (r[1] & 0xFF) != 0).Count; }
            case "GetSubscribedItems": { var f = row.ParamNames.Length == 3; return (o, r) => GetSubscribed((IntPtr)r[1], (uint)r[2], f && (r[3] & 0xFF) != 0); }
            case "GetItemState": return (o, r) => ItemState((ulong)r[1]);
            case "GetItemInstallInfo": { var legacy = Array.IndexOf(row.ParamNames, "pbLegacyItem") >= 0; var stamp = Array.IndexOf(row.ParamNames, "punTimeStamp") >= 0; return (o, r) => InstallInfo((ulong)r[1], (IntPtr)r[2], (IntPtr)r[3], (uint)r[4], row.ParamNames.Length > 4 ? (IntPtr)r[5] : IntPtr.Zero, stamp, legacy); }
            case "StartPlaytimeTracking": return (o, r) => Immediate(o, 3410);
            case "StopPlaytimeTracking": case "StopPlaytimeTrackingForAllItems": return (o, r) => Immediate(o, 3411);
            // query setters: true for any handle, as the legacy (nothing is filtered)
            case "AddRequiredTag": case "AddRequiredTagGroup": case "AddExcludedTag": case "AddRequiredKeyValueTag": case "SetReturnOnlyIDs": case "SetReturnKeyValueTags":
            case "SetReturnLongDescription": case "SetReturnMetadata": case "SetReturnChildren": case "SetReturnAdditionalPreviews": case "SetReturnTotalOnly": case "SetReturnPlaytimeStats":
            case "SetLanguage": case "SetAllowCachedResponse": case "SetAdminQuery": case "SetCloudFileNameFilter": case "SetMatchAnyTag": case "SetSearchText": case "SetRankedByTrendDays":
            case "SetTimeCreatedDateRange": case "SetTimeUpdatedDateRange":
                return (o, r) => 1;
        }
        return null;
    }

    // ---- subscriptions (session snapshot) ----

    /// <summary>Called with the session response: keeps the subscriptions of this app that carry their item (WorkshopManager.IsValidSubscription).</summary>
    public static void Snapshot(object? session)
    {
        var subs = new Dictionary<ulong, Sub>();
        foreach (var s in J.L(session, "WorkshopSubscriptions"))
        {
            var id = J.U64(s, "PublishedFileId"); var item = Item.From(J.Get(s, "Item"));
            if (id == 0 || item == null || item.Id != id || item.Consumer != Srv.C.AppId) continue;
            DateTime.TryParse(J.S(s, "SubscribedAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at);
            subs[id] = new Sub { Id = id, At = at, Disabled = J.B(s, "DisabledLocally"), Item = item };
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
        Sub? s; lock (L) { _subs.TryGetValue(id, out s); if (Installs.TryGetValue(id, out info) && Directory.Exists(info.Folder)) return true; }
        info = default;
        if (s == null || s.Disabled) return false;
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

    private static long NewQuery(bool all, List<ulong>? only)
    {
        lock (L) { var h = ++_nextQuery; Queries[h] = new Query { ReturnAll = all, Only = only ?? new List<ulong>() }; return (long)h; }
    }

    private static long SendQuery(IfaceObj o, ulong handle)
    {
        Query? q;
        lock (L)
        {
            if (!Queries.TryGetValue(handle, out q)) return 0;
            q.Results = (q.ReturnAll ? Subscribed(false).Select(s => s.Id) : Enumerable.Empty<ulong>()).Concat(q.Only).ToList();
        }
        var n = (uint)q.Results.Count;
        var d = N.Struct(280, b => { N.W64(b, 0, handle); N.W32(b, 8, EOk); N.W32(b, 12, (int)n); N.W32(b, 16, (int)n); });   // SteamUGCQueryCompleted_t
        var c = Hub.NewCall(o.Gs); Hub.CompleteCall(c, 3401, d);
        return (long)c;
    }

    private static long GetResult(ulong handle, uint index, IntPtr dest, int end)
    {
        ulong id;
        lock (L) { if (!Queries.TryGetValue(handle, out var q) || index >= (uint)q.Results.Count || dest == IntPtr.Zero) return 0; id = q.Results[(int)index]; }
        Sub? s; lock (L) _subs.TryGetValue(id, out s);
        Marshal.Copy(Details(id, s?.Item), 0, dest, end);
        return 1;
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

    private static void Str(byte[] b, int at, int size, string s)
    {
        var u = Encoding.UTF8.GetBytes(s ?? "");
        var n = Math.Min(u.Length, size - 1);
        while (n > 0 && n < u.Length && (u[n] & 0xC0) == 0x80) n--;   // do not cut a character
        Array.Copy(u, 0, b, at, n);
    }

    /// <summary>The full 9784-byte SteamUGCDetails_t of an item (not found = eResult 9 and the id only), pack 8 offsets of the SDK 1.65 header.</summary>
    internal static byte[] Details(ulong id, Item? it)
    {
        var b = new byte[9784];
        N.W64(b, 0, id);
        if (it == null) { N.W32(b, 8, EFileNotFound); N.W32(b, 16, (int)Srv.C.ReportedAppId); N.W32(b, 20, (int)Srv.C.ReportedAppId); return b; }
        N.W32(b, 8, EOk);
        N.W32(b, 12, it.FileType >= 0 && it.FileType <= 15 ? it.FileType : 0);
        N.W32(b, 16, (int)(it.Creator != 0 ? it.Creator : Srv.C.ReportedAppId)); N.W32(b, 20, (int)(it.Consumer != 0 ? it.Consumer : Srv.C.ReportedAppId));
        Str(b, 24, 129, it.Title); Str(b, 153, 8000, it.Description);
        N.W64(b, 8160, it.Owner); N.W32(b, 8168, (int)it.Created); N.W32(b, 8172, (int)it.Updated);
        N.W32(b, 8180, it.Visibility >= 0 && it.Visibility <= 3 ? it.Visibility : 0);
        b[8184] = (byte)(it.Banned ? 1 : 0); b[8185] = (byte)(it.Accepted ? 1 : 0);
        Str(b, 8187, 1025, it.Tags); Str(b, 9232, 260, it.FileName);
        N.W32(b, 9492, (int)Math.Max(0, Math.Min(it.FileSize, int.MaxValue)));
        Str(b, 9500, 256, it.PreviewUrl);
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
    internal static void Drain() { var done = new ManualResetEventSlim(false); Enqueue(done.Set); done.Wait(5000); }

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
            var local = ReadInstalledItem(id);
            if (local != null && Server("PUT", "api/workshop/items/" + id, local.ToDict()) == null) { Hub.CompleteCall(c, 1313, Done(ENoConnection)); return; }
            var res = Server("POST", "api/workshop/items/" + id + "/subscribe", null);
            var sub = J.Get(res, "Subscription");
            if (res == null) { Hub.CompleteCall(c, 1313, Done(ENoConnection)); return; }
            if (!J.B(res, "Success") || sub == null) { Hub.CompleteCall(c, 1313, Done(EFileNotFound)); return; }
            Snapshot(new Dictionary<string, object> { ["WorkshopSubscriptions"] = Merged(sub) });
            lock (L) Installs.Remove(id);
            if (TryInstall(id, out _)) Hub.Post(3405, N.Struct(32, b => { N.W32(b, 0, (int)Srv.C.ReportedAppId); N.W64(b, 8, id); }), gs);   // ItemInstalled_t
            Hub.CompleteCall(c, 1313, Done(EOk));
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
            if (result == EOk) lock (L) { _subs.Remove(id); Installs.Remove(id); }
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
