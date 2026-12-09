using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Client.Diag;

/// <summary>
/// `SKYNET Steam Client.exe --verify-diag --fixture &lt;SkynetDiagFixture.exe&gt; [--out file]`: the self-check of the problem diagnosis. No real game, no Steam, no server: the fixture exe stands in for a game
/// (scripted hook log, exit code, window behaviour) and is started with GameLauncher.Launch in ObserveOnly mode. Window fixtures are skipped (SKIP) without an interactive desktop.
/// </summary>
internal static partial class DiagSelfCheck
{
    private static int _n, _bad;
    private static TextWriter _out = Console.Out;
    private static string _fixture = "", _work = "";

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);

    private static void Check(bool ok, string what) { _n++; if (!ok) _bad++; _out.WriteLine((ok ? "diag ok: " : "diag FAIL: ") + what); _out.Flush(); }
    private static void Info(string s) { _out.WriteLine("diag info: " + s); _out.Flush(); }

    public static int Run(string[] args)
    {
        string? outFile = null;
        for (var i = 0; i < args.Length - 1; i++) { if (args[i] == "--fixture") _fixture = args[i + 1]; if (args[i] == "--out") outFile = args[i + 1]; }
        try { AttachConsole(-1); } catch { }
        TextWriter w;
        if (outFile != null) w = new StreamWriter(outFile, false, new UTF8Encoding(false)) { AutoFlush = true };
        else w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        _out = w;
        if (!File.Exists(_fixture)) { _out.WriteLine("diag FAIL: --fixture <SkynetDiagFixture.exe> is required"); return 1; }
        _work = Path.Combine(Path.GetTempPath(), "skynet-diag-check-" + Process.GetCurrentProcess().Id);
        DiagBundles.RootOverride = Path.Combine(_work, "diagnostics");
        try
        {
            Directory.CreateDirectory(_work);
            Classifier(); Redaction(); Tail(); Pe(); Bundles(); Config();
            OffProof();
            Scenarios();
            Extra();
        }
        catch (Exception ex) { Check(false, "the check itself threw: " + ex); }
        finally { try { Directory.Delete(_work, true); } catch { } }
        _out.WriteLine("diag: " + _n + " checks, " + _bad + " problems");
        _out.Flush();
        return _bad == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ pure parts

    private static RunFacts Alive(long now) => new() { NowMs = now };

    private static void Classifier()
    {
        var t = DiagThresholds.Default;
        string S(RunFacts f) => RunVerdict.Classify(f, t).State;
        Check(S(Alive(5000)) == VerdictState.Ok, "classifier: a quiet live run is ok");
        var f = Alive(3000); f.RootAlive = false; f.ExitCode = unchecked((int)0xC0000005); f.EndAtMs = 3000; f.ExitAtMs = 3000;
        Check(S(f) == VerdictState.Crashed, "classifier: exit code 0xC0000005 is crashed");
        f = Alive(3000); f.RootAlive = false; f.ExitCode = unchecked((int)0xC000013A); f.EndAtMs = 3000; f.ExitAtMs = 3000; f.ArmedSeen = true;
        Check(S(f) != VerdictState.Crashed, "classifier: 0xC000013A (Ctrl+C) is not a crash");
        f = Alive(3000); f.RootAlive = false; f.ExitCode = unchecked((int)0xC0000142); f.EndAtMs = 3000; f.ExitAtMs = 3000;
        var r = RunVerdict.Classify(f, t);
        Check(r.State == VerdictState.ExitedEarly && r.Summary.Contains("failed to start"), "classifier: 0xC0000142 is exited-early with its own wording");
        f = Alive(3000); f.RootAlive = false; f.ExitCode = 1; f.EndAtMs = 3000; f.ExitAtMs = 3000; f.FatalLines.Add("ERROR SHIM-FATAL x");
        Check(S(f) == VerdictState.Crashed, "classifier: SHIM-FATAL then exit is crashed");
        f = Alive(3000); f.RootAlive = false; f.ExitCode = 0; f.EndAtMs = 3000; f.ExitAtMs = 3000;
        Check(S(f) == VerdictState.ExitedEarly, "classifier: ended in 3 s without arming is exited-early");
        f.ArmedSeen = true; Check(S(f) == VerdictState.Ok, "classifier: ... but not when the hook armed");
        f = Alive(3000); f.RootAlive = false; f.ExitCode = 0; f.EndAtMs = 3000; f.ExitAtMs = 3000; f.TreeAlive = 1;
        Check(S(f) == VerdictState.Ok, "classifier: bootstrapper (root ended, a child lives) is not exited-early");
        f = Alive(30000); f.RootAlive = false; f.ExitCode = 0; f.ExitAtMs = 500; f.EndAtMs = 30000;
        Check(S(f) == VerdictState.Ok, "classifier: bootstrapper whose child ran 30 s is not exited-early");
        f = Alive(3000); f.RootAlive = false; f.ExitCode = 0; f.EndAtMs = 3000; f.ExitAtMs = 3000; f.ProtectedExe = true;
        Check(S(f) == VerdictState.UnsupportedProtectedExe, "classifier: .bind + early end + no window + no marker is unsupported-protected-exe");
        f.WindowSeen = true; Check(S(f) == VerdictState.ExitedEarly, "classifier: ... with a window seen it is only exited-early");
        f = Alive(3000); f.RootAlive = false; f.ExitCode = 0; f.EndAtMs = 3000; f.ExitAtMs = 3000; f.ProtectedExe = true; f.TreeAlive = 1;
        Check(S(f) != VerdictState.UnsupportedProtectedExe, "classifier: .bind with a child alive is not unsupported");
        f = Alive(40000); f.GcSendFirstMs = 10000; f.ArmedSeen = true; f.SessionOkSeen = true;
        Check(S(f) == VerdictState.NoGc, "classifier: GC SendMessage and no Retrieve for 30 s is no-gc");
        f.GcRetrieveSeen = true; Check(S(f) == VerdictState.Ok, "classifier: a Retrieve clears it");
        f = Alive(15000); f.GcSendFirstMs = 10000; f.ArmedSeen = true; f.SessionOkSeen = true;
        Check(S(f) == VerdictState.Ok, "classifier: no-gc waits the full 20 s");
        f = Alive(40000); f.ServerFailMs.AddRange(new long[] { 38000, 38500, 39000 }); f.GcSendFirstMs = 10000;
        Check(S(f) == VerdictState.NoServer, "classifier: 3 failures in 30 s beat no-gc");
        f = Alive(90000); f.ServerFailMs.AddRange(new long[] { 38000, 38500, 39000 });
        Check(S(f) == VerdictState.Ok, "classifier: old failures expire");
        f = Alive(30000); f.FirstHookLineMs = 1000; f.ArmedSeen = true;
        Check(S(f) == VerdictState.NoServer, "classifier: no session ok 20 s after the first hook line is no-server");
        f = Alive(40000); f.UgcFailMs.AddRange(new long[] { 30000, 31000, 32000 });
        Check(S(f) == VerdictState.UgcFailure, "classifier: 3 workshop failures in 60 s is ugc-failure");
        f = Alive(100000); f.LogIdleMs = 80000; f.CpuPercent = 0.3;
        Check(S(f) == VerdictState.Stalled, "classifier: 80 s silent log and idle CPU is stalled");
        f.CpuPercent = 30; Check(S(f) == VerdictState.Ok, "classifier: ... not when the CPU is busy");
        f = Alive(100000); f.LogIdleMs = 50000; f.CpuPercent = 0.3;
        Check(S(f) == VerdictState.Ok, "classifier: the hook's own minute line keeps a healthy log from looking idle");
        f = Alive(100000); f.OpenStallGapMs = 12000;
        Check(S(f) == VerdictState.Stalled, "classifier: an open STALL-GAP of 12 s is stalled");
        f = Alive(100000); f.HitsEverSeen = true; f.HitsStaleMs = 15000;
        Check(S(f) == VerdictState.HookSilent, "classifier: a hits file not rewritten for 15 s is hook-silent");
        f = Alive(100000); f.HitsEverSeen = false; f.HitsStaleMs = 15000;
        Check(S(f) == VerdictState.Ok, "classifier: no hits file ever seen gives no hook-silent");
        f = Alive(100000); f.RootAlive = false; f.ExitCode = 0; f.ExitAtMs = f.EndAtMs = 15000; f.GcSendFirstMs = 1000; f.ArmedSeen = true; f.SessionOkSeen = true;
        Check(S(f) == VerdictState.Ok, "classifier: no-gc is measured to the instant the game ended (14 s), not to the quiet time after it");
        f.EndAtMs = f.ExitAtMs = 40000; Check(S(f) == VerdictState.NoGc, "classifier: ... and still fires when the game lived 39 s after the send");
        f = Alive(30000); f.HungWindowMs = 12000; f.CpuPercent = 0.2; f.LogIdleMs = -1;
        Check(S(f) == VerdictState.Hung, "classifier: a log never read counts as silent since the launch: an idle hung window is hung");
        f = Alive(5000); f.HungWindowMs = 12000; f.CpuPercent = 0.2; f.LogIdleMs = -1;
        Check(S(f) == VerdictState.NotResponding, "classifier: ... but not before the 10 s grace window has passed");
        f = Alive(100000); f.RootAlive = false; f.ExitCode = unchecked((int)0xC0000005); f.ExitAtMs = f.EndAtMs = 90000; f.ServerFailMs.AddRange(new long[] { 99000, 99100, 99200 }); f.GcSendFirstMs = 1000;
        Check(S(f) == VerdictState.Crashed, "classifier: crashed beats no-server and no-gc");
    }

    private static void Redaction()
    {
        var game = @"D:\Games\My Game";
        var rd = new DiagRedact(new[] { game }, "MYPC-01", "alice", @"C:\Users\alice");
        var v = new (string In, string[] Leaks, string[] Keep)[]
        {
            ("hook up config: Role=client ini=D:\\Games\\My Game\\SKYNET\\steam_api.ini ClientInstanceId=abc123SECRET AppId=570 account=1000123 persona=Secret Person server=http://192.168.1.50:27080/ logSuffix=", new[] { "Secret Person", "abc123SECRET", "192.168.1.50" }, new[] { "AppId=570", "<game>\\SKYNET\\steam_api.ini", "logSuffix=" }),
            ("session ok steamId=76561198012345678 persona=Mr Bob", new[] { "Mr Bob", "76561198012345678" }, new[] { "5678" }),
            ("shim armed: iat-slots=14 module=0x7FF0 C:\\Users\\alice\\Desktop\\x\\steam_api64.dll", new[] { "alice", "Desktop" }, new[] { "iat-slots=14" }),
            ("loaded E:\\Other Folder\\a b\\file.dll ok", new[] { "Other Folder" }, new[] { "ok" }),
            ("connect to 10.0.0.7:27015 and [2001:db8::1]:80 and ::1", new[] { "10.0.0.7", "2001:db8", "::1" }, new[] { "connect to" }),
            ("GET https://user:pw@api.example.com/v1/x?token=abcdef#frag", new[] { "user:pw", "api.example.com", "abcdef", "frag" }, new[] { "/v1/x" }),
            ("Authorization: Bearer abc.def-ghi_jkl123", new[] { "abc.def-ghi_jkl123" }, new[] { "Bearer" }),
            ("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcdefghij", new[] { "eyJhbGci" }, new string[0]),
            ("password=hunter2 apikey: ZZ99 cookie=\"a b c\"", new[] { "hunter2", "ZZ99", "a b c" }, new[] { "password=" }),
            ("machine MYPC-01 user alice", new[] { "MYPC-01", "alice" }, new string[0]),
            ("blob 0123456789abcdef0123456789abcdef0123456789abcdef", new[] { "0123456789abcdef0123456789abcdef" }, new string[0]),
            ("12.345 [7] GC SendMessage type=1234 size=77 at 12:30:45", new string[0], new[] { "type=1234", "size=77", "12:30:45", "12.345" }),
            ("\\\\fileserver\\share\\secret\\x.txt", new[] { "fileserver", "secret" }, new[] { "<path>" }),
            ("\"PersonaName\"\t\t\"Some Body\" \"AccountName\" \"loginname\" \"SteamID\" \"76561198012345678\"", new[] { "Some Body", "loginname", "76561198012345678" }, new[] { "\"PersonaName\"" }),
            ("ids 12345678901234567 and 1234567890123456789012 and 98765432109876543", new[] { "12345678901234567", "1234567890123456789012", "98765432109876543" }, new[] { "ids" }),
            ("account_id=4411223344 nick_name=Bob real_name: Jane Roe, username=jdoe; user: Al & accountid=77 steam_id=55", new[] { "4411223344", "Bob", "Jane Roe", "jdoe", "Al", "accountid=77", "steam_id=55" }, new[] { "account_id=***3344", "nick_name=" }),
            ("12.5 [3] session ok steamId=76561198012345678 persona=Mr Bob", new[] { "Mr Bob", "76561198012345678" }, new[] { "session ok steamId=***5678", "persona=" }),
            ("user experience improved; the account was created; user: ", new string[0], new[] { "user experience improved", "the account was created" }),
            ("persona=Some One server=http://10.1.2.3:27080/ logSuffix=x account=5551234 lang=english", new[] { "Some One", "10.1.2.3", "5551234" }, new[] { "logSuffix=x", "lang=english" }),
            ("memory dump: saved 20 KB, local only: C:\\Users\\alice\\AppData\\Roaming\\SKYNET\\client\\diagnostics\\dumps\\g\\hang.dmp", new[] { "alice", "AppData" }, new[] { "memory dump: saved 20 KB" }),
        };
        var ok = true;
        foreach (var c in v)
        {
            var o = rd.Redact(c.In);
            foreach (var l in c.Leaks) if (o.Contains(l)) { ok = false; Check(false, "redaction leaks `" + l + "` in: " + o); }
            foreach (var k in c.Keep) if (!o.Contains(k)) { ok = false; Check(false, "redaction lost `" + k + "` in: " + o); }
        }
        // hostile text: the game controls console.log. Every call and the whole of RedactLines must stay bounded.
        var sbig = new StringBuilder();
        var fuzz = new (string Name, string Text)[]
        {
            ("token x 400000", string.Concat(Enumerable.Repeat("token", 400000))),
            ("one 3 MB word", new string('a', 3_000_000)),
            ("key= x 200000", string.Concat(Enumerable.Repeat("key=", 200000))),
            ("persona= x 200000", string.Concat(Enumerable.Repeat("persona=", 200000))),
            ("colons", string.Concat(Enumerable.Repeat("a:b:c:", 300000))),
            ("drive paths", string.Concat(Enumerable.Repeat("C:\\a b\\", 300000))),
            ("digits", new string('7', 2_000_000)),
            ("dashes", string.Concat(Enumerable.Repeat("a-", 1_000_000))),
            ("urls", string.Concat(Enumerable.Repeat("http://", 300000))),
        };
        var worst = 0L; string worstName = "";
        foreach (var fz in fuzz)
        {
            var sw1 = Stopwatch.StartNew(); var outp = rd.Redact(fz.Text); sw1.Stop();
            if (sw1.ElapsedMilliseconds > worst) { worst = sw1.ElapsedMilliseconds; worstName = fz.Name; }
            if (outp.Length > DiagRedact.MaxLine + 100) { ok = false; Check(false, "redaction fuzz: " + fz.Name + " left " + outp.Length + " characters"); }
        }
        var many = Enumerable.Repeat(string.Concat(Enumerable.Repeat("token", 400)), 400).ToList();   // 400 lines of 2000 characters, the size of a bundle tail
        var sw2 = Stopwatch.StartNew(); rd.RedactLines(many); sw2.Stop();
        Check(worst < 1500 && sw2.ElapsedMilliseconds < 5000, "redaction fuzz: " + fuzz.Length + " hostile lines of up to 3 MB: slowest single line " + worst + " ms (" + worstName + "), 400 hostile lines " + sw2.ElapsedMilliseconds + " ms (bounds 1500 ms / 5000 ms)");
        if (ok) Check(true, "redaction: " + v.Length + " vectors (persona, instance id, account/SteamID, hosts, IPs, paths, machine/user, tokens) leak nothing and keep the diagnostic text");
    }

    private static void Tail()
    {
        var dir = Path.Combine(_work, "tail"); Directory.CreateDirectory(dir);
        var main = Path.Combine(dir, "steam_api.log"); var other = Path.Combine(dir, "steam_api.ds1.log");
        File.WriteAllText(main, "1.000 [1] old line from an earlier run\r\n");
        File.WriteAllText(other, "1.000 [1] another suffix\r\n");
        var t = new LogFamilyTail(dir, "");
        t.Snapshot();
        Check(t.Poll(out var g0).Count == 0 && !g0, "tail: lines of earlier runs are not read (start offset = length before the launch)");
        using (var fs = new FileStream(main, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            var b = Encoding.UTF8.GetBytes("2.000 [1] new one\r\n3.000 [1] partial");
            fs.Write(b, 0, b.Length);
        }
        var l1 = t.Poll(out var g1);
        Check(g1 && l1.Count == 1 && l1[0].Msg == "new one", "tail: only the new complete line is returned, the stamp is stripped");
        File.AppendAllText(main, " line\r\n");
        var l2 = t.Poll(out _);
        Check(l2.Count == 1 && l2[0].Msg == "partial line", "tail: a partial last line waits for its newline");
        File.WriteAllText(Path.Combine(dir, "steam_api.pid4312.log"), "0.100 [1] child line\r\n");
        var l3 = t.Poll(out _);
        Check(l3.Count == 1 && l3[0].Pid == 4312, "tail: a child log created after the launch is read from 0");
        Check(!l1.Concat(l2).Concat(l3).Any(x => x.File == "steam_api.ds1.log"), "tail: a log with another suffix is not part of the family");
        File.WriteAllText(main, "x\r\n");
        Check(t.Poll(out _).Count == 0, "tail: a file that became shorter is clamped, nothing is returned");
        File.AppendAllText(main, "9.000 [1] after shrink\r\n");
        var l4 = t.Poll(out _);
        Check(l4.Count == 1 && l4[0].Msg == "after shrink", "tail: reading goes on from the clamped offset");
        using (var wr = new FileStream(main, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            var b = Encoding.UTF8.GetBytes("10.000 [1] written while held\r\n"); wr.Write(b, 0, b.Length); wr.Flush();
            Check(t.Poll(out _).Count == 1, "tail: reading works while the writer holds its file");
        }
        var big = new StringBuilder(); for (var i = 0; i < 12000; i++) big.Append("5.000 [1] line number ").Append(i).Append(" padding padding padding padding padding\r\n");
        File.AppendAllText(main, big.ToString());
        var total = 0; var polls = 0; long before = t.BytesRead;
        while (true) { var c = t.Poll(out var gg); polls++; total += c.Count; if (!gg || polls > 20) break; }
        Check(total == 12000 && polls >= 3 && t.BytesRead - before <= (long)big.Length + 10, "tail: a " + big.Length / 1024 + " KiB burst is delivered whole over " + polls + " polls (256 KiB per file per poll)");
    }

    private static void Pe()
    {
        var pe = new byte[0x200]; pe[0] = 0x4D; pe[1] = 0x5A; BitConverter.GetBytes(0x80).CopyTo(pe, 0x3C);
        Encoding.ASCII.GetBytes("PE\0\0").CopyTo(pe, 0x80);
        BitConverter.GetBytes((ushort)0x8664).CopyTo(pe, 0x84); BitConverter.GetBytes((ushort)2).CopyTo(pe, 0x86); BitConverter.GetBytes((ushort)0xF0).CopyTo(pe, 0x94);
        var sec = 0x80 + 24 + 0xF0;
        Encoding.ASCII.GetBytes(".text").CopyTo(pe, sec); Encoding.ASCII.GetBytes(".bind").CopyTo(pe, sec + 40);
        var names = PeSections.Read(new MemoryStream(pe));
        Check(names != null && names.Count == 2 && names[1] == ".bind", "pe: a synthesized PE lists its section names");
        var f = Path.Combine(_work, "synth.exe"); File.WriteAllBytes(f, pe);
        Check(PeSections.HasBindSection(f), "pe: .bind is found");
        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe"); var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Check(PeSections.Read(cmd)?.Contains(".text") == true && !PeSections.HasBindSection(notepad) && !PeSections.HasBindSection(cmd), "pe: a system exe reads, no .bind");
        Check(PeSections.Read(Path.Combine(_work, "synth.exe.nope")) == null, "pe: a missing file is null, not an exception");
    }

    private static BundleInput Input(string run, string game, int tailKb)
    {
        var b = new BundleInput { RunId = run, GameId = game, GameName = "G", AppId = 1, ExeFile = "g.exe", Verdict = new VerdictResult { State = VerdictState.NoServer, Summary = "s" }, Worst = new VerdictResult { State = VerdictState.NoServer } };
        for (var i = 0; i < tailKb * 10; i++) b.HookLogTail.Add(new string('x', 100));
        return b;
    }

    private static void Bundles()
    {
        DiagBundles.RootOverride = Path.Combine(_work, "bundles");
        for (var i = 0; i < 7; i++) { DiagBundles.Write(Input("20260101-00000" + i + "-d-G", "gameA", 1)); Thread.Sleep(30); }
        DiagBundles.Write(Input("20260101-000100-d-H", "gameB", 1));
        var dirs = Directory.GetDirectories(DiagBundles.RootDir).Select(d => Path.GetFileName(d)).ToList();
        Check(dirs.Count(d => d.EndsWith("-d-G")) == 5 && dirs.Contains("20260101-000006-d-G") && !dirs.Contains("20260101-000000-d-G"), "bundles: 7 written, the newest 5 of the game remain");
        Check(dirs.Contains("20260101-000100-d-H"), "bundles: another game's bundle is untouched");
        DiagBundles.Write(Input("20260101-000200-d-G", "gameA", 600));
        var big = new FileInfo(Path.Combine(DiagBundles.RootDir, "20260101-000200-d-G", "steam_api.tail.log")).Length;
        Check(big <= DiagBundles.HookTailCap, "bundles: a 600 KB tail is cut to the 128 KiB cap (" + big + ")");
        DiagBundles.TotalCap = 200 * 1024;
        try
        {
            for (var i = 0; i < 4; i++) { DiagBundles.Write(Input("20260102-00000" + i + "-d-" + i, "game" + i, 150)); Thread.Sleep(30); }
            long total = 0; foreach (var d in Directory.GetDirectories(DiagBundles.RootDir)) foreach (var f in Directory.GetFiles(d)) total += new FileInfo(f).Length;
            Check(total <= 200 * 1024 + 150 * 1024 && Directory.Exists(Path.Combine(DiagBundles.RootDir, "20260102-000003-d-3")), "bundles: the total cap drops the oldest bundles and keeps the one just written (" + total / 1024 + " KiB)");
        }
        finally { DiagBundles.TotalCap = DiagBundles.MaxTotalBytes; }
        var verdict = File.ReadAllText(Path.Combine(DiagBundles.RootDir, "20260102-000003-d-3", "verdict.json"));
        Check(verdict.Length <= DiagBundles.VerdictCap && verdict.Contains("hypothesis"), "bundles: verdict.json states it is a hypothesis");
        Check(DiagBundles.NewestFor("game3") != null && DiagBundles.NewestFor("nobody") == null, "bundles: the newest folder of a game is found");
        DiagBundles.DeleteFor("game3");
        Check(DiagBundles.NewestFor("game3") == null, "bundles: removing a game removes its bundles");
        DumpIds();
        DiagBundles.RootOverride = Path.Combine(_work, "diagnostics");
    }

    /// <summary>The dump folder id rule: only a plain folder name inside dumps passes; a rejected id writes nothing and deletes nothing, and a valid id removes only its own dump.</summary>
    private static void DumpIds()
    {
        var root = DiagBundles.RootDir;
        var victim = Path.Combine(_work, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "keep");
        var otherDump = Path.Combine(root, DiagBundles.DumpFolder, "abc");
        Directory.CreateDirectory(otherDump);
        File.WriteAllText(Path.Combine(otherDump, "hang.dmp"), "other");
        var bad = new[] { "", ".", "..", @"..\..\victim", @"..\victim", victim, "a\\b", "a/b", "x:y", "abc.", "abc ", "abc..", new string('z', 300) };
        foreach (var id in bad)
        {
            var shown = id.Length > 40 ? id.Substring(0, 12) + "...(" + id.Length + ")" : id;
            Check(DiagDump.FolderFor(id) == null && DiagDump.PathFor(id) == null, "dump id: '" + shown + "' is rejected");
            DiagDump.DeleteFor(id);
            DiagBundles.DeleteFor(id);
            Check(DiagDump.Write(0, id).Contains("invalid game id"), "dump id: '" + shown + "' writes nothing");
        }
        Check(Directory.Exists(victim) && File.ReadAllText(Path.Combine(victim, "keep.txt")) == "keep" && File.Exists(Path.Combine(otherDump, "hang.dmp")) && Directory.Exists(Path.Combine(root, DiagBundles.DumpFolder)),
            "dump id: nothing outside this game's own folder was deleted by a rejected id");
        var folder = DiagDump.FolderFor("game-A_1");
        Check(folder != null && string.Equals(Path.GetDirectoryName(folder), Path.GetFullPath(Path.Combine(root, DiagBundles.DumpFolder)), StringComparison.OrdinalIgnoreCase) && DiagDump.PathFor("game-A_1") == Path.Combine(folder!, "hang.dmp"), "dump id: a plain id maps to its own folder in dumps");
        Directory.CreateDirectory(folder!);
        File.WriteAllText(Path.Combine(folder!, "hang.dmp"), "mine");
        DiagBundles.DeleteFor("game-A_1");
        Check(!Directory.Exists(folder!) && File.Exists(Path.Combine(otherDump, "hang.dmp")), "dump id: a valid id removes only its own dump");
        Directory.Delete(victim, true);
    }

    private static void Config()
    {
        var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
        var old = "{\"games\":[{\"id\":\"a\",\"name\":\"Old\",\"ini\":{\"language\":\"english\",\"serverUrl\":\"http://x/\",\"useActiveWebUser\":true}}]}";
        var cfg = JsonSerializer.Deserialize<AppConfig>(old, opts)!;
        Check(cfg.Games.Count == 1 && !cfg.Games[0].Ini.DiagnoseProblems, "config: an old config.json without the property reads false");
        Check(!new GameIniSettings().DiagnoseProblems, "config: the default is false");
        cfg.Games[0].Ini.DiagnoseProblems = true;
        var json = JsonSerializer.Serialize(cfg, opts);
        Check(json.Contains("\"diagnoseProblems\": true") && JsonSerializer.Deserialize<AppConfig>(json, opts)!.Games[0].Ini.DiagnoseProblems, "config: true persists under Games[].Ini and reads back");
        var g = new GameEntry();
        Check(!GameLauncher.DiagnosisEnabled(g, new LaunchOptions()), "toggle: off by default");
        g.Ini.DiagnoseProblems = true;
        Check(GameLauncher.DiagnosisEnabled(g, new LaunchOptions()), "toggle: on when the setting is on");
        Check(!GameLauncher.DiagnosisEnabled(g, new LaunchOptions { Diagnose = false }), "toggle: --diagnose off overrides the setting");
        g.Ini.DiagnoseProblems = false;
        Check(GameLauncher.DiagnosisEnabled(g, new LaunchOptions { Diagnose = true }), "toggle: --diagnose on overrides the setting");
        g.Ini.DiagnoseProblems = true;
        Check(!GameLauncher.DiagnosisEnabled(g, new LaunchOptions { NoObserve = true }), "toggle: a headless pid-file launch is never observed");
    }

    // ------------------------------------------------------------------ real runs of the fixture

    private sealed class Outcome
    {
        public List<string> States = new();
        public RunReport? Report;
        public string Dir = "", Ini = "";
        public int ThreadsBefore, ThreadsAfter;
        public int Pid;
    }

    /// <summary>
    /// Starts the fixture through GameLauncher.Launch (ObserveOnly). Waits until <paramref name="waitFor"/> was seen as a state, or the run finished; then ends the process (by PID, the one launched here) and waits for the report.
    /// </summary>
    private static Outcome Run(string name, string mode, double scale, bool diagnose, double seconds, string? waitFor, int timeoutMs = 25000, Action<string>? exePatch = null, Action<Outcome>? during = null, string? gameId = null, bool dump = false, string? serverUrl = null)
    {
        var o = new Outcome { Dir = Path.Combine(_work, name) };
        Directory.CreateDirectory(o.Dir);
        var exe = Path.Combine(o.Dir, "fixture.exe");
        File.Copy(_fixture, exe, true);
        var cfgSrc = _fixture + ".config"; if (File.Exists(cfgSrc)) File.Copy(cfgSrc, exe + ".config", true);
        exePatch?.Invoke(exe);
        var game = new GameEntry { Name = "Fixture " + name, AppId = 1, ExecutablePath = exe, LaunchArguments = mode + " " + seconds.ToString(CultureInfo.InvariantCulture) };
        game.Ini.DiagnoseProblems = diagnose; game.Ini.DiagnoseDump = dump; if (gameId != null) game.Id = gameId;
        game.Ini.ServerUrl = serverUrl ?? "http://127.0.0.1:9/";
        var launcher = new GameLauncher();
        var done = new ManualResetEventSlim();
        launcher.DiagStatusChanged += (_, v) => { lock (o.States) o.States.Add(v.State); };
        launcher.DiagFinished += r => { o.Report = r; done.Set(); };
        o.ThreadsBefore = Process.GetCurrentProcess().Threads.Count;
        var res = launcher.Launch(game, new AppConfig(), null, null, new LaunchOptions { ObserveOnly = true, DiagThresholds = DiagThresholds.Default.Scaled(scale) });
        if (!res.Success) { Check(false, name + ": launch failed: " + res.Error); return o; }
        o.Pid = res.Process!.Id;
        o.Ini = File.Exists(IniWriter.IniPath(game)) ? File.ReadAllText(IniWriter.IniPath(game)) : "";
        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.ElapsedMilliseconds < timeoutMs && !done.IsSet)
            {
                if (waitFor != null) { lock (o.States) if (o.States.Contains(waitFor)) break; }
                else if (!diagnose && res.Process!.HasExited) break;
                Thread.Sleep(50);
            }
            if (!diagnose) o.ThreadsAfter = Process.GetCurrentProcess().Threads.Count;
            during?.Invoke(o);
        }
        finally { try { if (!res.Process!.HasExited) res.Process.Kill(); } catch { } }
        if (diagnose) done.Wait(Math.Max(3000, timeoutMs / 3));
        return o;
    }

    private static bool Saw(Outcome o, string state) { lock (o.States) return o.States.Contains(state); }
    private static string Seen(Outcome o) { lock (o.States) return string.Join(">", o.States); }

    private static void Scenarios()
    {
        var o = Run("ok", "ok", 0.2, true, 5, null);
        Check(o.Report != null && o.Report.Verdict.State == VerdictState.Ok, "run ok: a healthy scripted run ends ok (states " + Seen(o) + ")");
        Check(o.Report != null && o.Report.BundleDir == null && DiagBundles.NewestFor(o.Report.Game.Id) == null, "run ok: no bundle is written for a healthy run");

        o = Run("early", "exit-early", 0.2, true, 0, null);
        Check(o.Report?.Verdict.State == VerdictState.ExitedEarly, "run exit-early: " + (o.Report?.Verdict.Summary ?? "no report") + " (states " + Seen(o) + ")");
        Check(o.Report?.BundleDir != null && File.Exists(Path.Combine(o.Report.BundleDir, "verdict.json")) && File.Exists(Path.Combine(o.Report.BundleDir, "run.json")), "run exit-early: the bundle has verdict.json and run.json");

        o = Run("crash", "crash", 0.2, true, 0, null);
        Check(o.Report?.Verdict.State == VerdictState.Crashed && o.Report.Verdict.Evidence.Any(e => e.Contains("C0000005")), "run crash: exit code 0xC0000005 gives crashed with the code as evidence");

        o = Run("fatal", "fatal", 0.2, true, 0, null);
        Check(o.Report?.Verdict.State == VerdictState.Crashed, "run fatal: SHIM-FATAL and exit 1 give crashed");

        o = Run("boot", "bootstrapper", 0.2, true, 5, null);
        Check(o.Report != null && !Saw(o, VerdictState.ExitedEarly) && o.Report.Verdict.State == VerdictState.Ok, "run bootstrapper: root ends in 0.5 s, the child lives: never exited-early (states " + Seen(o) + ")");

        o = Run("nogc200", "nogc200", 0.1, true, 30, VerdictState.NoGc);
        Check(Saw(o, VerdictState.NoGc), "run nogc200: GC SendMessage + exchange status=200 + no Retrieve gives no-gc (states " + Seen(o) + ")");
        var bundle = o.Report?.BundleDir;
        Check(bundle != null && File.ReadAllText(Path.Combine(bundle, "steam_api.tail.log")).Contains("GC exchange msg=5 status=200"), "run nogc200: the bundle holds the GC lines");

        o = Run("nogc0", "nogc-status0", 0.1, true, 30, VerdictState.NoServer);
        Check(Saw(o, VerdictState.NoServer) && !Saw(o, VerdictState.NoGc), "run nogc-status0: failed GC exchanges give no-server, not no-gc (states " + Seen(o) + ")");

        o = Run("noserver", "noserver", 0.1, true, 30, VerdictState.NoServer);
        Check(Saw(o, VerdictState.NoServer), "run noserver: three HTTP failed lines give no-server (states " + Seen(o) + ")");
        bundle = o.Report?.BundleDir;
        if (bundle != null)
        {
            var tail = File.ReadAllText(Path.Combine(bundle, "steam_api.tail.log"));
            var leaks = new[] { "Secret Person", "abc123SECRET", "192.168.1.50", "Someone", "C:\\Other" }.Where(x => tail.Contains(x)).ToList();
            Check(leaks.Count == 0 && tail.Contains("hook up"), "run noserver: the bundle's log tail is redacted (leaks: " + string.Join(",", leaks) + ")");
            Check(File.ReadAllText(Path.Combine(bundle, "run.json")).Contains("\"exe\": \"fixture.exe\"") && File.Exists(Path.Combine(bundle, "server.txt")), "run noserver: run.json and server.txt exist");
        }
        else Check(false, "run noserver: no bundle");

        o = Run("ugc", "ugc", 0.1, true, 30, VerdictState.UgcFailure);
        Check(Saw(o, VerdictState.UgcFailure), "run ugc: three workshop 500s give ugc-failure (states " + Seen(o) + ")");

        o = Run("hookdead", "hookdead", 0.1, true, 30, VerdictState.HookSilent);
        Check(Saw(o, VerdictState.HookSilent), "run hookdead: a hits file that stops being rewritten gives hook-silent (states " + Seen(o) + ")");

        o = Run("idle", "idle", 0.05, true, 40, VerdictState.Stalled);
        Check(Saw(o, VerdictState.Stalled), "run idle: a silent log at idle CPU gives stalled (states " + Seen(o) + ")");

        o = Run("busy", "busy", 0.05, true, 8, null);
        Check(!Saw(o, VerdictState.Stalled), "run busy: a silent log with a busy CPU is not stalled (states " + Seen(o) + ")");

        o = Run("protected", "exit-early", 0.2, true, 0, null, 25000, exe =>
        {
            var b = File.ReadAllBytes(exe); var pe = BitConverter.ToInt32(b, 0x3C); var sec = pe + 24 + BitConverter.ToUInt16(b, pe + 20);
            Encoding.ASCII.GetBytes(".bind\0\0\0").CopyTo(b, sec); File.WriteAllBytes(exe, b);
        });
        Check(o.Report?.Verdict.State == VerdictState.UnsupportedProtectedExe && !o.Report.Verdict.Summary.Contains("paid"), "run protected: a copy with a .bind section that closes at once gives the neutral unsupported-protected-exe");
    }

    private static void OffProof()
    {
        // a fake server that counts every request; the fixture games are told to use it (ServerUrl), so a request could only come from the diagnosis
        var port = FreePort(); var hits = 0;
        var url = "http://127.0.0.1:" + port + "/";
        var l = new HttpListener(); l.Prefixes.Add(url); l.Start();
        var th = new Thread(() => { try { while (true) { var c = l.GetContext(); Interlocked.Increment(ref hits); c.Response.StatusCode = 200; c.Response.Close(); } } catch { } }) { IsBackground = true };
        th.Start();
        var created0 = RunObserver.Created; var timers0 = RunObserver.TimersCreated; var tails0 = LogFamilyTail.Created; var reads0 = LogFamilyTail.TotalBytesRead; var lists0 = LogFamilyTail.TotalListings; var opens0 = LogFamilyTail.TotalOpens;
        var rootBefore = Directory.Exists(DiagBundles.RootDir);
        var deltas = new List<int>();
        Outcome off = null!;
        for (var i = 0; i < 3; i++) { off = Run("off" + i, "ok", 0.2, false, 3, null, 15000, serverUrl: url); deltas.Add(off.ThreadsAfter - off.ThreadsBefore); }
        Check(RunObserver.Created == created0 && RunObserver.TimersCreated == timers0 && RunObserver.Instances == 0, "OFF: no observer object and no timer were created (3 launches)");
        Check(LogFamilyTail.Created == tails0 && LogFamilyTail.TotalBytesRead == reads0 && LogFamilyTail.TotalListings == lists0 && LogFamilyTail.TotalOpens == opens0, "OFF: no log tail object, no file opened or read, no directory listing");
        Check(off.Report == null && off.States.Count == 0, "OFF: no verdict and no status event");
        Check(Directory.Exists(DiagBundles.RootDir) == rootBefore, "OFF: no diagnostics folder was created");
        Thread.Sleep(300);
        Check(Volatile.Read(ref hits) == 0, "OFF: 0 requests reached the fake server the game is configured with (" + hits + ")");
        Check(!off.Ini.Contains("Diagnos") && off.Ini.Contains("ServerUrl = " + url), "OFF: the steam_api.ini names the fake server and has no diagnostics section or key");
        // threads: the launch itself (Process.Start, the exit wait) adds a few managed pool threads whatever the setting; the bound is the largest of three OFF launches, not a free pass
        Check(deltas.Max() <= 4, "OFF: launcher thread count rises by " + string.Join("/", deltas) + " around a launch (Process.Start only; the real comparison is the A/B run against the previous build)");
        // positive control: the same fake server DOES get a request when a problem report is written with the setting ON (server.txt), so the zero above can be seen
        var on = Run("on", "noserver", 0.1, true, 30, VerdictState.NoServer, 25000, serverUrl: url);
        Check(!on.Ini.Contains("Diagnos"), "ON: the steam_api.ini gets no diagnostics key either (the hook is told nothing)");
        Check(RunObserver.Created == created0 + 1 && RunObserver.Instances == 0 && Volatile.Read(ref hits) >= 1, "ON (positive control): one observer was created, is gone after the run, and the problem report's reachability note reached the fake server (" + hits + " request)");
        // cost bound by work counters, not wall time: a quiet ON run
        var ok = Run("cost", "ok", 0.2, true, 6, null, 20000, serverUrl: url);
        var r = ok.Report;
        var avg = r != null && r.SteadyTicks > 0 ? r.SteadyCycles / r.SteadyTicks : -1;
        Check(r != null && r.SteadyTicks >= 10 && avg >= 0 && avg < 60_000_000, "ON cost: " + (r?.Ticks ?? 0) + " ticks, " + (avg / 1_000_000) + " M thread cycles per steady tick (bound 60 M, about 20 ms) on a quiet run");
        Check(LogFamilyTail.TotalOpens - opens0 <= 12, "ON cost: log files opened " + (LogFamilyTail.TotalOpens - opens0) + " times in all ON runs (a handle is kept between polls)");
        try { l.Stop(); } catch { }
    }

    private static int FreePort() { var t = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); t.Start(); var p = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop(); return p; }

    /// <summary>Step 2 adds its checks in DiagSelfCheck.Windows.cs.</summary>
    private static partial void Extra();
}
