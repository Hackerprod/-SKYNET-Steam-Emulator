using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SKYNET.Gc.Iface;

/// <summary>
/// iface selftest [--keep DIR]: offline checks on a synthetic capture (no game, no
/// injection), then the hook exe's own selftest. --keep leaves the synthetic capture in DIR (used to drive skynet-mcp).
/// </summary>
internal static class IfaceSelfTest
{
    private static int _ok, _fail;

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond) _ok++; else { _fail++; Console.WriteLine("FAIL " + name + (detail.Length > 0 ? ": " + detail : "")); }
    }

    private const string Id = "76561197960275660";

    // Runs a command with Console.Out captured.
    private static (int code, string text) Cap(Func<int> f)
    {
        var old = Console.Out;
        var sw = new StringWriter();
        Console.SetOut(sw);
        try { var c = f(); return (c, sw.ToString()); }
        finally { Console.SetOut(old); }
    }

    /// <summary>Builds a synthetic capture folder (iface.jsonl + marks.jsonl). Returns the folder.</summary>
    internal static string Synth(string dir)
    {
        Directory.CreateDirectory(dir);
        var utf8 = new UTF8Encoding(false);
        var q0 = Stopwatch.GetTimestamp();
        var step = Stopwatch.Frequency / 100;
        var seq = 0;
        var calls = new List<string>();
        void Call(string m, string[] a, string r, string? rn = null, string extra = "", bool self = false, int rep = 1, string iface = "SteamFriends017")
        {
            seq++;
            calls.Add("{\"k\":\"call\",\"seq\":" + seq + ",\"q\":" + (q0 + seq * step) + ",\"tid\":9216,\"i\":\"" + iface + "\",\"m\":\"" + m + "\",\"a\":" + JsonSerializer.Serialize(a) +
                      ",\"r\":" + JsonSerializer.Serialize(r) + (rn != null ? ",\"rn\":" + JsonSerializer.Serialize(rn) : "") + extra +
                      ",\"c\":\"client.dll+0x5A1B20\"" + (self ? ",\"self\":true" : "") + (rep > 1 ? ",\"rep\":" + rep + ",\"qlast\":" + (q0 + seq * step + 5) : "") + "}");
        }

        Call("GetPersonaState", Array.Empty<string>(), "1", "k_EPersonaStateOnline", self: true);
        for (var i = 0; i < 10; i++) Call("GetFriendRichPresence", new[] { Id, "h" + i }, "");
        Call("GetFriendCount", new[] { "0x6" }, "1", null, ",\"af\":\"k_EFriendFlagFriendshipRequested|k_EFriendFlagImmediate\"");
        Call("GetFriendByIndex", new[] { "0", "0x6" }, Id, "[U:1:9932]");
        Call("GetFriendByIndex", new[] { "1", "0x6" }, "0", "invalid");
        Call("GetFriendRelationship", new[] { Id }, "3", "k_EFriendRelationshipFriend", rep: 3);
        Call("GetFriendPersonaName", new[] { Id }, "Zoë = x");
        Call("GetFriendPersonaState", new[] { Id }, "1", "k_EPersonaStateOnline");
        Call("GetFriendGamePlayed", new[] { Id }, "true", null, ",\"o\":{\"gameID\":\"570\",\"ip\":0,\"port\":0,\"queryPort\":0,\"lobby\":\"0\"}");
        Call("GetFriendRichPresence", new[] { Id, "status" }, "#DOTA_RP_IDLE");
        Call("GetFriendRichPresence", new[] { Id, "party" }, "");
        Call("HasFriend", new[] { Id, "0x4" }, "true");
        Call("GetPersonaState", Array.Empty<string>(), "1", "k_EPersonaStateOnline");
        Call("ActivateGameOverlayToUser", new[] { "friendadd", Id }, "");
        Call("RequestUserInformation", new[] { Id, "false" }, "true");
        Call("GetFriendCount", new[] { "0x6" }, "1");
        for (var i = 0; i < 4; i++) Call("GetFriendRichPresence", new[] { Id, "c" + i }, "");
        Call("GetHSteamUser", new string[0], "7", iface: "SteamUser023");
        Call("BLoggedOn", new string[0], "true", iface: "SteamUser023");
        Call("GetSteamID", new string[0], Id, "[U:1:9932]", iface: "SteamUser023");
        Call("GetUserDataFolder", new[] { "0x7FFA11223344", "260" }, "true", iface: "SteamUser023");
        for (var i = 0; i < 10; i++) Call("GetFriendRichPresence", new[] { Id, "t" + i }, "");

        var meta = (string status) => "{\"k\":\"meta\",\"v\":1,\"provider\":\"steam\",\"pid\":1,\"qfreq\":" + Stopwatch.Frequency + ",\"q0\":" + q0 +
            ",\"ifaces\":[{\"i\":\"SteamFriends017\",\"slots\":80,\"patched\":[\"GetPersonaState\",\"GetFriendCount\",\"GetFriendByIndex\",\"GetFriendRelationship\",\"GetFriendPersonaState\",\"GetFriendPersonaName\",\"GetFriendGamePlayed\",\"GetFriendRichPresence\",\"HasFriend\",\"ActivateGameOverlayToUser\",\"RequestUserInformation\"],\"skipped\":0,\"error\":null},{\"i\":\"SteamUser023\",\"slots\":30,\"patched\":[\"GetHSteamUser\",\"BLoggedOn\",\"GetSteamID\",\"GetUserDataFolder\"],\"skipped\":1,\"error\":null}],\"status\":\"" + status + "\"}";
        var lines = new List<string> { meta("waiting"), meta("ok") };
        lines.Add("{\"k\":\"skip\",\"i\":\"SteamUser023\",\"m\":\"TrackAppUsageEvent\",\"why\":\"parameter gameID: unknown or by-value struct type CGameID\"}");
        lines.AddRange(calls);
        lines.Add("{\"k\":\"stop\",\"q\":" + (q0 + (seq + 5) * step) + ",\"records\":" + seq + ",\"dropped\":0,\"faults\":0}");
        File.WriteAllLines(Path.Combine(dir, "iface.jsonl"), lines, utf8);
        // Marks at known times: 1 "baseline", 2 "action", 3 "action" (same label twice), 4 "end".
        var marks = new[] { (1, "baseline", 5), (2, "action", 12), (3, "action", 20), (4, "end", 30) };
        File.WriteAllLines(Path.Combine(dir, "marks.jsonl"),
            marks.Select(m => "{\"k\":\"mark\",\"n\":" + m.Item1 + ",\"label\":\"" + m.Item2 + "\",\"q\":" + (q0 + m.Item3 * step + step / 2) + "}"), utf8);
        return dir;
    }

    public static int Run(string? keep)
    {
        var root = keep ?? Path.Combine(Path.GetTempPath(), "skynet-iface-selftest-" + Guid.NewGuid().ToString("N"));
        var dir = Synth(Path.Combine(root, "ok"));
        Readers(dir);
        if (keep == null) { try { Directory.Delete(root, true); } catch { } }
        else Console.WriteLine("synthetic capture kept: " + dir);

        var hook = Path.Combine(AppContext.BaseDirectory, "hook", "skynet-iface-hook.exe");
        if (File.Exists(hook))
        {
            using var p = Process.Start(new ProcessStartInfo(hook, "selftest") { UseShellExecute = false })!;
            p.WaitForExit();
            Check("hook exe selftest", p.ExitCode == 0, "exit " + p.ExitCode);
        }
        else Console.WriteLine("note: " + hook + " not found, hook selftest skipped");

        var gcHook = Path.Combine(AppContext.BaseDirectory, "hook", "skynet-gc-hook.exe");
        if (File.Exists(gcHook))
        {
            using var p = Process.Start(new ProcessStartInfo(gcHook, "selftest") { UseShellExecute = false })!;
            p.WaitForExit();
            Check("gc recorder selftest", p.ExitCode == 0, "exit " + p.ExitCode);
        }
        else Console.WriteLine("note: " + gcHook + " not found, recorder selftest skipped");
        Console.WriteLine("iface selftest: " + _ok + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }

    private static void Readers(string dir)
    {
        var cap = IfaceCapture.Load(dir);
        Check("load meta", cap.HasMeta && cap.MetaStr("status") == "ok" && cap.HasStop);
        Check("load calls", cap.Calls.Count == 43 && cap.Calls.Count(c => c.Self) == 1, "calls=" + cap.Calls.Count);
        Check("marks", cap.Marks.Count == 4);
        Check("mark start=first end=last", cap.ResolveMark("action", false)!.N == 2 && cap.ResolveMark("action", true)!.N == 3 && cap.ResolveMark("@last", true)!.N == 4 && cap.ResolveMark("3", false)!.Label == "action");

        var (c1, t1) = Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--method", "Relationship|Count" }));
        Check("timeline exit", c1 == 0);
        Check("timeline format", t1.Contains("GetFriendRelationship(" + Id + ") = 3 k_EFriendRelationshipFriend @client.dll+0x5A1B20 x3") && t1.Contains("T9216") && t1.Contains("+0.") , t1);
        Check("timeline marks interleaved", Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--limit", "100" })).text.Contains("--- mark 2 \"action\" ---"));
        var (_, tb) = Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--between", "baseline", "action", "--limit", "100" }));
        Check("between baseline..action(last)", tb.Contains("--- mark 1") && tb.Contains("--- mark 3") && !tb.Contains("--- mark 4") && !tb.Contains("#2 "), tb);
        var (_, tb2) = Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--between", "action", "@last", "--limit", "100" }));
        Check("between first action..@last", tb2.Contains("--- mark 2") && tb2.Contains("--- mark 4") && !tb2.Contains("--- mark 1"), tb2);
        foreach (var form in new[] { Id, "[U:1:9932]", "9932" })
        {
            var (_, ts) = Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--steamid", form, "--method", "GetFriendByIndex", "--limit", "100" }));
            Check("steamid form " + form, ts.Contains("GetFriendByIndex(0, 0x6) = " + Id + " [U:1:9932]") && !ts.Contains("GetFriendByIndex(1,"), ts);
        }
        var (_, tc) = Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--contains", "DOTA_RP" }));
        Check("contains", tc.Contains("#") && tc.Trim().Split('\n').Length == 1, tc);
        var (_, page) = Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--limit", "5", "--offset", "0" }));
        Check("pagination next_offset", page.Contains("next_offset="), page);
        var (cj, tj) = Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--limit", "3", "--json" }));
        Check("timeline json", cj == 0 && JsonDocument.Parse(tj).RootElement.GetProperty("rows").GetArrayLength() == 3);
        var (cq, tq) = Cap(() => IfaceCommand.Run(new[] { "query", "--dir", dir, "--method", "GetFriendCount|GetFriendRelationship" }));
        Check("query grouped", cq == 0 && tq.Contains("GetFriendCount(0x6) -> 1") && tq.Contains("x2  seq") && tq.Contains("-> 3 k_EFriendRelationshipFriend  x3") && tq.Contains("@client.dll+0x5A1B20"), tq);
        var oldErr = Console.Error; Console.SetError(TextWriter.Null);
        try { Check("query needs method", Cap(() => IfaceCommand.Run(new[] { "query", "--dir", dir })).code == 2); } finally { Console.SetError(oldErr); }
        var (_, qj) = Cap(() => IfaceCommand.Run(new[] { "query", "--dir", dir, "--method", "HasFriend", "--json" }));
        Check("query json", JsonDocument.Parse(qj).RootElement.GetProperty("rows")[0].GetProperty("count").GetInt32() == 1);
        var (cs, ts2) = Cap(() => IfaceCommand.Run(new[] { "status", "--dir", dir }));
        Check("status", cs == 0 && ts2.Contains("provider=steam status=ok") && ts2.Contains("SteamFriends017: patched=11") && ts2.Contains("SteamUser023: patched=4") && ts2.Contains("skip x1:") && ts2.Contains("records=42") && ts2.Contains("dropped=0") && ts2.Contains("marks=4") && ts2.Contains("stopped=True"), ts2);
        var (_, sj) = Cap(() => IfaceCommand.Run(new[] { "status", "--dir", dir, "--json" }));
        Check("status json", JsonDocument.Parse(sj).RootElement.GetProperty("records").GetInt32() == 42);
        var (_, tf) = Cap(() => IfaceCommand.Run(new[] { "timeline", "--dir", dir, "--iface", "SteamUser", "--limit", "100" }));
        Check("iface filter and Interface.Method names", tf.Contains("SteamUser023.BLoggedOn() = true") && tf.Contains("SteamUser023.GetSteamID() = " + Id + " [U:1:9932]") && !tf.Contains("SteamFriends017"), tf);
        var (cm, tm) = Cap(() => IfaceCommand.Run(new[] { "mark", "from", "the", "cli", "--dir", dir }));
        Check("mark cli", cm == 0 && tm.StartsWith("mark n=5") && IfaceCapture.Load(dir).Marks.Last().Label == "from the cli", tm);
    }
}
