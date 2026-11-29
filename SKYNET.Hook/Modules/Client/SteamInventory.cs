using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// ISteamInventory (STEAMINVENTORY_INTERFACE_V001..V003), following the legacy steam_api SteamInventory/InventoryManager (tag legacy-steam-api)
/// against the same server endpoints and payloads (GET api/inventory/definitions?appId=, GET api/inventory/items, POST api/inventory/
/// items/by-id|generate|purchase|drop?dropListDefinition=|promo|consume|transfer|exchange|deserialize).
///  - Every operation returns a SteamInventoryResult_t handle at once (status Pending, 22); the worker thread does the HTTP, stores items/timestamp/
///    owner/blob in the result (kept until DestroyResult) and posts SteamInventoryFullUpdate_t (4701, full-inventory operations that succeeded) and then
///    SteamInventoryResultReady_t (4700). Ok -> k_EResultOK (1), anything else k_EResultFail (2). An unknown handle reads EInvalidParam (8).
///  - SerializeResult returns the blob the server attached to the result (every operation result carries one); DeserializeResult posts the blob to
///    api/inventory/deserialize on the worker and the result is Ok/EExpired (27) or Fail. Neither blocks the game thread (legacy did HTTP inline).
///  - LoadItemDefinitions loads the definitions on the worker and posts SteamInventoryDefinitionUpdate_t (4702); GetItemDefinitionIDs/Property,
///    prices (the "price" property, in cents) and the promo rules (the "promo" property) are read from that cache, as in the legacy.
///  - RequestEligiblePromoItemDefinitionsIDs (4703), StartPurchase (4704, grants through api/inventory/purchase) and RequestPrices (4705) complete
///    their SteamAPICall_t at once (callback structs use the Windows pack-8 layout, like LobbyCreated_t).
///  - InspectItem is an empty by-id lookup (the token is ignored). The property-update family (StartUpdateProperties, RemoveProperty, SetProperty* in every spelling,
///    SubmitUpdateProperties) is the legacy one: a handle is recorded, a change on a known handle answers true, and Submit answers an Ok result without items
///    (InvalidParam for an unknown handle); the changes edited a local item table that nothing ever filled, so nothing reaches the server.
///  - Left to the DEFAULT slots because the legacy returned a stub value: TradeItems (always false) and SendItemDropHeartbeat (empty).
/// SteamItemDetails_t = 16 bytes: u64 itemId @0, i32 definition @8, u16 quantity @12, u16 flags @14. r[0] = this; CSteamID by value = one register.
/// </summary>
internal static class SteamInventory
{
    private const int EOk = 1, EFail = 2, EInvalidParam = 8, EPending = 22, EExpired = 27;

    private sealed class Item { public ulong Id; public int Def; public uint Qty; public ushort Flags; public Dictionary<string, string> P = new Dictionary<string, string>(); }
    private sealed class Res { public volatile int Status = EPending; public uint Ts; public ulong Owner; public Item[] Items = new Item[0]; public byte[]? Blob; }
    private sealed class R { public bool Ok, Local; public int Status = EOk; public uint Ts; public ulong Owner; public List<Item> Items = new List<Item>(); public byte[]? Blob; }

    private static readonly ConcurrentDictionary<int, Res> Results = new ConcurrentDictionary<int, Res>();
    private static readonly Dictionary<int, Dictionary<string, string>> Defs = new Dictionary<int, Dictionary<string, string>>();
    private static readonly BlockingCollection<Action> Work = new BlockingCollection<Action>();
    private static int _handle = 1, _started, _loading;
    private static long _updateHandle;
    private static readonly HashSet<ulong> Updates = new HashSet<ulong>();   // open SteamInventoryUpdateHandle_t

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;   // no game-server inventory object: its call results would complete on the client queue
        var m = row.Name;
        switch (m)
        {
            case "GetResultStatus": return (o, r) => Results.TryGetValue((int)r[1], out var x) ? x.Status : EInvalidParam;
            case "GetResultItems": return (o, r) => GetResultItems((int)r[1], (IntPtr)r[2], (IntPtr)r[3]) ? 1 : 0;
            case "GetResultItemProperty": return (o, r) => GetResultItemProperty((int)r[1], (uint)r[2], N.ReadStr(r[3]), (IntPtr)r[4], (IntPtr)r[5]) ? 1 : 0;
            case "GetResultTimestamp": return (o, r) => Results.TryGetValue((int)r[1], out var x) ? x.Ts : 0;
            case "CheckResultSteamID": return (o, r) => Results.TryGetValue((int)r[1], out var x) && x.Owner == (ulong)r[2] ? 1 : 0;
            case "DestroyResult": return (o, r) => { Results.TryRemove((int)r[1], out _); return 0; };
            case "GetAllItems": return (o, r) => Out(r[1], Begin(() => Op("GET", "api/inventory/items", null), true));
            case "GetItemsByID": return (o, r) => Out(r[1], Begin(() => Op("POST", "api/inventory/items/by-id", Body("ItemIds", U64s(r[2], (uint)r[3]))), false));
            case "SerializeResult": return (o, r) => Serialize((int)r[1], (IntPtr)r[2], (IntPtr)r[3]) ? 1 : 0;
            case "DeserializeResult": return (o, r) => Deserialize((IntPtr)r[1], (IntPtr)r[2], (uint)r[3], (byte)r[4] != 0);
            case "GenerateItems": return (o, r) => Out(r[1], Begin(() => Op("POST", "api/inventory/generate", Grant(r[2], r[3], (uint)r[4])), true));
            case "GrantPromoItems": return (o, r) => Out(r[1], Begin(() => Op("POST", "api/inventory/promo", Body("DefIds", Ids(d => Promo(d)))), true));
            case "AddPromoItem": return (o, r) => Out(r[1], Begin(() => AddPromo(new[] { (int)r[2] }, true), true));
            case "AddPromoItems": return (o, r) => Out(r[1], Begin(() => AddPromo(I32s(r[2], (uint)r[3]), false), true));
            case "ConsumeItem": return (o, r) => Out(r[1], Begin(() => Op("POST", "api/inventory/consume", new Dictionary<string, object> { ["ItemId"] = (ulong)r[2], ["Quantity"] = (uint)r[3] }), true));
            case "ExchangeItems": return (o, r) => Out(r[1], Begin(() => Op("POST", "api/inventory/exchange", new Dictionary<string, object>
            {
                ["ItemsToConsume"] = U64s(r[5], (uint)r[7]), ["QuantitiesToConsume"] = U32s(r[6], (uint)r[7]),
                ["DefIdsToGenerate"] = I32s(r[2], (uint)r[4]).ToList(), ["QuantitiesToGenerate"] = U32s(r[3], (uint)r[4]),
            }), true));
            case "TransferItemQuantity": return (o, r) => Out(r[1], Begin(() => Op("POST", "api/inventory/transfer", new Dictionary<string, object> { ["SourceItemId"] = (ulong)r[2], ["Quantity"] = (uint)r[3], ["DestinationItemId"] = (ulong)r[4] }), true));
            case "TriggerItemDrop": return (o, r) => Out(r[1], Begin(() => Op("POST", "api/inventory/drop?dropListDefinition=" + (int)r[2], null), true));
            case "LoadItemDefinitions": return (o, r) => LoadDefinitions() ? 1 : 0;
            case "GetItemDefinitionIDs": return (o, r) => I32Out(Locked(() => Defs.Keys.ToArray()), (IntPtr)r[1], (IntPtr)r[2]) ? 1 : 0;
            case "GetItemDefinitionProperty": return (o, r) => DefinitionProperty((int)r[1], N.ReadStr(r[2]), (IntPtr)r[3], (IntPtr)r[4]) ? 1 : 0;
            case "RequestEligiblePromoItemDefinitionsIDs": return (o, r) => RequestEligible((ulong)r[1]);
            case "GetEligiblePromoItemDefinitionIDs": return (o, r) => I32Out(Ids(Manual), (IntPtr)r[2], (IntPtr)r[3]) ? 1 : 0;
            case "StartPurchase": return (o, r) => StartPurchase(r[1], r[2], (uint)r[3]);
            case "RequestPrices": return (o, r) => RequestPrices();
            case "GetNumItemsWithPrices": return (o, r) => Locked(() => Defs.Values.Count(d => Price(d) > 0));
            case "GetItemsWithPrices": return row.ParamNames.Length == 4
                ? (o, r) => ItemsWithPrices(r[1], r[2], r[3], (uint)r[4])      // V003: current + base prices
                : (o, r) => ItemsWithPrices(r[1], r[2], 0, (uint)r[3]);        // V002: one price array
            case "InspectItem": return (o, r) => Out(r[1], Begin(() => Op("POST", "api/inventory/items/by-id", Body("ItemIds", new List<ulong>())), false));
            case "StartUpdateProperties": return (o, r) => { var h = (ulong)Interlocked.Increment(ref _updateHandle); lock (Updates) Updates.Add(h); return (long)h; };
            case "RemoveProperty": case "SetProperty": case "SetPropertyString": case "SetPropertyBool": case "SetPropertyInt64": case "SetPropertyFloat":
                return (o, r) => { lock (Updates) return Updates.Contains((ulong)r[1]) && N.ReadStr(r[3]).Length > 0 ? 1 : 0; };
            case "SubmitUpdateProperties": return (o, r) =>
            {
                bool known; lock (Updates) known = Updates.Remove((ulong)r[1]);
                return Out(r[2], Begin(() => new R { Ok = true, Status = known ? EOk : EInvalidParam }, known));
            };
            case "GetItemPrice": return row.ParamNames.Length == 3
                ? (o, r) => ItemPrice((int)r[1], r[2], r[3])
                : (o, r) => ItemPrice((int)r[1], r[2], 0);
        }
        return null;
    }

    // ---------------- result handles ----------------

    private static ulong Self() => Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId;
    private static uint Now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static long Out(long p, int h) { if (p != 0) Marshal.WriteInt32((IntPtr)p, h); return 1; }

    private static int NewResult(out Res res)
    {
        var h = Interlocked.Increment(ref _handle);
        if (h < 0 || h == -1) h = Interlocked.Increment(ref _handle);
        res = new Res { Owner = Self(), Ts = Now() };
        Results[h] = res;
        return h;
    }

    /// <summary>New Pending result; the worker runs op (null = failure) and completes it.</summary>
    private static int Begin(Func<R?> op, bool full)
    {
        var h = NewResult(out _);
        Enqueue(() =>
        {
            R? r = null;
            try { r = op(); } catch (Exception ex) { Log.W("[Inventory] operation failed: " + ex.Message); }
            Finish(h, r, full);
        });
        return h;
    }

    private static void Finish(int h, R? r, bool full)
    {
        if (!Results.TryGetValue(h, out var res)) return;   // destroyed while pending
        var ok = r != null && r.Ok;
        res.Items = ok ? r!.Items.ToArray() : new Item[0];
        res.Ts = r != null && r.Ts != 0 ? r.Ts : Now();
        res.Owner = r != null && r.Owner != 0 ? r.Owner : Self();
        res.Blob = r?.Blob;
        var st = ok ? r!.Status : EFail;
        res.Status = st;
        if (full && ok && !r!.Local) Hub.Post(4701, BitConverter.GetBytes(h));   // SteamInventoryFullUpdate_t precedes the matching result
        var b = new byte[8]; BitConverter.GetBytes(h).CopyTo(b, 0); BitConverter.GetBytes(st).CopyTo(b, 4);
        Hub.Post(4700, b);                                                       // SteamInventoryResultReady_t { handle, result }
    }

    private static bool GetResultItems(int h, IntPtr pOut, IntPtr pSize)
    {
        if (!Results.TryGetValue(h, out var x) || (x.Status != EOk && x.Status != EExpired)) return false;
        var items = x.Items;
        if (pOut == IntPtr.Zero) { U32(pSize, items.Length); return true; }
        if ((pSize == IntPtr.Zero ? items.Length : Marshal.ReadInt32(pSize)) < items.Length) { U32(pSize, items.Length); return false; }
        for (var i = 0; i < items.Length; i++)
        {
            var p = IntPtr.Add(pOut, i * 16);
            Marshal.WriteInt64(p, 0, (long)items[i].Id);
            Marshal.WriteInt32(p, 8, items[i].Def);
            Marshal.WriteInt16(p, 12, (short)Math.Min(items[i].Qty, ushort.MaxValue));
            Marshal.WriteInt16(p, 14, (short)items[i].Flags);
        }
        U32(pSize, items.Length);
        return true;
    }

    private static bool GetResultItemProperty(int h, uint index, string name, IntPtr buf, IntPtr pSize)
    {
        if (!Results.TryGetValue(h, out var x) || index >= (uint)x.Items.Length) return false;
        var props = x.Items[index].P;
        string? v;
        if (string.IsNullOrEmpty(name)) v = string.Join(",", props.Keys);   // no name: the list of property names
        else if (!props.TryGetValue(name, out v)) { U32(pSize, 0); return false; }
        return Str(v, buf, pSize);
    }

    private static bool Serialize(int h, IntPtr buf, IntPtr pSize)
    {
        if (!Results.TryGetValue(h, out var x) || (x.Status != EOk && x.Status != EExpired) || x.Blob == null) return false;
        var blob = x.Blob;
        if (buf == IntPtr.Zero) { U32(pSize, blob.Length); return true; }
        if ((pSize == IntPtr.Zero ? blob.Length : Marshal.ReadInt32(pSize)) < blob.Length) { U32(pSize, blob.Length); return false; }
        Marshal.Copy(blob, 0, buf, blob.Length);
        U32(pSize, blob.Length);
        return true;
    }

    /// <summary>Always true with a handle (a bad or refused blob is a Fail result), like the legacy; the server check runs on the worker.</summary>
    private static long Deserialize(IntPtr pOut, IntPtr buf, uint size, bool reserved)
    {
        byte[]? blob = null;
        if (buf != IntPtr.Zero && size > 0 && size <= 64 * 1024 * 1024) { blob = new byte[size]; Marshal.Copy(buf, blob, 0, (int)size); }
        var h = Begin(() =>
        {
            if (reserved || blob == null) return null;
            var o = Api("POST", "api/inventory/deserialize", Body("BlobBase64", Convert.ToBase64String(blob)));
            var st = J.I(o, "Status");
            if (o == null || (!J.B(o, "Success") && st != EExpired)) return null;
            var r = Parse(o);
            r.Status = st != 0 ? st : EOk; r.Ok = true; r.Owner = J.U64(o, "SteamId");
            r.Blob ??= blob;
            return r;
        }, false);
        return Out((long)pOut, h);
    }

    // ---------------- server calls ----------------

    private static R? Op(string method, string path, object? body)
    {
        var o = Api(method, path, body);
        return o == null ? null : Parse(o);
    }

    private static R Parse(object? o)
    {
        var r = new R { Ok = J.B(o, "Success"), Ts = (uint)J.U64(o, "TimestampUnix"), Owner = J.U64(o, "OwnerSteamId") };
        foreach (var i in J.L(o, "Items"))
        {
            var it = new Item { Id = J.U64(i, "ItemId"), Def = J.I(i, "DefId"), Qty = (uint)J.U64(i, "Quantity"), Flags = (ushort)J.I(i, "Flags") };
            if (J.Get(i, "Properties") is IDictionary<string, object> d) foreach (var kv in d) it.P[kv.Key] = kv.Value?.ToString() ?? "";
            r.Items.Add(it);
        }
        var b = J.S(o, "SerializedBlobBase64");
        if (b.Length > 0) try { r.Blob = Convert.FromBase64String(b); } catch (FormatException) { }
        return r;
    }

    private static Dictionary<string, object> Body(string key, object value) => new Dictionary<string, object> { [key] = value };

    private static Dictionary<string, object> Grant(long defs, long qtys, uint n)
    {
        var d = Body("DefIds", I32s(defs, n).ToList());
        if (qtys != 0) d["Quantities"] = U32s(qtys, n);   // no quantity array: the server grants one of each
        return d;
    }

    /// <summary>One server call (worker only); on 401 the session is re-established once and the call retried.</summary>
    private static object? Api(string method, string path, object? body, int timeoutMs = 4000)
    {
        var t = Srv.Call(method, path, body, timeoutMs, out var st);
        if (t == null || st / 100 != 2) { if (t != null) Log.W("[Inventory] " + method + " " + path + " -> HTTP " + st + " " + (t.Length > 200 ? t.Substring(0, 200) : t)); return null; }
        return J.Parse(t) ?? new Dictionary<string, object>();
    }

    private static void Enqueue(Action work)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() => { foreach (var w in Work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[Inventory] work failed: " + ex.Message); } } }) { IsBackground = true, Name = "skynet-inventory" }.Start();
        Work.Add(work);
    }

    // ---------------- definitions, promos, prices ----------------

    private static T Locked<T>(Func<T> f) { lock (Defs) return f(); }

    private static int[] Ids(Func<Dictionary<string, string>, bool> where) => Locked(() => Defs.Where(kv => where(kv.Value)).Select(kv => kv.Key).ToArray());

    private static string Raw(Dictionary<string, string> d, string key) => d.TryGetValue(key, out var v) ? v : "";
    private static ulong Price(Dictionary<string, string> d) => ulong.TryParse(Raw(d, "price"), out var v) ? v : 0;
    private static bool HasPromoRule(Dictionary<string, string> d) => !string.IsNullOrWhiteSpace(Raw(d, "promo"));
    private static string[] Rules(Dictionary<string, string> d) => Raw(d, "promo").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToArray();
    private static bool Manual(Dictionary<string, string> d) => HasPromoRule(d) && Rules(d).Any(x => x.Equals("manual", StringComparison.OrdinalIgnoreCase));

    /// <summary>Promo definitions granted automatically: promo=1/true/yes, owns:(appid) for the running app, or ach:/played: rules (the server verifies those); "manual" never.</summary>
    private static bool Promo(Dictionary<string, string> d)
    {
        if (!HasPromoRule(d)) return false;
        var rules = Rules(d);
        if (rules.Length == 0 || rules.Any(x => x.Equals("manual", StringComparison.OrdinalIgnoreCase))) return false;
        if (rules.Any(x => x == "1" || x.Equals("true", StringComparison.OrdinalIgnoreCase) || x.Equals("yes", StringComparison.OrdinalIgnoreCase))) return true;
        var owns = rules.Where(x => x.StartsWith("owns:", StringComparison.OrdinalIgnoreCase)).Select(x => x.Substring(5).Trim()).ToArray();
        if (owns.Length == 0) return rules.Any(x => x.StartsWith("ach:", StringComparison.OrdinalIgnoreCase) || x.StartsWith("played:", StringComparison.OrdinalIgnoreCase));
        return owns.Any(a => uint.TryParse(a, out var id) && id != 0 && id == Srv.C.ReportedAppId);
    }

    /// <summary>AddPromoItem(s): a definition known without a promo rule grants nothing (Ok, empty); everything else goes to api/inventory/promo.</summary>
    private static R? AddPromo(int[] defs, bool single)
    {
        var send = Locked(() => defs.Where(x => !Defs.TryGetValue(x, out var d) || HasPromoRule(d)).ToArray());
        if (send.Length == 0) return new R { Ok = true, Local = true };
        return Op("POST", "api/inventory/promo", single ? Body("DefId", send[0]) : Body("DefIds", send.ToList()));
    }

    private static bool LoadDefinitions()
    {
        if (Interlocked.Exchange(ref _loading, 1) == 1) return true;
        Enqueue(() =>
        {
            try
            {
                var o = Srv.C.AppId == 0 ? null : Api("GET", "api/inventory/definitions?appId=" + Srv.C.AppId, null, 8000);
                if (o is System.Collections.IEnumerable list && !(o is IDictionary<string, object>))
                    lock (Defs)
                    {
                        Defs.Clear();
                        foreach (var e in list)
                        {
                            var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            if (J.Get(e, "Properties") is IDictionary<string, object> p) foreach (var kv in p) raw[kv.Key] = kv.Value?.ToString() ?? "";
                            raw["name"] = J.S(e, "Name"); raw["type"] = J.S(e, "Type");
                            raw["tradable"] = J.B(e, "Tradable") ? "1" : "0"; raw["marketable"] = J.B(e, "Marketable") ? "1" : "0";
                            Defs[J.I(e, "DefId")] = raw;
                        }
                    }
            }
            catch (Exception ex) { Log.W("[Inventory] LoadItemDefinitions failed: " + ex.Message); }
            Interlocked.Exchange(ref _loading, 0);
            Hub.Post(4702, new byte[0]);   // SteamInventoryDefinitionUpdate_t
        });
        return true;
    }

    private static bool DefinitionProperty(int def, string name, IntPtr buf, IntPtr pSize)
    {
        var v = Locked(() =>
        {
            if (!Defs.TryGetValue(def, out var d)) return null;
            return string.IsNullOrEmpty(name) ? string.Join(",", d.Keys) : d.TryGetValue(name, out var s) ? s : null;
        });
        if (v == null) { U32(pSize, 0); return false; }
        return Str(v, buf, pSize);
    }

    private static long RequestEligible(ulong steamId)
    {
        var call = Hub.NewCall();
        var b = new byte[24];   // SteamInventoryEligiblePromoItemDefIDs_t: result @0, steamID @8, count @16, cached data @20
        BitConverter.GetBytes(EOk).CopyTo(b, 0); BitConverter.GetBytes(steamId).CopyTo(b, 8); BitConverter.GetBytes(Ids(Manual).Length).CopyTo(b, 16);
        Hub.CompleteCall(call, 4703, b);
        return (long)call;
    }

    private static long RequestPrices()
    {
        var call = Hub.NewCall();
        var b = new byte[8];    // SteamInventoryRequestPricesResult_t: result @0, currency[4] @4
        BitConverter.GetBytes(EOk).CopyTo(b, 0); Encoding.ASCII.GetBytes("USD").CopyTo(b, 4);
        Hub.CompleteCall(call, 4705, b);
        return (long)call;
    }

    /// <summary>The purchase is granted straight away through api/inventory/purchase (no payment path); the call result completes at once.</summary>
    private static long StartPurchase(long defs, long qtys, uint n)
    {
        var ids = I32s(defs, n).ToList();
        var order = (ulong)DateTime.UtcNow.Ticks;
        if (ids.Count > 0) { var body = Grant(defs, qtys, n); Begin(() => Op("POST", "api/inventory/purchase", body), true); }
        var call = Hub.NewCall();
        var b = new byte[24];   // SteamInventoryStartPurchaseResult_t: result @0, order id @8, transaction id @16
        BitConverter.GetBytes(EOk).CopyTo(b, 0); BitConverter.GetBytes(order).CopyTo(b, 8); BitConverter.GetBytes(order ^ 0x5A5A5A5AUL).CopyTo(b, 16);
        Hub.CompleteCall(call, 4704, b);
        return (long)call;
    }

    private static long ItemsWithPrices(long pDefs, long pCurrent, long pBase, uint n)
    {
        var priced = Locked(() => Defs.Where(kv => Price(kv.Value) > 0).Select(kv => new KeyValuePair<int, ulong>(kv.Key, Price(kv.Value))).ToArray());
        for (var i = 0; i < Math.Min(n, priced.Length); i++)
        {
            if (pDefs != 0) Marshal.WriteInt32((IntPtr)pDefs, i * 4, priced[i].Key);
            if (pCurrent != 0) Marshal.WriteInt64((IntPtr)pCurrent, i * 8, (long)priced[i].Value);
            if (pBase != 0) Marshal.WriteInt64((IntPtr)pBase, i * 8, (long)priced[i].Value);
        }
        return 1;
    }

    private static long ItemPrice(int def, long pCurrent, long pBase)
    {
        var p = Locked(() => Defs.TryGetValue(def, out var d) ? Price(d) : 0);
        if (p == 0) return 0;
        if (pCurrent != 0) Marshal.WriteInt64((IntPtr)pCurrent, (long)p);
        if (pBase != 0) Marshal.WriteInt64((IntPtr)pBase, (long)p);
        return 1;
    }

    // ---------------- marshalling ----------------

    private static void U32(IntPtr p, int v) { if (p != IntPtr.Zero) Marshal.WriteInt32(p, v); }

    private static int[] I32s(long p, uint n)
    {
        if (p == 0 || n == 0) return new int[0];
        var a = new int[n]; Marshal.Copy((IntPtr)p, a, 0, (int)n); return a;
    }

    private static List<uint> U32s(long p, uint n) => I32s(p, n).Select(x => unchecked((uint)x)).ToList();

    private static List<ulong> U64s(long p, uint n)
    {
        if (p == 0 || n == 0) return new List<ulong>();
        var a = new long[n]; Marshal.Copy((IntPtr)p, a, 0, (int)n); return a.Select(x => unchecked((ulong)x)).ToList();
    }

    /// <summary>Two-call sizing: no buffer = count only; a buffer smaller than the count = false with the count.</summary>
    private static bool I32Out(int[] v, IntPtr buf, IntPtr pSize)
    {
        if (buf == IntPtr.Zero) { U32(pSize, v.Length); return true; }
        if ((pSize == IntPtr.Zero ? v.Length : Marshal.ReadInt32(pSize)) < v.Length) { U32(pSize, v.Length); return false; }
        if (v.Length > 0) Marshal.Copy(v, 0, buf, v.Length);
        U32(pSize, v.Length);
        return true;
    }

    /// <summary>UTF-8 string with its NUL: no buffer = needed size; a buffer too small = false with the needed size.</summary>
    private static bool Str(string v, IntPtr buf, IntPtr pSize)
    {
        var b = Encoding.UTF8.GetBytes(v ?? "");
        var need = b.Length + 1;
        if (buf == IntPtr.Zero) { U32(pSize, need); return true; }
        if ((pSize == IntPtr.Zero ? 0 : Marshal.ReadInt32(pSize)) < need) { U32(pSize, need); return false; }
        if (b.Length > 0) Marshal.Copy(b, 0, buf, b.Length);
        Marshal.WriteByte(buf, b.Length, 0);
        U32(pSize, need);
        return true;
    }
}
