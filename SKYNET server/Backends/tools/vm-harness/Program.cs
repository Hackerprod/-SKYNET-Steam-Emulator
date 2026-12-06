using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TypeSharp.Hosting;
using TypeSharp.VM.Memory;

// Usage:
//   VmHarness test <backendsRoot> [suite]   run tests/vm/<suite>/main.ts (all suites when omitted); prints PASS/FAIL lines
//   VmHarness compile <backendsRoot>        compile every Backends/<id>/main.ts (the _selftest sample included) with the framework
//   VmHarness names                         print the be* function names this fake host registers (one per line)
//
// The fake host implements the be* contract in memory. Names starting with beTest are harness-only controls.

if (args.Length >= 1 && args[0] == "names")
{
    foreach (var name in FakeHost.ContractNames) Console.WriteLine(name);
    return 0;
}

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: VmHarness test|compile <backendsRoot> [suite]");
    return 2;
}

var root = Path.GetFullPath(args[1]);
return args[0] switch
{
    "test" => await Runner.Test(root, args.Length > 2 ? args[2] : null),
    "compile" => await Runner.Compile(root),
    _ => 2
};

static class Runner
{
    // Same file set and order as the server host: the module entry file first, then the rest sorted by path.
    static IEnumerable<string> Sources(string root, string moduleDir, params string[] extraDirs)
    {
        var dirs = new List<string> { Path.Combine(root, "framework") };
        dirs.AddRange(extraDirs);
        dirs.Add(moduleDir);
        var files = dirs.SelectMany(dir => Directory.EnumerateFiles(dir, "*.ts", SearchOption.AllDirectories))
            .Where(file => !file.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFullPath).Distinct().OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var main = Path.GetFullPath(Path.Combine(moduleDir, "main.ts"));
        files.Remove(main);
        files.Insert(0, main);
        return files;
    }

    static async Task<TypeSharpRuntime> Build(FakeHost host, IEnumerable<string> files)
    {
        var builder = new TypeSharpRuntimeBuilder()
            .ConfigureLimits(o =>
            {
                o.ExecutionTimeout = TimeSpan.FromSeconds(10);
                o.MaximumInstructions = 100_000_000;
                o.MaximumMemoryBytes = 256L * 1024 * 1024;
            });
        host.Register(builder);
        foreach (var file in files) builder.AddSourceFile(file);
        return await builder.BuildAsync();
    }

    public static async Task<int> Test(string root, string? only)
    {
        var suitesRoot = Path.Combine(root, "tests", "vm");
        var suites = Directory.GetDirectories(suitesRoot).Where(d => Path.GetFileName(d) != "lib")
            .Where(d => only == null || Path.GetFileName(d) == only).OrderBy(d => d, StringComparer.Ordinal).ToList();
        if (suites.Count == 0) { Console.WriteLine("FAIL no suites found"); return 1; }
        int failed = 0, passed = 0;
        foreach (var suite in suites)
        {
            var name = Path.GetFileName(suite);
            // A suite may test a module: suite.json {"module": "<id>"} adds that module's sources and uses its fixtures.
            var config = Path.Combine(suite, "suite.json");
            var moduleId = File.Exists(config) ? JsonDocument.Parse(File.ReadAllText(config)).RootElement.GetProperty("module").GetString() : null;
            var host = new FakeHost(moduleId == null ? Path.Combine(suite, "fixtures") : Path.Combine(root, moduleId, "fixtures"));
            // suite.json {"fixtureAliases": {"schema": "battlerite/schema"}} makes the fixture path "schema/<file>" read
            // <backendsRoot>/battlerite/schema/<file> (read-only test input that is not a module fixture).
            if (File.Exists(config) && JsonDocument.Parse(File.ReadAllText(config)).RootElement.TryGetProperty("fixtureAliases", out var aliases))
                foreach (var alias in aliases.EnumerateObject()) host.AddAlias(alias.Name, Path.Combine(root, alias.Value.GetString()!));
            var extraDirs = moduleId == null ? new[] { Path.Combine(suitesRoot, "lib") } : new[] { Path.Combine(suitesRoot, "lib"), Path.Combine(root, moduleId) };
            string report;
            try
            {
                var rt = await Build(host, Sources(root, suite, extraDirs));
                report = await rt.InvokeAsync<string>("tests/vm/" + name, "run");
                await rt.DisposeAsync();
            }
            catch (Exception ex)
            {
                report = "FAIL " + name + " suite crashed: " + ex.GetType().Name + ": " + ex.Message.Replace("\r", " ").Replace("\n", " | ");
            }
            foreach (var line in report.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                Console.WriteLine($"[{name}] {line}");
                if (line.StartsWith("FAIL")) failed++; else if (line.StartsWith("PASS")) passed++;
            }
        }
        Console.WriteLine($"passed {passed}, failed {failed}");
        return failed == 0 && passed > 0 ? 0 : 1;
    }

    public static async Task<int> Compile(string root)
    {
        int failed = 0, checkedCount = 0;
        foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
        {
            var id = Path.GetFileName(dir);
            if (id.StartsWith('.') || id is "framework" or "tests" or "tools" or "node_modules") continue;
            if (!File.Exists(Path.Combine(dir, "main.ts"))) continue;
            checkedCount++;
            try
            {
                var rt = await Build(new FakeHost(Path.Combine(dir, "fixtures")), Sources(root, dir));
                await rt.DisposeAsync();
                Console.WriteLine("PASS compile " + id);
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine("FAIL compile " + id + ": " + ex.Message.Replace("\r", " ").Replace("\n", " | "));
            }
        }
        Console.WriteLine($"compiled {checkedCount}, failed {failed}");
        return failed == 0 ? 0 : 1;
    }
}

sealed class FakeHost
{
    public static readonly string[] ContractNames =
    {
        "beReq", "beReqBody", "beReqText", "beRespond", "beFallthrough",
        "beUtf8Decode", "beBase64Encode", "beBase64Decode", "beHexEncode", "beHexDecode",
        "beSha256", "beHmacSha256", "beRandomBytes", "beRsaEncrypt",
        "beSteamTicketsEnabled", "beSteamTicket", "beSteamUserName",
        "beDbGet", "beDbPut", "beDbDelete", "beDbList", "beFixtureExists", "beFixtureBytes", "beLog",
        "beWsEvent", "beWsAccept", "beWsSend", "beWsSendBinary", "beWsClose"
    };

    readonly string _fixtureDir;
    readonly SortedDictionary<string, SortedDictionary<string, string>> _db = new(StringComparer.Ordinal);
    readonly List<string> _logs = new();
    // Steam ticket identity of the fake: off until a suite sets up an app and its key (beTestTicketSetup).
    uint _ticketApp;
    byte[]? _ticketKey;
    bool _ticketsOn;
    // SKYNET user names by SteamID64 text, set by a suite (beTestSetPersona); read through beSteamUserName only while the ticket opt-in is on.
    readonly Dictionary<string, string> _personas = new(StringComparer.Ordinal);
    string _method = "GET", _host = "", _path = "/", _query = "";
    List<string[]> _headers = new();
    byte[] _body = Array.Empty<byte>();
    string _decision = "none";
    int _status;
    List<string[]> _respHeaders = new();
    byte[]? _respBody;

    // The scripted WebSocket event and what the module did during it.
    bool _wsActive;
    string _wsKind = "open", _wsText = "", _wsReason = "";
    int _wsConn, _wsCode;
    bool _wsBinary, _wsClean, _wsHasText;
    byte[]? _wsBytes;
    readonly List<(bool Binary, string Text, byte[] Bytes)> _wsSends = new();
    int? _wsCloseCode;
    string _wsCloseReason = "";
    readonly List<string> _wsFaults = new();

    bool WsCanAct(string fn, string kind)
    {
        if (!_wsActive) { _wsFaults.Add("no websocket event is being handled"); return false; }
        if (_wsKind != kind) { _wsFaults.Add(fn + " is only valid in an " + kind + " event"); return false; }
        return true;
    }

    // Frames after a close are a host fault and dropped.
    bool WsCanSend(string fn)
    {
        if (!_wsActive) { _wsFaults.Add("no websocket event is being handled"); return false; }
        if (_wsCloseCode != null) { _wsFaults.Add(fn + " after beWsClose in the same event"); return false; }
        return true;
    }

    public FakeHost(string fixtureDir) { _fixtureDir = fixtureDir; }

    readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    public void AddAlias(string name, string dir) => _aliases[name] = dir;

    static TsValue Seconds(uint v) => v <= int.MaxValue ? TsValue.FromInt32((int)v) : TsValue.FromFloat64(v);
    static string Str(TsValue[] a, int i) => a.Length > i && a[i] is TsStringValue s ? s.Value : throw new ArgumentException($"argument {i} must be a string");
    static byte[] Bytes(TsValue[] a, int i) => a.Length > i && a[i] is TsUint8ArrayValue b ? b.Value : throw new ArgumentException($"argument {i} must be a Uint8Array");

    static double Num(TsValue v) => v switch
    {
        TsInt32Value i => i.Value,
        TsInt64Value l => l.Value,
        TsFloat64Value d => d.Value,
        _ => throw new ArgumentException("number expected")
    };

    static TsValue ArrayOfStrings(IEnumerable<string[]> pairs)
    {
        var outer = new TsArray();
        foreach (var pair in pairs)
        {
            var inner = new TsArray();
            foreach (var s in pair) inner.Add(TsValue.FromString(s));
            outer.Add(new TsArrayValue(inner));
        }
        return new TsArrayValue(outer);
    }

    static List<string[]> PairsFrom(TsValue v)
    {
        var list = new List<string[]>();
        if (v is not TsArrayValue av) return list;
        for (int i = 0; i < av.Value.Count; i++)
            if (av.Value.Get(i) is TsArrayValue inner)
                list.Add(new[] { inner.Value.Get(0).RawValue?.ToString() ?? "", inner.Value.Get(1).RawValue?.ToString() ?? "" });
        return list;
    }

    public static JsonNode? ToJson(TsValue v) => v switch
    {
        TsVoid or TsNull => null,
        TsBoolValue b => JsonValue.Create(b.Value),
        TsInt32Value i => JsonValue.Create(i.Value),
        TsInt64Value l => JsonValue.Create(l.Value),
        TsUInt64Value u => JsonValue.Create(u.Value),
        TsFloat32Value f => JsonValue.Create(f.Value),
        TsFloat64Value d => JsonValue.Create(d.Value),
        TsStringValue s => JsonValue.Create(s.Value),
        TsUint8ArrayValue u8 => new JsonArray(u8.Value.Select(x => (JsonNode?)JsonValue.Create((int)x)).ToArray()),
        TsArrayValue av => ToJsonArray(av.Value),
        TsObjectValue ov => ToJsonObject(ov.Value),
        _ => throw new NotSupportedException("cannot serialise " + v.GetType().Name)
    };

    static JsonNode ToJsonArray(TsArray arr)
    {
        var a = new JsonArray();
        for (int i = 0; i < arr.Count; i++) a.Add(ToJson(arr.Get(i)));
        return a;
    }

    static JsonNode ToJsonObject(TsObject obj)
    {
        var o = new JsonObject();
        foreach (var kv in obj.Fields) if (kv.Value is not TsFunctionValue) o[kv.Key] = ToJson(kv.Value);
        return o;
    }

    // Integers cross as Int32 (fits) else Int64; fractions as Float64.
    public static TsValue FromJson(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new TsObject("Object");
                foreach (var p in e.EnumerateObject()) o.SetField(p.Name, FromJson(p.Value));
                return TsValue.FromObject(o);
            case JsonValueKind.Array:
                var a = new TsArray();
                foreach (var x in e.EnumerateArray()) a.Add(FromJson(x));
                return new TsArrayValue(a);
            case JsonValueKind.String: return TsValue.FromString(e.GetString()!);
            case JsonValueKind.True: return TsValue.FromBool(true);
            case JsonValueKind.False: return TsValue.FromBool(false);
            case JsonValueKind.Number:
                if (e.TryGetInt32(out var i32)) return TsValue.FromInt32(i32);
                if (e.TryGetInt64(out var i64)) return TsValue.FromInt64(i64);
                return TsValue.FromFloat64(e.GetDouble());
            default: return TsValue.Null;
        }
    }

    static TsValue InputOrNull(Func<TsValue> convert)
    {
        try { return convert(); }
        catch (Exception ex) when (ex is JsonException or FormatException or DecoderFallbackException or CryptographicException or ArgumentException) { return TsValue.Null; }
    }

    static byte[] DecodeBase64(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }

    string FixturePath(string rel)
    {
        if (rel.Length == 0 || rel.Contains("..") || Path.IsPathRooted(rel) || rel.Contains(':') || rel.Contains('\\'))
            throw new ArgumentException("bad fixture path");
        var dir = _fixtureDir;
        var slash = rel.IndexOf('/');
        if (slash > 0 && _aliases.TryGetValue(rel.Substring(0, slash), out var aliasDir)) { dir = aliasDir; rel = rel.Substring(slash + 1); }
        var full = Path.GetFullPath(Path.Combine(dir, rel));
        if (!full.StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("bad fixture path");
        return full;
    }

    SortedDictionary<string, string> Collection(string name)
    {
        if (!_db.TryGetValue(name, out var c)) _db[name] = c = new SortedDictionary<string, string>(StringComparer.Ordinal);
        return c;
    }

    public void Register(TypeSharpRuntimeBuilder b)
    {
        b.RegisterHostFunction("be", "beReq", _ =>
        {
            var o = new TsObject("Object");
            o.SetField("method", TsValue.FromString(_method));
            o.SetField("host", TsValue.FromString(_host));
            o.SetField("path", TsValue.FromString(_path));
            o.SetField("query", TsValue.FromString(_query));
            o.SetField("headers", ArrayOfStrings(_headers));
            o.SetField("session", TsValue.FromString("session-1"));
            o.SetField("clientIp", TsValue.FromString("127.0.0.1"));
            o.SetField("pid", TsValue.FromInt32(4242));
            o.SetField("tls", TsValue.FromBool(true));
            return TsValue.FromObject(o);
        });
        b.RegisterHostFunction("be", "beReqBody", _ => TsValue.FromUint8Array(_body));
        b.RegisterHostFunction("be", "beReqText", _ => TsValue.FromString(Encoding.UTF8.GetString(_body)));
        b.RegisterHostFunction("be", "beRespond", a =>
        {
            _decision = "respond";
            _status = (int)Num(a[0]);
            _respHeaders = PairsFrom(a[1]);
            _respBody = a.Length > 2 && a[2] is TsUint8ArrayValue bytes ? bytes.Value : null;
            return TsValue.Void;
        });
        b.RegisterHostFunction("be", "beFallthrough", _ => { _decision = "fallthrough"; return TsValue.Void; });

        // WebSocket: a misuse is recorded as a fault and the call does nothing, unlike the server host, which throws and ends the handler; the suites assert that `faults` is empty.
        b.RegisterHostFunction("be", "beWsEvent", _ =>
        {
            if (!_wsActive) { _wsFaults.Add("no websocket event is being handled"); return TsValue.Null; }
            var o = new TsObject("Object");
            o.SetField("kind", TsValue.FromString(_wsKind));
            o.SetField("connId", TsValue.FromInt32(_wsConn));
            o.SetField("binary", TsValue.FromBool(_wsBinary));
            o.SetField("text", _wsHasText ? TsValue.FromString(_wsText) : TsValue.Null);
            o.SetField("bytes", _wsBytes == null ? TsValue.Null : TsValue.FromUint8Array(_wsBytes));
            o.SetField("code", TsValue.FromInt32(_wsCode));
            o.SetField("reason", TsValue.FromString(_wsReason));
            o.SetField("clean", TsValue.FromBool(_wsClean));
            return TsValue.FromObject(o);
        });
        b.RegisterHostFunction("be", "beWsAccept", _ =>
        {
            if (!WsCanAct("beWsAccept", "open")) return TsValue.Void;
            _decision = "accept";
            return TsValue.Void;
        });
        b.RegisterHostFunction("be", "beWsSend", a =>
        {
            if (WsCanSend("beWsSend")) _wsSends.Add((false, Str(a, 0), Array.Empty<byte>()));
            return TsValue.Void;
        });
        b.RegisterHostFunction("be", "beWsSendBinary", a =>
        {
            if (WsCanSend("beWsSendBinary")) _wsSends.Add((true, "", Bytes(a, 0)));
            return TsValue.Void;
        });
        b.RegisterHostFunction("be", "beWsClose", a =>
        {
            if (WsCanSend("beWsClose")) { _wsCloseCode = (int)Num(a[0]); _wsCloseReason = Str(a, 1); }
            return TsValue.Void;
        });

        // Invalid input data gives null like the server host (it returns, nothing is recorded); a wrong argument type throws.
        b.RegisterHostFunction("be", "beUtf8Decode", a => InputOrNull(() => TsValue.FromString(new UTF8Encoding(false, true).GetString(Bytes(a, 0)))));
        b.RegisterHostFunction("be", "beBase64Encode", a =>
        {
            var s = Convert.ToBase64String(Bytes(a, 0));
            if (a.Length > 1 && a[1] is TsBoolValue { Value: true }) s = s.TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return TsValue.FromString(s);
        });
        b.RegisterHostFunction("be", "beBase64Decode", a => InputOrNull(() => TsValue.FromUint8Array(DecodeBase64(Str(a, 0)))));
        b.RegisterHostFunction("be", "beHexEncode", a => TsValue.FromString(Convert.ToHexString(Bytes(a, 0)).ToLowerInvariant()));
        b.RegisterHostFunction("be", "beHexDecode", a => InputOrNull(() => TsValue.FromUint8Array(Convert.FromHexString(Str(a, 0)))));

        b.RegisterHostFunction("be", "beSha256", a => TsValue.FromUint8Array(SHA256.HashData(Bytes(a, 0))));
        b.RegisterHostFunction("be", "beHmacSha256", a => TsValue.FromUint8Array(HMACSHA256.HashData(Bytes(a, 0), Bytes(a, 1))));
        b.RegisterHostFunction("be", "beRandomBytes", a =>
        {
            var n = (int)Num(a[0]);
            if (n < 0 || n > 4096) throw new ArgumentException("count out of range");
            return TsValue.FromUint8Array(RandomNumberGenerator.GetBytes(n));
        });
        b.RegisterHostFunction("be", "beRsaEncrypt", a =>
        {
            var pem = Str(a, 0);
            var data = Bytes(a, 1);
            var padding = Str(a, 2) switch
            {
                "pkcs1" => RSAEncryptionPadding.Pkcs1,
                "oaep" => RSAEncryptionPadding.OaepSHA1,
                _ => throw new InvalidOperationException("padding must be pkcs1 or oaep")
            };
            return InputOrNull(() =>
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(pem);
                return TsValue.FromUint8Array(rsa.Encrypt(data, padding));
            });
        });

        // Same verification as the server host (the codec file is linked into this project); the key is chosen by the suite.
        b.RegisterHostFunction("be", "beSteamUserName", a =>
        {
            var id = Str(a, 0);
            return _ticketsOn && _personas.TryGetValue(id, out var name) ? TsValue.FromString(name) : TsValue.Null;
        });
        b.RegisterHostFunction("be", "beTestSetPersona", a =>
        {
            if (a.Length > 1 && a[1] is TsStringValue n) _personas[Str(a, 0)] = n.Value; else _personas.Remove(Str(a, 0));
            return TsValue.Void;
        });
        b.RegisterHostFunction("be", "beSteamTicketsEnabled", _ => TsValue.FromBool(_ticketsOn));
        b.RegisterHostFunction("be", "beSteamTicket", a =>
        {
            var appId = (int)Num(a[0]);
            var text = Str(a, 1);
            if (_ticketKey == null || appId <= 0 || (uint)appId != _ticketApp) return TsValue.Null;
            if (!SKYNET_server.Services.SteamTicketVerifier.TryVerify(text, (uint)appId, _ticketKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out var t)) return TsValue.Null;
            var o = new TsObject("Object");
            o.SetField("steamId", TsValue.FromString(t.SteamId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            o.SetField("appId", Seconds(t.AppId));
            o.SetField("issuedAt", Seconds(t.IssueTime));
            o.SetField("validUntil", Seconds(t.ValidUntil));
            o.SetField("ticketId", TsValue.FromString(t.TicketId));
            return TsValue.FromObject(o);
        });

        b.RegisterHostFunction("be", "beDbGet", a =>
            Collection(Str(a, 0)).TryGetValue(Str(a, 1), out var json) ? FromJson(JsonDocument.Parse(json).RootElement.Clone()) : TsValue.Null);
        b.RegisterHostFunction("be", "beDbPut", a =>
        {
            var json = ToJson(a[2])?.ToJsonString() ?? "null";
            if (Encoding.UTF8.GetByteCount(json) > 4 * 1024 * 1024) throw new ArgumentException("document too large");
            Collection(Str(a, 0))[Str(a, 1)] = json;
            return TsValue.Void;
        });
        b.RegisterHostFunction("be", "beDbDelete", a => TsValue.FromBool(Collection(Str(a, 0)).Remove(Str(a, 1))));
        b.RegisterHostFunction("be", "beDbList", a =>
        {
            var prefix = a.Length > 1 && a[1] is TsStringValue ps ? ps.Value : "";
            var limit = a.Length > 2 ? (int)Num(a[2]) : 100;
            var rows = new TsArray();
            foreach (var kv in Collection(Str(a, 0)))
            {
                if (rows.Count >= limit) break;
                if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var row = new TsObject("Object");
                row.SetField("id", TsValue.FromString(kv.Key));
                row.SetField("value", FromJson(JsonDocument.Parse(kv.Value).RootElement.Clone()));
                rows.Add(TsValue.FromObject(row));
            }
            return new TsArrayValue(rows);
        });

        b.RegisterHostFunction("be", "beFixtureExists", a => TsValue.FromBool(File.Exists(FixturePath(Str(a, 0)))));
        b.RegisterHostFunction("be", "beFixtureBytes", a => TsValue.FromUint8Array(File.ReadAllBytes(FixturePath(Str(a, 0)))));
        b.RegisterHostFunction("be", "beLog", a => { _logs.Add(Str(a, 0) + ": " + Str(a, 1)); return TsValue.Void; });

        // Harness-only controls.
        b.RegisterHostFunction("be", "beTestSetRequest", a =>
        {
            _method = Str(a, 0); _host = Str(a, 1); _path = Str(a, 2); _query = Str(a, 3);
            _headers = PairsFrom(a[4]);
            _body = a.Length > 5 && a[5] is TsUint8ArrayValue body ? body.Value : Array.Empty<byte>();
            _decision = "none"; _status = 0; _respHeaders = new(); _respBody = null;
            return TsValue.Void;
        });
        b.RegisterHostFunction("be", "beTestDecision", _ =>
        {
            var o = new TsObject("Object");
            o.SetField("kind", TsValue.FromString(_decision));
            o.SetField("status", TsValue.FromInt32(_status));
            o.SetField("headers", ArrayOfStrings(_respHeaders));
            o.SetField("body", _respBody == null ? TsValue.Null : TsValue.FromUint8Array(_respBody));
            return TsValue.FromObject(o);
        });
        b.RegisterHostFunction("be", "beTestLogs", _ =>
        {
            var arr = new TsArray();
            foreach (var l in _logs) arr.Add(TsValue.FromString(l));
            return new TsArrayValue(arr);
        });
        b.RegisterHostFunction("be", "beTestTicketSetup", a =>
        {
            _ticketApp = (uint)Num(a[0]);
            _ticketKey = a.Length > 1 && a[1] is TsUint8ArrayValue k ? k.Value : null;
            // The manifest flag alone: on with a key, or on without one when the suite says so (a key that cannot be read).
            _ticketsOn = a.Length > 2 && a[2] is TsBoolValue flag ? flag.Value : _ticketKey != null;
            return TsValue.Void;
        });
        // The SteamID64 comes in as decimal text and is parsed to a ulong here: no script number ever holds it.
        b.RegisterHostFunction("be", "beTestMakeTicket", a =>
        {
            var ticket = SKYNET_server.Services.EncryptedAppTicketCodec.Create(
                ulong.Parse(Str(a, 0), System.Globalization.CultureInfo.InvariantCulture), (uint)Num(a[1]), Array.Empty<byte>(), Bytes(a, 2), (uint)Num(a[3]), (uint)Num(a[4]),
                tagged: !(a.Length > 5 && a[5] is TsBoolValue { Value: false }));
            return TsValue.FromString(Convert.ToBase64String(ticket));
        });
        // The validation forgery: a ticket issued to attackerId with client-chosen user data (an untagged server), cut into a ticket for victimId.
        b.RegisterHostFunction("be", "beTestForgedTicket", a =>
        {
            var victim = ulong.Parse(Str(a, 0), System.Globalization.CultureInfo.InvariantCulture);
            var app = (uint)Num(a[1]);
            var issued = (uint)Num(a[3]);
            var until = (uint)Num(a[4]);
            var userData = SKYNET_server.Services.EncryptedAppTicketForgery.ForgedUserData(victim, app, issued, until);
            var real = SKYNET_server.Services.EncryptedAppTicketCodec.Create(76561198000000001UL, app, userData, Bytes(a, 2), issued, until);
            return TsValue.FromString(Convert.ToBase64String(SKYNET_server.Services.EncryptedAppTicketForgery.Cut(real, userData)));
        });
        b.RegisterHostFunction("be", "beTestRsaKeyPair", a =>
        {
            using var rsa = RSA.Create(a.Length > 0 ? (int)Num(a[0]) : 1024);
            var o = new TsObject("Object");
            o.SetField("publicPem", TsValue.FromString(rsa.ExportSubjectPublicKeyInfoPem()));
            o.SetField("privatePem", TsValue.FromString(rsa.ExportPkcs8PrivateKeyPem()));
            return TsValue.FromObject(o);
        });
        b.RegisterHostFunction("be", "beTestRsaDecrypt", a =>
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(Str(a, 0));
            var padding = Str(a, 2) == "oaep" ? RSAEncryptionPadding.OaepSHA1 : RSAEncryptionPadding.Pkcs1;
            return TsValue.FromUint8Array(rsa.Decrypt(Bytes(a, 1), padding));
        });
        // Scripts the next WebSocket event; clears the outputs of the previous one.
        b.RegisterHostFunction("be", "beTestSetWsEvent", a =>
        {
            _wsActive = true;
            _wsKind = Str(a, 0);
            _wsConn = (int)Num(a[1]);
            _wsBinary = a.Length > 2 && a[2] is TsBoolValue { Value: true };
            _wsHasText = a.Length > 3 && a[3] is TsStringValue;
            _wsText = _wsHasText ? Str(a, 3) : "";
            _wsBytes = a.Length > 4 && a[4] is TsUint8ArrayValue wb ? wb.Value : null;
            _wsCode = a.Length > 5 ? (int)Num(a[5]) : 0;
            _wsReason = a.Length > 6 && a[6] is TsStringValue wr ? wr.Value : "";
            _wsClean = a.Length > 7 && a[7] is TsBoolValue { Value: true };
            _wsSends.Clear(); _wsCloseCode = null; _wsCloseReason = ""; _wsFaults.Clear();
            _decision = "none"; _status = 0; _respHeaders = new(); _respBody = null;
            return TsValue.Void;
        });
        b.RegisterHostFunction("be", "beTestWsEnd", _ => { _wsActive = false; return TsValue.Void; });
        b.RegisterHostFunction("be", "beTestWsResult", _ =>
        {
            var o = new TsObject("Object");
            var sends = new TsArray();
            foreach (var s in _wsSends)
            {
                var item = new TsObject("Object");
                item.SetField("binary", TsValue.FromBool(s.Binary));
                item.SetField("text", s.Binary ? TsValue.Null : TsValue.FromString(s.Text));
                item.SetField("bytes", s.Binary ? TsValue.FromUint8Array(s.Bytes) : TsValue.Null);
                sends.Add(TsValue.FromObject(item));
            }
            var faults = new TsArray();
            foreach (var f in _wsFaults) faults.Add(TsValue.FromString(f));
            o.SetField("decision", TsValue.FromString(_decision));
            o.SetField("sends", new TsArrayValue(sends));
            o.SetField("closeCode", _wsCloseCode == null ? TsValue.Null : TsValue.FromInt32(_wsCloseCode.Value));
            o.SetField("closeReason", TsValue.FromString(_wsCloseReason));
            o.SetField("faults", new TsArrayValue(faults));
            return TsValue.FromObject(o);
        });
        b.RegisterHostFunction("be", "beTestThrow", _ => throw new InvalidOperationException("host failure"));
    }
}
