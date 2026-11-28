using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using EasyHook;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// Injected into dota2.exe started WITHOUT any emulator DLL. Waits for the original steam_api64.dll, memory-patches its
/// exports (Hooks) and records measurable per-stage evidence to stages.json / steam_api[.suffix].hits.tsv / friends_calls.jsonl / steam_api[.suffix].log.
/// </summary>
public sealed class HookEntryPoint : IEntryPoint
{
    private readonly string _dir;
    private readonly int _stage1Secs;
    private readonly bool _s3test;
    private string _hitsFile = "steam_api.hits.tsv"; private string _stopFile = "STOP"; private string _stagesFile = "stages.json";
    private readonly long _t0 = Stopwatch.GetTimestamp();

    // Pass-through arguments (all primitives, set by the launcher (HookInjector)): empty string = "not given, use the ini / environment".
    //   iniPath: steam_api.ini to read (default <game exe dir>\SKYNET\steam_api.ini); server/account/persona/instance: explicit overrides of the ini values;
    //   role: client|dedicated (empty = env SKYNET_PROCESS_ROLE, then -dedicated on the command line); logSuffix: steam_api.<suffix>.log (empty = env SKYNET_LOG_SUFFIX).
    public HookEntryPoint(RemoteHooking.IContext ctx, string outDir, string specDir, string iniPath, string server, string account, string persona, string instance, int maxStage, int stage1Secs, int stage3Test, string role, string logSuffix)
    {
        _dir = outDir; _stage1Secs = stage1Secs; _s3test = stage3Test != 0;
    }

    public void Run(RemoteHooking.IContext ctx, string outDir, string specDir, string iniPath, string server, string account, string persona, string instance, int maxStage, int stage1Secs, int stage3Test, string role, string logSuffix)
    {
        try
        {
            var exeDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName)!;
            var cfg = HookConfig.Resolve(string.IsNullOrWhiteSpace(iniPath) ? HookConfig.DefaultIniPath(exeDir) : iniPath, server ?? "", account ?? "", persona ?? "", instance ?? "", role ?? "", logSuffix ?? "", Environment.CommandLine);
            _hitsFile = cfg.HitsFileName; _stopFile = cfg.StopFileName; _stagesFile = cfg.StagesFileName;
            Log.Open(outDir, cfg.LogFileName);
            Srv.C = new Cfg { Server = cfg.ServerUrl, AccountId = cfg.AccountId, Persona = cfg.PersonaName, Instance = cfg.ClientInstanceId, MaxStage = maxStage, Stage1Secs = stage1Secs,
                AppId = cfg.AppId, ReportedAppId = cfg.ReportedAppId, Language = cfg.Language, Role = cfg.Role, UseActiveWebUser = cfg.UseActiveWebUser };
            Factory.SpecDir = specDir ?? ""; Factory.Stage = maxStage;
            Diag.HookExit();
            Log.W("payload up in pid " + Process.GetCurrentProcess().Id + " maxStage=" + maxStage + " server=" + cfg.ServerUrl + " account=" + cfg.AccountId);
            Log.W("config: " + cfg);
            Log.W("env: " + string.Join(" ", new[] { "SKYNET_PROCESS_ROLE", "SKYNET_LOG_SUFFIX", "SKYNET_DEDICATED_LOBBY_ID", "SKYNET_DEDICATED_PORT" }.Select(k => k + "=" + (Environment.GetEnvironmentVariable(k) ?? "(unset)"))) + " passThru role='" + (role ?? "") + "' logSuffix='" + (logSuffix ?? "") + "' cmdline=" + Environment.CommandLine);
            Log.W("specs: " + SpecStore.Names().Count + " available, override folder " + (string.IsNullOrEmpty(Factory.SpecDir) ? "(none)" : Factory.SpecDir) + (Environment.GetEnvironmentVariable("SKYNET_HOOK_SPECS") is { Length: > 0 } sd ? " env SKYNET_HOOK_SPECS=" + sd : ""));
            // The game calls SteamAPI_Init microseconds after it loads steam_api64.dll, so polling for the module is a lost race
            // (measured: "SteamAPI_Init failed" at +0.01 s of the game log). Load the SAME file ourselves while the process is
            // still suspended and patch it before the main thread runs; the game's later LoadLibrary reuses this module.
            IntPtr pre = IntPtr.Zero;
            try
            {
                pre = N.LoadLibrary(Path.Combine(exeDir, "steam_api64.dll"));
                Log.W("pre-wake LoadLibrary(steam_api64.dll) = 0x" + ((long)pre).ToString("X"));
                if (pre != IntPtr.Zero) { var n0 = Hooks.Install(pre); foreach (var r in Hooks.Report) Log.W("hook: " + r); Log.W("pre-wake hooks installed: " + n0 + "/" + Hooks.Report.Count); _preInstalled = true; }
            }
            catch (Exception ex) { Log.W("pre-wake patch failed: " + ex.Message); }
            SignalReady();
            Main(maxStage);
        }
        catch (Exception ex) { Log.W("PAYLOAD FATAL " + ex); SignalReady(); }
    }

    /// <summary>Lets the process run: a hidden start (launcher with SKYNET_SHOW_WINDOW=false) created it suspended and waits for the named event; CreateAndInject children are woken by EasyHook.</summary>
    private static void SignalReady()
    {
        try
        {
            if (System.Threading.EventWaitHandle.TryOpenExisting(@"Local\SKYNET_HOOK_READY_" + Process.GetCurrentProcess().Id, out var ev)) { ev.Set(); ev.Dispose(); Log.W("hidden start: ready event signalled (patched before resume)"); StartWindowHider(); return; }
        }
        catch (Exception ex) { Log.W("ready event: " + ex.Message); }
        try { RemoteHooking.WakeUpProcess(); } catch { }
    }

    // The game shows its own console window explicitly (measured: STARTF_USESHOWWINDOW/SW_HIDE and CREATE_NO_WINDOW leave it visible),
    // so in a hidden start (ShowWindow=false) every visible top-level window of this process is hidden again, polled for the process lifetime.
    private static void StartWindowHider()
    {
        var t = new System.Threading.Thread(() =>
        {
            var pid = (uint)Process.GetCurrentProcess().Id; var first = 0L; var hidden = 0;
            var t0 = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    WinApi.EnumWindows((h, l) =>
                    {
                        WinApi.GetWindowThreadProcessId(h, out var p);
                        if (p == pid && WinApi.IsWindowVisible(h)) { WinApi.ShowWindow(h, 0); hidden++; if (first == 0) { first = t0.ElapsedMilliseconds; Log.W("hidden start: hid first window at +" + first + " ms after resume"); } }
                        return true;
                    }, IntPtr.Zero);
                }
                catch { }
                Thread.Sleep(15);
            }
        }) { IsBackground = true, Name = "skynet-hide-windows" };
        t.Start();
    }

    private static class WinApi
    {
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    }

    private bool _preInstalled;
    private string Stop => Path.Combine(_dir, _stopFile);

    private void Main(int maxStage)
    {
        IntPtr mod;
        var sw = Stopwatch.StartNew();
        while ((mod = N.GetModuleHandle("steam_api64.dll")) == IntPtr.Zero)
        {
            if (sw.Elapsed.TotalSeconds > 180 || File.Exists(Stop)) { Log.W("steam_api64.dll never loaded"); return; }
            Thread.Sleep(1);
        }
        var path = new StringBuilder(260);
        try { foreach (ProcessModule m in Process.GetCurrentProcess().Modules) if (string.Equals(m.ModuleName, "steam_api64.dll", StringComparison.OrdinalIgnoreCase)) path.Append(m.FileName + " " + FileVersionInfo.GetVersionInfo(m.FileName).FileVersion); } catch { }
        Log.W("steam_api64.dll loaded after " + sw.ElapsedMilliseconds + " ms: " + path + " base=0x" + ((long)mod).ToString("X"));
        var steamclient = N.GetModuleHandle("steamclient64.dll") != IntPtr.Zero;
        if (!_preInstalled)
        {
            var n = Hooks.Install(mod);
            foreach (var r in Hooks.Report) Log.W("hook: " + r);
            Log.W("LATE hooks installed (after game load): " + n + "/" + Hooks.Report.Count);
        }
        Log.W("steamclient64.dll loaded in process: " + steamclient);

        var nextWrite = 0L; var selfDone = false; long s3At = 0; ulong s3Id = 0; var s3Tick = 0; var s3Done = false;
        var lastFriendCall = 0L;
        while (!File.Exists(Stop))
        {
            Thread.Sleep(250);
            var now = Environment.TickCount;
            // Stage 2 self-check: the same calls the game makes, through OUR vtable and through the ORIGINAL flat export.
            if (!selfDone && maxStage >= 2 && Srv.HasSession && Social.Refreshes > 0 && Factory.All.Any(o => o.Spec.StartsWith("SteamFriends")))
            {
                selfDone = true;
                try { SelfCheck(); } catch (Exception ex) { _selfCheck = "exception: " + ex.Message; Log.W("selfcheck " + ex); }
            }
            // Stage 3 test: once Dota registered PersonaStateChange (304) and friends are loaded, inject one for a known id and watch for re-queries.
            if (!s3Done && maxStage >= 3 && _s3test && s3At == 0 && Hub.HasRegistration(304) && Srv.HasSession && Social.Refreshes > 0) s3At = now + 8000;
            if (!s3Done && s3At != 0 && now > s3At)
            {
                s3Done = true;
                s3Id = Social.Friends.Count > 0 ? Social.Friends[0].Id : Srv.SelfId;
                s3Tick = Environment.TickCount;
                Social.LastQueryTick.TryRemove(s3Id, out _);
                Hub.Post(304, Hub.Persona(s3Id, 0x03));
                Log.W("STAGE3 test: injected PersonaStateChange id=" + s3Id + " flags=0x3");
                _s3 = "injected id=" + s3Id;
            }
            if (s3Done && _s3Follow == null && Social.LastQueryTick.TryGetValue(s3Id, out var q) && q - s3Tick >= 0)
            {
                _s3Follow = "game re-queried id=" + s3Id + " " + (q - s3Tick) + " ms after injection";
                Log.W("STAGE3 " + _s3Follow);
            }
            if (now - nextWrite > 2000 || nextWrite == 0) { nextWrite = now; WriteState(maxStage); NewModules(); }
        }
        WriteState(maxStage);
        Log.W("STOP file seen; payload ends");
    }

    private readonly HashSet<string> _mods = new HashSet<string>();
    private void NewModules()
    {
        try
        {
            var fresh = new List<string>();
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules) if (_mods.Add(m.ModuleName.ToLowerInvariant())) fresh.Add(m.ModuleName);
            if (fresh.Count > 0 && _mods.Count > fresh.Count) Log.W("new modules: " + string.Join(" ", fresh));
        }
        catch { }
    }

    private string _selfCheck = "not run", _s3 = "not run", _s3Follow = null!;

    /// <summary>Calls our ISteamFriends017 vtable like the game would (this, hidden CSteamID pointer, ...) and the original flat export; compares with the server snapshot.</summary>
    private void SelfCheck()
    {
        var obj = Factory.All.First(o => o.Spec.StartsWith("SteamFriends"));
        D4 Slot(string name)
        {
            var s = obj.Slots.First(x => x != null && x.Row.Name == name);
            return Marshal.GetDelegateForFunctionPointer<D4>(Stubs.JumpTo(Marshal.ReadIntPtr(obj.Vtable, s.Row.Index * 8)));
        }
        var count = Slot("GetFriendCount"); var byIdx = Slot("GetFriendByIndex"); var rel = Slot("GetFriendRelationship");
        var name2 = Slot("GetFriendPersonaName"); var state = Slot("GetFriendPersonaState");
        var flat = N.GetProcAddress(N.GetModuleHandle("steam_api64.dll"), "SteamAPI_ISteamFriends_GetFriendCount");
        var flatD = flat == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<FlatCount>(flat);
        var bad = 0; var checks = 0; var sb = new StringBuilder();
        var hidden = Marshal.AllocHGlobal(8);
        foreach (var flags in new[] { 0x4, 0x6, 0xFFFF })
        {
            var expect = Social.Matching(flags);
            var got = (int)count((long)obj.Ptr, flags, 0, 0); checks++;
            if (got != expect.Count) { bad++; sb.Append("count(0x" + flags.ToString("X") + ") " + got + "!=" + expect.Count + "; "); }
            if (flatD != null) { var fl = flatD(obj.Ptr, flags); checks++; if (fl != expect.Count) { bad++; sb.Append("flat count " + fl + "!=" + expect.Count + "; "); } }
            for (var i = 0; i < expect.Count && i < 25; i++)
            {
                byIdx((long)obj.Ptr, (long)hidden, i, flags); checks++;
                var id = (ulong)Marshal.ReadInt64(hidden);
                if (id != expect[i].Id) { bad++; sb.Append("byIndex " + i + "; "); continue; }
                var nm = Marshal.PtrToStringAnsi((IntPtr)name2((long)obj.Ptr, (long)id, 0, 0)); checks++;
                if (nm != expect[i].Name) { bad++; sb.Append("name " + id + " '" + nm + "'!='" + expect[i].Name + "'; "); }
                if ((int)rel((long)obj.Ptr, (long)id, 0, 0) != expect[i].Relationship) { bad++; sb.Append("rel " + id + "; "); }
                if ((int)state((long)obj.Ptr, (long)id, 0, 0) != expect[i].State) { bad++; sb.Append("state " + id + "; "); }
                checks += 2;
            }
        }
        _selfCheck = (bad == 0 ? "OK" : "MISMATCH") + " checks=" + checks + " bad=" + bad + " flatExport=" + (flatD != null ? "used" : "absent") + " " + sb;
        Log.W("STAGE2 selfcheck: " + _selfCheck);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FlatCount(IntPtr self, int flags);

    private void WriteState(int maxStage)
    {
        try
        {
            File.WriteAllText(Path.Combine(_dir, _hitsFile), Factory.HitsTsv());
            var up = Hooks.FirstInitTick == 0 ? 0 : (Environment.TickCount - Hooks.FirstInitTick) / 1000.0;
            var ifaces = Factory.Requested.ToList();
            var s1 = Hooks.InitCalls > 0 && Hooks.InitRet == 0 && ifaces.Count > 0 && up >= _stage1Secs;
            var s2pre = maxStage >= 2 && Srv.HasSession && Social.Refreshes > 0 && Social.FriendCalls > 0 && _selfCheck.StartsWith("OK");
            Hub.RegisteredById.TryGetValue(304, out var r304); Hub.Delivered.TryGetValue(304, out var d304);
            var s3 = maxStage >= 3 && r304 > 0 && d304 > 0 && _s3Follow != null && Hub.DeliveryFaults == 0;
            var s4 = maxStage >= 4 && GcBridge.Sent > 0 && GcBridge.Retrieved > 0 && GcBridge.RecvTypes.ContainsKey(4004);
            var sb = new StringBuilder("{\n");
            sb.Append(" \"updated\":" + Json.Str(DateTime.Now.ToString("s")) + ",\"maxStage\":" + maxStage + ",\n");
            sb.Append(" \"stage1\":{\"pass\":" + (s1 ? "true" : "false") + ",\"initCalls\":" + Hooks.InitCalls + ",\"initReturned\":" + Hooks.InitRet + ",\"contextInits\":" + Hooks.ContextInits +
                      ",\"secondsAliveSinceInit\":" + up.ToString("F1") + ",\"requiredSeconds\":" + _stage1Secs + ",\"interfacesHandedOut\":" + Json.Arr(ifaces) +
                      ",\"slotsHit\":" + Factory.All.Sum(o => o.Slots.Count(s => s != null && s.Hits > 0)) + ",\"overrideFaults\":" + Factory.Faults + "},\n");
            sb.Append(" \"stage2\":{\"pass_preconditions\":" + (s2pre ? "true" : "false") + ",\"session\":" + (Srv.HasSession ? "true" : "false") + ",\"selfId\":\"" + Srv.SelfId + "\",\"friendsLoaded\":" + Social.FriendTotal +
                      ",\"refreshes\":" + Social.Refreshes + ",\"gameFriendCalls\":" + Social.FriendCalls + ",\"vtableSelfCheck\":" + Json.Str(_selfCheck) + ",\"note\":\"equivalence vs emulator: run 'compare'\"},\n");
            sb.Append(" \"stage3\":{\"pass\":" + (s3 ? "true" : "false") + ",\"registered304\":" + r304 + ",\"delivered304\":" + d304 + ",\"posted\":" + Hub.PostedTotal + ",\"runCallbacksCalls\":" + Hub.RunCallbacksCalls +
                      ",\"deliveryFaults\":" + Hub.DeliveryFaults + ",\"injectedTest\":" + Json.Str(_s3) + ",\"followUp\":" + Json.Str(_s3Follow) + ",\"eventPolls\":" + EventLoop.Polls + ",\"eventsSeen\":" + EventLoop.EventsSeen + "},\n");
            sb.Append(" \"stage4\":{\"pass\":" + (s4 ? "true" : "false") + ",\"sent\":" + GcBridge.Sent + ",\"exchangeOk\":" + GcBridge.ExchangeOk + ",\"exchangeFail\":" + GcBridge.ExchangeFail + ",\"queued\":" + GcBridge.Queued + ",\"retrieved\":" + GcBridge.Retrieved +
                      ",\"sentTypes\":" + Json.Str(string.Join(",", GcBridge.SentTypes.OrderBy(k => k.Key).Select(k => k.Key + "x" + k.Value))) + ",\"recvTypes\":" + Json.Str(string.Join(",", GcBridge.RecvTypes.OrderBy(k => k.Key).Select(k => k.Key + "x" + k.Value))) + "},\n");
            sb.Append(" \"callbacksRegisteredById\":" + Json.Str(string.Join(",", Hub.RegisteredById.OrderBy(k => k.Key).Select(k => k.Key + "x" + k.Value))) + "\n}");
            File.WriteAllText(Path.Combine(_dir, _stagesFile), sb.ToString());
        }
        catch (Exception ex) { Log.W("WriteState: " + ex.Message); }
    }
}
