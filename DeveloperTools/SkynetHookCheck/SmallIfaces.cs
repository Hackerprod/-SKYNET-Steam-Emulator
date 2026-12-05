using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// `smallifaces`: the small interfaces (Controller, Timeline, Screenshots, Music, MusicRemote, Video, RemotePlay, HTMLSurface, AppList) and the interfaces that
/// stay default slots (ParentalSettings, TV, AppDisableUpdate), called through the native vtables (calli, like the game). Files go to a temp data dir.
/// </summary>
internal static unsafe class SmallIfaces
{
    private delegate long N8(IntPtr fn, long a, long b, long c, long d, long e, long f, long g, long h);
    private delegate long CF1(IntPtr fn, long a, float f);                // (this, float)
    private delegate long CF2(IntPtr fn, long a, long b, float f);        // (this, x, float)
    private delegate float CRet(IntPtr fn, long a);                       // float return
    private static readonly N8 Call8 = Plumbing.Calli<N8>(typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long));
    private static readonly CF1 CallF1 = Plumbing.Calli<CF1>(typeof(long), typeof(long), typeof(float));
    private static readonly CF2 CallF2 = Plumbing.Calli<CF2>(typeof(long), typeof(long), typeof(long), typeof(float));
    private static readonly CRet CallRet = Plumbing.Calli<CRet>(typeof(float), typeof(long));

    private static int _bad;
    private static void Check(bool ok, string what) { if (!ok) { _bad++; Console.WriteLine("smallifaces FAIL: " + what); } }

    private static IfaceObj Obj(string spec, bool gs = false) => Factory.ByPtr(Factory.Get(spec, gs))!;
    private static IntPtr Fn(IfaceObj o, string method) => Marshal.ReadIntPtr(o.Vtable, o.Slots.First(s => s != null && s.Row.Name == method).Row.Index * 8);
    private static long C(IfaceObj o, string method, params long[] a)
    {
        var x = new long[7]; a.CopyTo(x, 0);
        return Call8(Fn(o, method), (long)o.Ptr, x[0], x[1], x[2], x[3], x[4], x[5], x[6]);
    }
    private static long Cf(IfaceObj o, string method, float f) => CallF1(Fn(o, method), (long)o.Ptr, f);
    private static long Cf2(IfaceObj o, string method, long a, float f) => CallF2(Fn(o, method), (long)o.Ptr, a, f);
    private static long Bits(float f) => BitConverter.ToInt32(BitConverter.GetBytes(f), 0);
    private static long S(string s) => (long)Marshal.StringToHGlobalAnsi(s);

    private static void Drain() { while (Hub.TryDequeue(false, out _)) { } }
    private static Hub.Pending? Wait(int id, int ms = 3000)
    {
        var end = Environment.TickCount + ms;
        while (Environment.TickCount < end) { if (Hub.TryDequeue(false, out var p) && p.Id == id) return p; Thread.Sleep(5); }
        return null;
    }
    private static byte[]? Result(ulong call, int size, int id)
    {
        var p = Marshal.AllocHGlobal(size);
        try { if (!Hub.GetCallResult(call, p, size, id, out _)) return null; var b = new byte[size]; Marshal.Copy(p, b, 0, size); return b; }
        finally { Marshal.FreeHGlobal(p); }
    }

    /// <summary>The parsed JSON file a background writer produces (polled until the condition holds).</summary>
    private static object? JsonWhen(string file, Func<object?, bool> ok)
    {
        var end = Environment.TickCount + 4000; object? j = null;
        while (Environment.TickCount < end)
        {
            try { if (File.Exists(file)) { j = J.Parse(File.ReadAllText(file)); if (j != null && ok(j)) return j; } } catch (IOException) { }
            Thread.Sleep(20);
        }
        return null;
    }

    // ---- 1. binding table ----
    private static readonly (string Rx, string[] Bound, bool ClientOnly)[] Families =
    {
        (@"^(SteamController\d+|STEAMCONTROLLER_INTERFACE_VERSION)$", new[] { "Init", "Shutdown", "ShowBindingPanel", "GetDigitalActionData", "GetAnalogActionData", "GetMotionData", "GetControllerBindingRevision" }, false),
        (@"^STEAMTIMELINE_INTERFACE_V\d+$", new[] { "SetTimelineTooltip", "SetTimelineStateDescription", "ClearTimelineTooltip", "ClearTimelineStateDescription", "SetTimelineGameMode", "AddInstantaneousTimelineEvent", "AddRangeTimelineEvent", "StartRangeTimelineEvent", "UpdateRangeTimelineEvent", "EndRangeTimelineEvent", "AddTimelineEvent", "RemoveTimelineEvent", "DoesEventRecordingExist", "StartGamePhase", "EndGamePhase", "SetGamePhaseID", "DoesGamePhaseRecordingExist", "AddGamePhaseTag", "SetGamePhaseAttribute", "OpenOverlayToGamePhase", "OpenOverlayToTimelineEvent" }, true),
        (@"^STEAMSCREENSHOTS_INTERFACE_VERSION\d+$", new[] { "WriteScreenshot", "AddScreenshotToLibrary", "AddVRScreenshotToLibrary", "TriggerScreenshot", "HookScreenshots", "IsScreenshotsHooked", "SetLocation", "TagUser", "TagPublishedFile" }, true),
        (@"^STEAMHTMLSURFACE_INTERFACE_VERSION_\d+$", new[] { "Init", "Shutdown", "CreateBrowser", "RemoveBrowser", "LoadURL", "SetSize", "KeyDown", "KeyUp", "KeyChar", "MouseMove", "Find", "StopFind", "SetCookie", "SetPageScaleFactor", "SetBackgroundMode", "SetDPIScalingFactor", "AllowStartRequest", "JSDialogResponse", "FileLoadDialogResponse" }, true),
        (@"^STEAMMUSIC_INTERFACE_VERSION\d+$", new[] { "BIsEnabled", "BIsPlaying", "GetPlaybackStatus", "Play", "Pause", "PlayPrevious", "PlayNext", "SetVolume", "GetVolume" }, true),
        (@"^STEAMMUSICREMOTE_INTERFACE_VERSION\d+$", new[] { "RegisterSteamMusicRemote", "DeregisterSteamMusicRemote", "BIsCurrentMusicRemote", "BActivationSuccess", "SetDisplayName", "UpdateVolume", "SetQueueEntry", "PlaylistDidChange" }, false),
        (@"^STEAMVIDEO_INTERFACE_V\d+$", new[] { "IsBroadcasting", "GetOPFStringForApp" }, false),
        (@"^STEAMREMOTEPLAY_INTERFACE_VERSION\d+$", new[] { "BGetSessionClientResolution", "CreateMouseCursor" }, false),
        (@"^STEAMAPPLIST_INTERFACE_VERSION\d+$", new[] { "GetNumInstalledApps", "GetInstalledApps", "GetAppName", "GetAppInstallDir" }, false),
    };

    private static void Binding()
    {
        foreach (var (rx, bound, clientOnly) in Families)
        {
            var names = SpecStore.Names().Where(n => Regex.IsMatch(n, rx)).ToList();
            Check(names.Count > 0, "no spec matches " + rx);
            foreach (var n in names)
            {
                foreach (var s in Obj(n).Slots.Where(x => x != null))
                    if (bound.Contains(s.Row.Name)) Check(s.Impl != null, n + "." + s.Row.Name + " must be bound");
                if (clientOnly) Check(Obj(n, true).Slots.All(x => x == null || x.Impl == null), n + " (game-server object) must stay default: client-only call results");
            }
        }
        foreach (var n in SpecStore.Names().Where(n => Regex.IsMatch(n, @"^(STEAMPARENTALSETTINGS_INTERFACE_VERSION\d+|STEAMTV_INTERFACE_V\d+|SteamAppDisableUpdate\d+)$")))
            Check(Obj(n).Slots.All(x => x == null || x.Impl == null), n + " must stay default slots");
    }

    // ---- 2. controller ----
    private static void Controller()
    {
        var buf = Marshal.AllocHGlobal(64);
        void Fill() { for (var i = 0; i < 64; i++) Marshal.WriteByte(buf, i, 0xCC); }
        bool Zeros(int from, int to, byte rest) { for (var i = 0; i < 64; i++) if (Marshal.ReadByte(buf, i) != (i >= from && i < to ? 0 : rest)) return false; return true; }
        foreach (var spec in new[] { "SteamController008", "SteamController003", "STEAMCONTROLLER_INTERFACE_VERSION" })
        {
            var o = Obj(spec);
            Check(C(o, "Init", 0) == 1 && C(o, "Shutdown") == 1, spec + " Init/Shutdown");
            if (spec == "STEAMCONTROLLER_INTERFACE_VERSION") continue;
            Check(C(o, "ShowBindingPanel", 1) == 1, spec + " ShowBindingPanel");
            Fill(); Check(C(o, "GetAnalogActionData", (long)buf, 1, 2) == (long)buf && Zeros(0, 13, 0xCC), spec + " GetAnalogActionData zeroes 13 bytes and returns the pointer");
            Fill(); Check(C(o, "GetDigitalActionData", (long)buf, 1, 2) == 0 && Zeros(0, 0, 0xCC), spec + " GetDigitalActionData leaves a pointer that is not a caller local alone");
            var sp = stackalloc byte[16]; for (var i = 0; i < 16; i++) sp[i] = 0xCC;
            Check(C(o, "GetDigitalActionData", (long)sp, 1, 2) == (long)sp && sp[0] == 0 && sp[1] == 0 && sp[2] == 0xCC, spec + " GetDigitalActionData zeroes 2 bytes of a caller local");
            Check(C(o, "GetDigitalActionData", 0, 1, 2) == 0, spec + " GetDigitalActionData null pointer");
            if (spec == "SteamController003") { Check(C(o, "GetActionSetHandle", S("x")) == 0, "controller default GetActionSetHandle"); continue; }
            Fill(); Check(C(o, "GetMotionData", (long)buf, 1) == (long)buf && Zeros(0, 40, 0xCC), spec + " GetMotionData zeroes 40 bytes");
            Fill(); Check(C(o, "GetControllerBindingRevision", 1, (long)buf, (long)buf + 4) == 0 && Zeros(0, 8, 0xCC), spec + " GetControllerBindingRevision writes 0, 0 and returns false");
            Check(C(o, "GetConnectedControllers", 0) == 0, "controller default GetConnectedControllers");
        }
        var inp = Obj("SteamInput005");
        Fill(); Check(C(inp, "GetMotionData", (long)buf, 1) == (long)buf && Zeros(0, 40, 0xCC), "SteamInput005 GetMotionData zeroes 40 bytes");
    }

    // ---- 3. screenshots ----
    private static void Screenshots()
    {
        var o = Obj("STEAMSCREENSHOTS_INTERFACE_VERSION003"); Drain();
        var rgb = Marshal.AllocHGlobal(12); var px = new byte[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120 }; Marshal.Copy(px, 0, rgb, 12);
        Check(C(o, "WriteScreenshot", 0, 12, 2, 2) == 0 && C(o, "WriteScreenshot", (long)rgb, 0, 2, 2) == 0 && C(o, "WriteScreenshot", (long)rgb, 11, 2, 2) == 0 && C(o, "WriteScreenshot", (long)rgb, 12, 0, 2) == 0, "WriteScreenshot refuses null buffer / short buffer / empty size");
        var h = C(o, "WriteScreenshot", (long)rgb, 12, 2, 2);
        var ready = Wait(2301);
        Check(h == 1 && ready != null && ready.Data.Length == 8 && BitConverter.ToInt32(ready.Data, 0) == 1 && BitConverter.ToInt32(ready.Data, 4) == 1, "WriteScreenshot returns handle 1, then ScreenshotReady_t {1, OK}");
        var png = Path.Combine(N.DataDir, "Screenshots", "4242", "0000000001.png");
        Check(File.Exists(png), "the png exists");
        if (File.Exists(png))
            using (var bmp = new System.Drawing.Bitmap(png))
                Check(bmp.Width == 2 && bmp.Height == 2 && bmp.GetPixel(0, 0).R == 10 && bmp.GetPixel(0, 0).B == 30 && bmp.GetPixel(1, 1).R == 100, "the png decodes to 2x2 with the colours of the RGB data");
        Check(C(o, "AddScreenshotToLibrary", S("C:\\no\\such\\file.png"), 0, 2, 2) == 0, "AddScreenshotToLibrary of a missing file");
        var h2 = C(o, "AddScreenshotToLibrary", S(png), 0, 2, 2); var r2 = Wait(2301);
        Check(h2 == 2 && r2 != null && BitConverter.ToInt32(r2.Data, 0) == 2 && BitConverter.ToInt32(r2.Data, 4) == 1, "AddScreenshotToLibrary imports the file (handle 2, OK)");
        Check(C(o, "TagUser", 1, 0) == 0 && C(o, "TagUser", 1, 76561197960265730) == 1 && C(o, "TagUser", 99, 5) == 0 && C(o, "SetLocation", 99, S("x")) == 0 && C(o, "SetLocation", 1, S("Moon")) == 1 && C(o, "TagPublishedFile", 1, 7) == 1, "TagUser / SetLocation / TagPublishedFile");
        C(o, "HookScreenshots", 1); var hooked = C(o, "IsScreenshotsHooked"); C(o, "HookScreenshots", 0);
        Check(hooked == 1 && C(o, "IsScreenshotsHooked") == 0, "HookScreenshots / IsScreenshotsHooked");
        Drain(); C(o, "TriggerScreenshot"); var trig = Wait(2302);
        Check(trig != null && trig.Data.Length == 1, "TriggerScreenshot posts ScreenshotRequested_t (1 byte)");
        var idx = JsonWhen(Path.Combine(N.DataDir, "Screenshots", "4242", "screenshots.json"), j => j is System.Collections.IEnumerable e && e.Cast<object>().Count() == 2 && e.Cast<object>().Any(x => J.S(x, "Location") == "Moon" && J.L(x, "TaggedUsers").Count == 1));
        Check(idx != null, "the index file is written by the background writer with both records and the edits");
        Check(Obj("STEAMSCREENSHOTS_INTERFACE_VERSION001").Slots.Length == 6, "screenshots 001 has 6 slots");
    }

    // ---- 4. timeline ----
    private static void Timeline()
    {
        var dir = Path.Combine(N.DataDir, "Timeline", "4242");
        object? Json(Func<object?, bool> ok) { var end = Environment.TickCount + 4000; while (Environment.TickCount < end) { if (Directory.Exists(dir)) foreach (var f in Directory.GetFiles(dir, "*.json")) { try { var j = J.Parse(File.ReadAllText(f)); if (j != null && ok(j)) return j; } catch (IOException) { } } Thread.Sleep(20); } return null; }
        var o = Obj("STEAMTIMELINE_INTERFACE_V004"); Drain();
        Cf2(o, "SetTimelineTooltip", S("tip"), 2.5f);
        Check(Json(j => J.S(j, "Tooltip") == "tip" && Math.Abs(Convert.ToDouble(J.Get(j, "TooltipOffsetSeconds")) - 2.5) < 1e-6) != null, "SetTimelineTooltip stores text and the float offset (2.5)");
        Cf(o, "ClearTimelineTooltip", 1.5f);
        Check(Json(j => J.S(j, "Tooltip") == "" && Math.Abs(Convert.ToDouble(J.Get(j, "TooltipOffsetSeconds")) - 1.5) < 1e-6) != null, "ClearTimelineTooltip stores the float offset (1.5)");
        var e1 = C(o, "AddInstantaneousTimelineEvent", S("T"), S("D"), S("I"), 5, Bits(1f), 2);
        var e2 = C(o, "AddRangeTimelineEvent", S("T2"), S("D2"), S("I2"), 6, Bits(1f), Bits(4f), 1);
        var e3 = C(o, "StartRangeTimelineEvent", S("T3"), S("D3"), S("I3"), 7, Bits(1f), 1);
        C(o, "UpdateRangeTimelineEvent", e3, S("T3b"), 0, 0, 8, 1);
        Cf2(o, "EndRangeTimelineEvent", e3, 0.5f);
        C(o, "RemoveTimelineEvent", e1);
        Check(e1 == 1 && e2 == 2 && e3 == 3, "event handles count 1, 2, 3");
        var call = (ulong)C(o, "DoesEventRecordingExist", e2); var r1 = Result(call, 16, 6002);
        Check(r1 != null && BitConverter.ToUInt64(r1, 0) == 2UL && r1[8] == 0, "DoesEventRecordingExist: call result 6002 { event 2, no recording }");
        var cp = (ulong)C(o, "DoesGamePhaseRecordingExist", S("abc")); var r2 = Result(cp, 88, 6001);
        Check(r2 != null && r2[0] == (byte)'a' && r2[2] == (byte)'c' && r2[3] == 0 && r2.Skip(64).All(b => b == 0), "DoesGamePhaseRecordingExist: call result 6001 (88 bytes, id then zeros)");
        C(o, "StartGamePhase"); C(o, "SetGamePhaseID", S("abc")); C(o, "AddGamePhaseTag", S("tag"), S("ic"), S("grp"), 3); C(o, "SetGamePhaseAttribute", S("mode"), S("hard"), 2); C(o, "SetTimelineGameMode", 2); C(o, "EndGamePhase");
        var js = Json(j => J.L(j, "Phases").Count == 1 && J.Get(J.L(j, "Phases")[0], "EndedAtUnixMs") != null);
        Check(js != null, "phase, tag and attribute reach the file");
        if (js != null)
        {
            var ev = J.L(js, "Events"); var ph = J.L(js, "Phases")[0];
            Check(ev.Count == 2 && J.S(ev[1], "Title") == "T3b" && J.S(ev[1], "Description") == "D3" && J.Get(ev[1], "EndedAtUnixMs") != null && J.I(js, "GameMode") == 2, "events: removed one gone, update replaced the title only, range ended");
            Check(J.S(ph, "PhaseId") == "abc" && J.L(ph, "Tags").Count == 1 && J.S(J.Get(J.Get(ph, "Attributes"), "mode"), "Value") == "hard", "the phase has its id, tag and attribute");
        }
        // older versions: the parameter order of AddTimelineEvent follows the row (V001: icon, title, description; V002/V003: title, description, icon)
        var v2 = Obj("STEAMTIMELINE_INTERFACE_V002"); var v1 = Obj("STEAMTIMELINE_INTERFACE_V001");
        var h2 = C(v2, "AddTimelineEvent", S("TitleB"), S("DescB"), S("IconB"), 1, Bits(0f), Bits(0f), 1);
        C(v1, "AddTimelineEvent", S("IconA"), S("TitleA"), S("DescA"), 1, Bits(0f), Bits(0f), 1);
        Cf2(v1, "SetTimelineStateDescription", S("old"), 1f);
        var ok = Json(j => J.L(j, "Events").Count == 4 && J.S(j, "Tooltip") == "old");
        Check(h2 == 4 && ok != null && J.S(J.L(ok, "Events")[2], "Title") == "TitleB" && J.S(J.L(ok, "Events")[2], "Icon") == "IconB" && J.S(J.L(ok, "Events")[3], "Title") == "TitleA" && J.S(J.L(ok, "Events")[3], "Icon") == "IconA", "AddTimelineEvent V001 / V002 take the title and icon from their own positions; SetTimelineStateDescription = the tooltip");
    }

    // ---- 5/6. music and music remote ----
    private static void Music()
    {
        var o = Obj("STEAMMUSIC_INTERFACE_VERSION001"); Drain();
        Check(C(o, "BIsEnabled") == 1 && C(o, "GetPlaybackStatus") == 3 && C(o, "BIsPlaying") == 0, "Music: enabled, Idle (3), not playing");
        Cf(o, "SetVolume", 0.5f);
        Check(CallRet(Fn(o, "GetVolume"), (long)o.Ptr) == 0.5f, "SetVolume(0.5) then GetVolume through the float return = 0.5");
        var p = Wait(4002); Check(p != null && p.Data.Length == 4 && BitConverter.ToSingle(p.Data, 0) == 0.5f, "a volume change posts VolumeHasChanged_t {0.5}");
        Cf(o, "SetVolume", 0.5f); Cf(o, "SetVolume", 2f);
        Check(CallRet(Fn(o, "GetVolume"), (long)o.Ptr) == 1f, "SetVolume(2) clamps to 1");
        Cf(o, "SetVolume", float.NaN);
        Check(CallRet(Fn(o, "GetVolume"), (long)o.Ptr) == 1f, "SetVolume(NaN) = 1");
        var n4002 = 0; while (Hub.TryDequeue(false, out var q)) if (q.Id == 4002) n4002++;
        Check(n4002 == 1, "4002 only on a change (the clamp to 1 posted once): " + n4002);
        C(o, "Play"); Thread.Sleep(400);
        Check(C(o, "GetPlaybackStatus") == 3, "Play with an empty library keeps Idle");

        var r = Obj("STEAMMUSICREMOTE_INTERFACE_VERSION001");
        Check(C(r, "BIsCurrentMusicRemote") == 0 && C(r, "EnablePlayNext", 1) == 0 && C(r, "SetQueueEntry", 1, 1, 0) == 0 && C(r, "RegisterSteamMusicRemote", S("  ")) == 0, "MusicRemote: unregistered, every call false; blank name refused");
        Check(C(r, "RegisterSteamMusicRemote", S("x")) == 1 && C(r, "BActivationSuccess", 1) == 1 && C(r, "BIsCurrentMusicRemote") == 1, "MusicRemote: register, activate");
        Check(Cf(r, "UpdateVolume", 0.3f) == 1 && C(r, "PlaylistDidChange") == 1 && C(r, "SetQueueEntry", -1, 0, 0) == 0 && C(r, "SetQueueEntry", 1, 1, 0) == 1 && C(r, "SetCurrentQueueEntry", -1) == 0 && C(r, "SetDisplayName", S("n")) == 1, "MusicRemote: registered answers and argument checks");
        Check(C(r, "DeregisterSteamMusicRemote") == 1 && C(r, "BIsCurrentMusicRemote") == 0 && C(r, "PlaylistDidChange") == 0, "MusicRemote: deregister clears");
    }

    // ---- 7/8. video and remote play ----
    private static void VideoAndRemotePlay()
    {
        var b = Marshal.AllocHGlobal(32); void Fill() { for (var i = 0; i < 32; i++) Marshal.WriteByte(b, i, 0xCC); }
        foreach (var spec in new[] { "STEAMVIDEO_INTERFACE_V001", "STEAMVIDEO_INTERFACE_V002", "STEAMVIDEO_INTERFACE_V007" })
        {
            var o = Obj(spec);
            Fill(); Check(C(o, "IsBroadcasting", (long)b) == 0 && Marshal.ReadInt32(b) == 0 && Marshal.ReadByte(b, 4) == 0xCC, spec + " IsBroadcasting writes 0 viewers, returns false");
            if (spec == "STEAMVIDEO_INTERFACE_V001") { Check(o.Slots.Length == 2, "video V001 has 2 slots"); continue; }
            Fill(); Check(C(o, "GetOPFStringForApp", 1, (long)b + 8, (long)b) == 0 && Marshal.ReadInt32(b) == 0 && Marshal.ReadByte(b, 8) == 0 && Marshal.ReadByte(b, 9) == 0xCC, spec + " GetOPFStringForApp writes size 0 and an empty string");
        }
        foreach (var spec in new[] { "STEAMREMOTEPLAY_INTERFACE_VERSION001", "STEAMREMOTEPLAY_INTERFACE_VERSION004" })
        {
            var o = Obj(spec); var px = Marshal.AllocHGlobal(64);
            Fill(); Check(C(o, "BGetSessionClientResolution", 1, (long)b, (long)b + 4) == 0 && Marshal.ReadInt64(b) == 0 && Marshal.ReadByte(b, 8) == 0xCC, spec + " BGetSessionClientResolution writes 0, 0");
            if (spec.EndsWith("001")) continue;   // the cursor calls start with version 003
            var a1 = C(o, "CreateMouseCursor", 2, 2, 0, 0, (long)px, 8); var a2 = C(o, "CreateMouseCursor", 2, 2, 1, 1, (long)px, 8);
            Check(a1 > 0 && a2 == a1 + 1, spec + " CreateMouseCursor counts up from a non-zero id");
            Check(C(o, "CreateMouseCursor", 2, 2, 0, 0, (long)px, 7) == 0 && C(o, "CreateMouseCursor", 2, 2, 2, 0, (long)px, 8) == 0 && C(o, "CreateMouseCursor", 2, 2, 0, 0, 0, 8) == 0 && C(o, "CreateMouseCursor", 5000, 2, 0, 0, (long)px, 20000) == 0, spec + " CreateMouseCursor validation (pitch, hot spot, null, size)");
        }
        var rp = Obj("STEAMREMOTEPLAY_INTERFACE_VERSION004");
        Fill(); Marshal.WriteInt64(b, 0x1122334455667788); Check(C(rp, "GetSessionSteamID", (long)b, 1) == (long)b && Marshal.ReadInt64(b) == 0, "RemotePlay GetSessionSteamID: default zeroes the hidden CSteamID");
    }

    // ---- 9. HTML surface ----
    private static void Html()
    {
        var o = Obj("STEAMHTMLSURFACE_INTERFACE_VERSION_005");
        Check(C(o, "Init") == 1, "HTMLSurface Init answers true (starts nothing)");
        C(o, "SetSize", 1, 100, 100); C(o, "SetCookie", S(""), S(""), S("v"), S("/"), 0, 0, 0); C(o, "KeyDown", 1, 65, 0, 0); C(o, "Find", 1, S("x"), 0, 0);
        C(Obj("STEAMHTMLSURFACE_INTERFACE_VERSION_001"), "KeyDown", 1, 65, 0);
        Drain();
        var call = (ulong)C(o, "CreateBrowser", S("ua"), S("body{}"));
        var end = Environment.TickCount + 6000; while (!Hub.IsCallCompleted(call, out _) && Environment.TickCount < end) Thread.Sleep(10);
        var r = Result(call, 4, 4501);
        Check(r != null, "CreateBrowser completes its call with HTML_BrowserReady_t (4501, handle " + (r == null ? "?" : BitConverter.ToUInt32(r, 0).ToString()) + ")");
        Check(C(o, "Shutdown") == 1, "HTMLSurface Shutdown");
        Drain();
    }

    // ---- 10/11. defaults and app list ----
    private static void DefaultsAndAppList()
    {
        var pr = Obj("STEAMPARENTALSETTINGS_INTERFACE_VERSION001");
        foreach (var m in new[] { "BIsParentalLockEnabled", "BIsParentalLockLocked", "BIsAppBlocked", "BIsAppInBlockList", "BIsFeatureBlocked", "BIsFeatureInBlockList" })
            Check(C(pr, m, 1) == 0, "ParentalSettings." + m + " = false");
        var tv = Obj("STEAMTV_INTERFACE_V001");
        Check(C(tv, "IsBroadcasting", 0) == 0 && C(tv, "AddRegion", 0, 0, 0, 0) == 0, "TV: IsBroadcasting false, AddRegion 0");
        var du = Obj("SteamAppDisableUpdate001");
        Check(C(du, du.Slots.First(s => s != null).Row.Name, 5) == 0, "AppDisableUpdate answers the neutral default");

        var o = Obj("STEAMAPPLIST_INTERFACE_VERSION001");
        var buf = Marshal.AllocHGlobal(300); for (var i = 0; i < 300; i++) Marshal.WriteByte(buf, i, 0xCC);
        Check((int)C(o, "GetAppName", 480, (long)buf, 64) == -1 && Marshal.ReadByte(buf) == 0, "AppList GetAppName = -1 with an empty buffer");
        Check(C(o, "GetNumInstalledApps") == 1, "AppList GetNumInstalledApps = 1 (the reported app)");
        for (var i = 0; i < 300; i++) Marshal.WriteByte(buf, i, 0xCC);
        Check(C(o, "GetInstalledApps", (long)buf, 4) == 1 && Marshal.ReadInt32(buf) == 4242 && Marshal.ReadByte(buf, 4) == 0xCC && C(o, "GetInstalledApps", (long)buf, 0) == 0 && C(o, "GetInstalledApps", 0, 4) == 1, "AppList GetInstalledApps writes the reported id (max and null buffer respected)");
        var dir = Path.GetDirectoryName(System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName)!;
        Check((int)C(o, "GetAppInstallDir", 4242, (long)buf, 260) == System.Text.Encoding.UTF8.GetByteCount(dir) && Marshal.PtrToStringAnsi(buf) == dir, "AppList GetAppInstallDir of the reported app = the game folder");
        Check((int)C(o, "GetAppInstallDir", 480, (long)buf, 260) == -1 && Marshal.ReadByte(buf) == 0 && C(o, "GetAppBuildId", 4242) == 0, "AppList: another app is unknown (-1), build id 0");
    }

    // ---- 10. ISteamHTTP: the response is built when the request completes, never on the caller's thread ----
    private static void HttpAsync()
    {
        var spec = SpecStore.Names().First(n => Regex.IsMatch(n, @"^STEAMHTTP_INTERFACE_VERSION\d+$"));
        var o = Obj(spec);
        var oldServer = Srv.C.Server; var oldToken = Srv.Token;
        var port = 0; { var tl = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); tl.Start(); port = ((System.Net.IPEndPoint)tl.LocalEndpoint).Port; tl.Stop(); }
        var lst = new System.Net.HttpListener(); lst.Prefixes.Add("http://127.0.0.1:" + port + "/"); lst.Start();
        var stop = false;
        var webHits = 0; string? webAuth = null, webUrl = null;
        var srv = new Thread(() =>
        {
            while (!stop)
            {
                System.Net.HttpListenerContext? cx = null;
                try { cx = lst.GetContext(); } catch { return; }
                var c = cx;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        if (c.Request.Url!.AbsolutePath == "/api/webapi")   // the server's web API endpoint, answered before the SDR catch-all
                        {
                            Interlocked.Increment(ref webHits); webAuth = c.Request.Headers["Authorization"]; webUrl = c.Request.QueryString["url"];
                            var unknown = (webUrl ?? "").Contains("/webapi/Unknown");
                            var wb = unknown ? new byte[0] : System.Text.Encoding.UTF8.GetBytes("{\"player_infos\":[[]],\"success\":true}");
                            c.Response.StatusCode = unknown ? 404 : 200; c.Response.ContentType = "application/json"; c.Response.OutputStream.Write(wb, 0, wb.Length); c.Response.Close();
                            return;
                        }
                        if (c.Request.Url!.AbsolutePath.EndsWith("/networking/sdr/relays")) Thread.Sleep(2000);
                        var b = System.Text.Encoding.UTF8.GetBytes("{\"Ini\":\"[SDR]\\nRevision=5\\n[Relay.tst]\\nAddress=10.1.2.3\\nPort=28009\\n\"}");
                        c.Response.ContentType = "application/json"; c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close();
                    }
                    catch { }
                });
            }
        }) { IsBackground = true };
        srv.Start();
        var sdrType = typeof(Http).Assembly.GetType("SKYNET.Hook.SdrConfig")!;
        void ResetSdrCache()
        {
            const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            sdrType.GetField("CachedServerSdrIni", f)!.SetValue(null, null);
            sdrType.GetField("CachedServerSdrIniUtc", f)!.SetValue(null, DateTime.MinValue);
        }
        (long sendMs, long doneMs, bool earlyOk, int size, uint structSize, string body) One(string url, int maxMs)
        {
            Drain();
            var cp = Marshal.AllocHGlobal(64); var call = Marshal.AllocHGlobal(8); var sz = Marshal.AllocHGlobal(4);
            try
            {
                var h = C(o, "CreateHTTPRequest", 1, S(url));
                var t0 = Environment.TickCount;
                C(o, "SendHTTPRequest", h, (long)call);
                var sendMs = Environment.TickCount - t0;
                var id = (ulong)Marshal.ReadInt64(call);
                var early = C(o, "GetHTTPResponseBodySize", h, (long)sz) == 0 && C(o, "GetHTTPResponseBodyData", h, (long)cp, 64) == 0 && C(o, "GetHTTPResponseHeaderSize", h, S("Content-Length"), (long)sz) == 0;
                byte[]? res = null;
                while (Environment.TickCount - t0 < maxMs && (res = Result(id, 32, 2101)) == null) Thread.Sleep(5);
                long done = Environment.TickCount - t0;
                if (res == null) return (sendMs, -1, early, 0, 0, "");
                Marshal.WriteInt32(sz, -1);
                var ok = C(o, "GetHTTPResponseBodySize", h, (long)sz) == 1; var n = Marshal.ReadInt32(sz);
                var buf = Marshal.AllocHGlobal(n + 1);
                try { ok &= C(o, "GetHTTPResponseBodyData", h, (long)buf, n) == 1; return (sendMs, done, early, ok ? n : -2, BitConverter.ToUInt32(res, 24), ok ? Marshal.PtrToStringAnsi(buf, n) : ""); }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { Marshal.FreeHGlobal(cp); Marshal.FreeHGlobal(call); Marshal.FreeHGlobal(sz); }
        }
        try
        {
            Srv.C.Server = "http://127.0.0.1:" + port + "/"; Srv.Token = "";
            ResetSdrCache();
            var a = One("https://example.invalid/ping", 3000);
            Check(a.sendMs < 100 && a.earlyOk && a.doneMs >= 200 && a.doneMs < 1000 && a.body == "{}" && a.size == 2 && a.structSize == 2, "HTTP non-SDR request: Send returns at once, nothing readable before completion, completes in about 250 ms with {} (send " + a.sendMs + " ms, done " + a.doneMs + " ms)");
            var s1 = One("https://api.steampowered.com/ISteamApps/GetSDRConfig/v1?appid=1", 8000);
            Check(s1.sendMs < 100, "HTTP SDR request: Send does not wait for the relay list (send " + s1.sendMs + " ms)");
            Check(s1.earlyOk, "HTTP SDR request: body size, data and headers are false before completion");
            Check(s1.doneMs >= 1800 && s1.doneMs < 6000, "HTTP SDR request completes after the server answered, not before (done " + s1.doneMs + " ms)");
            Check(s1.size > 2 && (uint)s1.size == s1.structSize && s1.body.Contains("\"tst\"") && J.Parse(s1.body) != null, "HTTP SDR request: callback body size equals GetHTTPResponseBodySize and the data, which holds the relay (size " + s1.size + ", struct " + s1.structSize + ")");
            var s2 = One("https://api.steampowered.com/ISteamApps/GetSDRConfig/v1?appid=1", 3000);
            Check(s2.sendMs < 100 && s2.doneMs >= 200 && s2.doneMs < 1000 && s2.size > 2 && (uint)s2.size == s2.structSize, "HTTP second SDR request inside the cache window completes in about 250 ms (done " + s2.doneMs + " ms)");
            // Valve web API URLs go to the server's /api/webapi, only with a session and never for other URLs; any failure completes with {}
            var oldSession = Srv.HasSession;
            var downField = typeof(Srv).GetField("_webApiDownUntil", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            try
            {
                downField.SetValue(null, 0L); Srv.Token = "tok"; Srv.HasSession = true;
                var wurl = "https://www.dota2.com//webapi/IDOTA2Fantasy/GetPlayerInfos/v001?account_ids=1&timestamp=2";
                var w1 = One(wurl, 5000);
                Check(w1.sendMs < 100 && w1.doneMs >= 200 && w1.doneMs < 1500 && w1.body == "{\"player_infos\":[[]],\"success\":true}" && (uint)w1.size == w1.structSize && webHits == 1
                    && webAuth == "Bearer tok" && webUrl == wurl, "HTTP /webapi/ URL is answered by the server with its body (hits " + webHits + ", done " + w1.doneMs + " ms, body " + w1.body + ")");
                var w2 = One("https://www.dota2.com/webapi/Unknown/x/v001", 5000);
                Check(w2.body == "{}" && w2.size == 2 && w2.structSize == 2 && webHits == 2, "HTTP /webapi/ URL the server does not serve (404) completes with {}");
                var w3 = One("https://example.invalid/ping", 3000); var w3b = One("https://example.invalid/x?u=/webapi/a", 3000);
                Check(w3.body == "{}" && w3.doneMs >= 200 && w3.doneMs < 1000 && w3b.body == "{}" && webHits == 2, "HTTP non-/webapi/ URLs never reach the server endpoint");
                Srv.HasSession = false;
                var w4 = One(wurl, 3000);
                Check(w4.body == "{}" && w4.doneMs < 1000 && webHits == 2, "HTTP /webapi/ URL without a session completes with {} and does not call the server");
                Srv.HasSession = true; Srv.C.Server = "http://127.0.0.1:1/";
                var w5 = One(wurl, 8000);
                Check(w5.body == "{}" && w5.doneMs >= 0 && webHits == 2, "HTTP /webapi/ URL with the server down completes with {} (done " + w5.doneMs + " ms)");
                Srv.C.Server = "http://127.0.0.1:" + port + "/";
                var w6 = One(wurl, 3000);
                Check(w6.body == "{}" && w6.doneMs < 1000 && webHits == 2, "HTTP after a failure the server is skipped for a while (negative cache)");
                downField.SetValue(null, 0L);
                var w7 = One(wurl, 5000);
                Check(w7.body.StartsWith("{\"player_infos\"") && webHits == 3, "HTTP the server is used again once the negative cache expired");
            }
            finally { Srv.HasSession = oldSession; downField.SetValue(null, 0L); Srv.C.Server = "http://127.0.0.1:" + port + "/"; }
            // the relay list is unavailable: the body builder fails or falls back, and the call still completes with a consistent body
            ResetSdrCache(); Srv.C.Server = "http://127.0.0.1:1/";
            var s3 = One("https://api.steampowered.com/ISteamApps/GetSDRConfig/v1?appid=1", 9000);
            Check(s3.sendMs < 100 && s3.doneMs >= 0 && s3.size >= 2 && (uint)s3.size == s3.structSize, "HTTP SDR request with the server down still completes with a consistent body (done " + s3.doneMs + " ms, size " + s3.size + ")");
        }
        finally { Srv.C.Server = oldServer; Srv.Token = oldToken; stop = true; try { lst.Abort(); } catch { } }
    }

    // ---- 10b. ISteamHTTP to the server's own public Workshop preview: a real GET off the caller's thread; every other URL stays 200 {} without touching the network ----
    private static void HttpPreview()
    {
        var spec = SpecStore.Names().Where(n => Regex.IsMatch(n, @"^STEAMHTTP_INTERFACE_VERSION\d+$")).OrderBy(n => n).Last();
        var o = Obj(spec);
        var oldServer = Srv.C.Server; var oldToken = Srv.Token; var oldSession = Srv.HasSession;
        var port = 0; { var tl = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); tl.Start(); port = ((System.Net.IPEndPoint)tl.LocalEndpoint).Port; tl.Stop(); }
        var lst = new System.Net.HttpListener(); lst.Prefixes.Add("http://127.0.0.1:" + port + "/"); lst.Start();
        var hits = 0; string? auth = null; var live = 0; var maxLive = 0;
        // The fake server answers each request on a pool thread that sleeps; a small CI runner would otherwise start pool threads slowly and starve it.
        ThreadPool.GetMinThreads(out var minWorkers, out var minIo); if (minWorkers < 64) ThreadPool.SetMinThreads(64, Math.Max(minIo, 16));
        var png = new byte[1500]; for (var i = 0; i < png.Length; i++) png[i] = (byte)(i * 7 + 3);
        var srv = new Thread(() =>
        {
            while (true)
            {
                System.Net.HttpListenerContext c;
                try { c = lst.GetContext(); } catch { return; }
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var now = Interlocked.Increment(ref live);
                    lock (lst) maxLive = Math.Max(maxLive, now);
                    try
                    {
                        Interlocked.Increment(ref hits); auth = c.Request.Headers["Authorization"];
                        var path = c.Request.Url!.AbsolutePath; var r = c.Response;
                        if (path.EndsWith("/1/preview")) { r.ContentType = "image/png"; r.ContentLength64 = png.Length; r.OutputStream.Write(png, 0, png.Length); }
                        else if (path.EndsWith("/404/preview")) { var b = System.Text.Encoding.UTF8.GetBytes("nope"); r.StatusCode = 404; r.ContentType = "text/plain"; r.OutputStream.Write(b, 0, b.Length); }
                        else if (path.EndsWith("/slow/preview")) { Thread.Sleep(2500); r.ContentType = "image/png"; r.OutputStream.Write(png, 0, 10); }
                        else if (path.EndsWith("/mid/preview")) { Thread.Sleep(400); r.ContentType = "image/png"; r.ContentLength64 = png.Length; r.OutputStream.Write(png, 0, png.Length); }
                        else if (path.EndsWith("/big/preview")) { var big = new byte[(2 << 20) + 1000]; r.ContentLength64 = big.Length; r.OutputStream.Write(big, 0, big.Length); }
                        else if (path.EndsWith("/chunked/preview")) { r.SendChunked = true; var blk = new byte[64 * 1024]; for (var i = 0; i < 40; i++) r.OutputStream.Write(blk, 0, blk.Length); }
                        else if (path.EndsWith("/redirect/preview")) { r.StatusCode = 302; r.RedirectLocation = "http://127.0.0.1:9/x"; }
                        else if (path.StartsWith("/workshop/preview/")) { r.ContentType = "image/jpeg"; r.OutputStream.Write(png, 0, 100); }
                        else { r.StatusCode = 500; }
                        r.Close();
                    }
                    catch { try { c.Response.Abort(); } catch { } }
                    finally { Interlocked.Decrement(ref live); }
                });
            }
        }) { IsBackground = true };
        srv.Start();
        string Hdr(long h, string name)
        {
            var sz = Marshal.AllocHGlobal(4);
            try
            {
                if (C(o, "GetHTTPResponseHeaderSize", h, S(name), (long)sz) != 1) return "<none>";
                var n = Marshal.ReadInt32(sz); var buf = Marshal.AllocHGlobal(n);
                try { return C(o, "GetHTTPResponseHeaderValue", h, S(name), (long)buf, n) == 1 ? Marshal.PtrToStringAnsi(buf)! : "<fail>"; } finally { Marshal.FreeHGlobal(buf); }
            }
            finally { Marshal.FreeHGlobal(sz); }
        }
        // sends one request; returns the callback struct (null when it did not arrive in time), the handle, how long Send blocked
        (byte[]? res, long h, long sendMs, long doneMs) Run(string url, int waitMs, bool release = false)
        {
            var call = Marshal.AllocHGlobal(8);
            try
            {
                var h = C(o, "CreateHTTPRequest", 1, S(url));
                var t0 = Environment.TickCount;
                C(o, "SendHTTPRequest", h, (long)call);
                var sendMs = Environment.TickCount - t0;
                var id = (ulong)Marshal.ReadInt64(call);
                if (release) Check(C(o, "ReleaseHTTPRequest", h) == 1, "HTTP preview: release during the request succeeds");
                byte[]? res = null;
                while (Environment.TickCount - t0 < waitMs && (res = Result(id, 32, 2101)) == null) Thread.Sleep(5);
                return (res, h, sendMs, Environment.TickCount - t0);
            }
            finally { Marshal.FreeHGlobal(call); }
        }
        byte[] Body(long h, int n)
        {
            var buf = Marshal.AllocHGlobal(n + 1); var sz = Marshal.AllocHGlobal(4);
            try { if (C(o, "GetHTTPResponseBodySize", h, (long)sz) != 1 || Marshal.ReadInt32(sz) != n || C(o, "GetHTTPResponseBodyData", h, (long)buf, n) != 1) return new byte[0]; var b = new byte[n]; Marshal.Copy(buf, b, 0, n); return b; }
            finally { Marshal.FreeHGlobal(buf); Marshal.FreeHGlobal(sz); }
        }
        var self = "http://127.0.0.1:" + port;
        try
        {
            Srv.C.Server = self + "/"; Srv.Token = "tok"; Srv.HasSession = true;
            Drain();
            var a = Run(self + "/api/workshop/items/1/preview?rev=3&m=1", 3000);
            Check(a.res != null && a.sendMs < 100, "HTTP preview: Send returns at once and the call completes (send " + a.sendMs + " ms)");
            if (a.res != null)
            {
                Check(a.res[16] == 1 && BitConverter.ToInt32(a.res, 20) == 200 && BitConverter.ToUInt32(a.res, 24) == (uint)png.Length && BitConverter.ToUInt32(a.res, 0) == (uint)a.h, "HTTP preview OK: callback success, status 200, real body size, request handle");
                Check(Body(a.h, png.Length).SequenceEqual(png), "HTTP preview OK: the body is the server's bytes");
                Check(Hdr(a.h, "Content-Type") == "image/png" && Hdr(a.h, "content-length") == png.Length.ToString() && Hdr(a.h, "X-None") == "<none>", "HTTP preview OK: real Content-Type and Content-Length headers, unknown header absent");
                var to = Marshal.AllocHGlobal(1); Marshal.WriteByte(to, 9);
                Check(C(o, "GetHTTPRequestWasTimedOut", a.h, (long)to) == 1 && Marshal.ReadByte(to) == 0, "HTTP preview OK: not timed out"); Marshal.FreeHGlobal(to);
            }
            Check(auth == null, "HTTP preview: no bearer token is sent to the public route");
            var pr = Run(self + "/workshop/preview/9/abc", 3000);
            Check(pr.res != null && pr.res[16] == 1 && BitConverter.ToInt32(pr.res, 20) == 200 && BitConverter.ToUInt32(pr.res, 24) == 100 && Hdr(pr.h, "Content-Type") == "image/jpeg", "HTTP preview: /workshop/preview/ route is fetched too");
            var nf = Run(self + "/api/workshop/items/404/preview", 3000);
            Check(nf.res != null && nf.res[16] == 1 && BitConverter.ToInt32(nf.res, 20) == 404 && BitConverter.ToUInt32(nf.res, 24) == 4 && Body(nf.h, 4).SequenceEqual(System.Text.Encoding.UTF8.GetBytes("nope")), "HTTP preview 404: success with the real status and body");
            var rd = Run(self + "/api/workshop/items/redirect/preview", 3000);
            Check(rd.res != null && BitConverter.ToInt32(rd.res, 20) == 302, "HTTP preview: a redirect is not followed (status 302 reported)");

            // too large: Content-Length over the limit, and a chunked body that grows past it, are rejected without keeping data
            foreach (var big in new[] { "big", "chunked" })
            {
                var b = Run(self + "/api/workshop/items/" + big + "/preview", 5000);
                var sz = Marshal.AllocHGlobal(4);
                Check(b.res != null && b.res[16] == 0 && BitConverter.ToInt32(b.res, 20) == 0 && BitConverter.ToUInt32(b.res, 24) == 0 && C(o, "GetHTTPResponseBodySize", b.h, (long)sz) == 0, "HTTP preview " + big + " body over 2 MiB: unsuccessful, no body");
                Marshal.FreeHGlobal(sz);
            }
            // timeout (short override): unsuccessful, WasTimedOut true, set before the completion
            Http.PreviewTimeoutOverrideMs = 600;
            try
            {
                var t = Run(self + "/api/workshop/items/slow/preview", 4000);
                var to = Marshal.AllocHGlobal(1); Marshal.WriteByte(to, 0);
                var okT = t.res != null && t.res[16] == 0 && BitConverter.ToInt32(t.res, 20) == 0 && t.doneMs < 2000 && C(o, "GetHTTPRequestWasTimedOut", t.h, (long)to) == 1 && Marshal.ReadByte(to) == 1;
                Marshal.FreeHGlobal(to);
                Check(okT, "HTTP preview timeout: unsuccessful, WasTimedOut true, completes near the deadline (done " + t.doneMs + " ms)");
            }
            finally { Http.PreviewTimeoutOverrideMs = 0; }
            Thread.Sleep(2200);   // let the slow handler finish

            // other host, other port, other path, other method: the old 200 {} and no request reaches the server
            var before = Volatile.Read(ref hits);
            foreach (var u in new[] { "https://example.invalid/api/workshop/items/1/preview", "http://127.0.0.1:" + (port + 1) + "/api/workshop/items/1/preview", self + "/api/other", self + "/api/workshop/items", self + "/api/workshop/items/../query", self + "/api/workshop/items/%2e%2e/query", self + "/workshop/previewx/1" })
            {
                var r = Run(u, 3000);
                Check(r.res != null && r.res[16] == 1 && BitConverter.ToInt32(r.res, 20) == 200 && BitConverter.ToUInt32(r.res, 24) == 2 && Body(r.h, 2).SequenceEqual(System.Text.Encoding.UTF8.GetBytes("{}")) && Hdr(r.h, "Content-Type").StartsWith("application/json"), "HTTP preview: " + Http.LogUrl(u) + " keeps answering 200 {}");
            }
            { // HEAD on a preview path is not fetched either
                var call = Marshal.AllocHGlobal(8); var h = C(o, "CreateHTTPRequest", 2, S(self + "/api/workshop/items/1/preview")); C(o, "SendHTTPRequest", h, (long)call);
                var id = (ulong)Marshal.ReadInt64(call); byte[]? rr = null; var t0 = Environment.TickCount; while (Environment.TickCount - t0 < 3000 && (rr = Result(id, 32, 2101)) == null) Thread.Sleep(5);
                Check(rr != null && BitConverter.ToUInt32(rr, 24) == 2, "HTTP preview: a HEAD request keeps answering {}"); Marshal.FreeHGlobal(call);
            }
            Check(Volatile.Read(ref hits) == before, "HTTP preview: none of those URLs touched the network");

            // release during the request: the call still completes once, nothing throws, the handle is gone
            var rel = Run(self + "/api/workshop/items/mid/preview", 3000, release: true);
            Check(rel.res != null && BitConverter.ToUInt32(rel.res, 0) == (uint)rel.h && C(o, "GetHTTPResponseBodySize", rel.h, 0) == 0, "HTTP preview: release during the request still completes the call, the handle is invalid afterwards");

            // concurrency: 16 requests, none blocks the caller, at most 4 reach the server at once, all complete
            Drain(); lock (lst) maxLive = 0;
            var hs = new long[16]; var ids = new ulong[16]; var maxSend = 0L; var call16 = Marshal.AllocHGlobal(8);
            for (var i = 0; i < 16; i++)
            {
                hs[i] = C(o, "CreateHTTPRequest", 1, S(self + "/api/workshop/items/mid/preview?n=" + i));
                var t0 = Environment.TickCount; C(o, "SendHTTPRequest", hs[i], (long)call16); maxSend = Math.Max(maxSend, Environment.TickCount - t0);
                ids[i] = (ulong)Marshal.ReadInt64(call16);
            }
            var okAll = 0; var end = Environment.TickCount + 15000; var pending = Enumerable.Range(0, 16).ToList(); var why = new System.Text.StringBuilder();
            while (pending.Count > 0 && Environment.TickCount < end)
            {
                foreach (var i in pending.ToArray()) { var rr = Result(ids[i], 32, 2101); if (rr != null) { pending.Remove(i); if (rr[16] == 1 && BitConverter.ToInt32(rr, 20) == 200 && Body(hs[i], png.Length).SequenceEqual(png)) okAll++; else why.Append(" #" + i + ":ok=" + rr[16] + ",status=" + BitConverter.ToInt32(rr, 20)); } }
                Thread.Sleep(5);
            }
            Marshal.FreeHGlobal(call16);
            Check(maxSend < 100 && okAll == 16 && maxLive <= Http.PreviewMaxConcurrent, "HTTP preview x16: no Send blocked (max " + maxSend + " ms), all 16 completed " + okAll + (why.Length > 0 || pending.Count > 0 ? " [failed:" + why + " never-completed:" + string.Join(",", pending) + "]" : "") + ", at most " + Http.PreviewMaxConcurrent + " at once (saw " + maxLive + ")");

            // the server is down: unsuccessful and quick, never an exception
            Srv.C.Server = "http://127.0.0.1:1/";
            var dn = Run("http://127.0.0.1:1/api/workshop/items/1/preview", 8000);
            Check(dn.res != null && dn.res[16] == 0 && BitConverter.ToInt32(dn.res, 20) == 0, "HTTP preview with the server down: unsuccessful completion");
            Check(Http.OwnPreviewPath("http://127.0.0.1:1/api/workshop/items/1/preview?x=1") == "/api/workshop/items/1/preview?x=1" && Http.OwnPreviewPath("http://LOCALHOST:1/api/workshop/items/1/preview") == null && Http.OwnPreviewPath("http://u@127.0.0.1:1/api/workshop/items/1/preview") == null, "HTTP preview: own-host matching is exact (host, port, no userinfo)");
        }
        finally { Srv.C.Server = oldServer; Srv.Token = oldToken; Srv.HasSession = oldSession; Http.PreviewTimeoutOverrideMs = 0; try { lst.Abort(); } catch { } Thread.Sleep(300); Drain(); }
    }

    // ---- 11. ISteamHTTP API fidelity per interface version: request state, refused values, cookie containers, binding by slot name, the log description ----
    private static readonly string[] HttpOnlyV2 = { "SendHTTPRequestAndStreamResponse", "GetHTTPStreamingResponseBodyData", "CreateCookieContainer", "ReleaseCookieContainer", "SetCookie",
        "SetHTTPRequestCookieContainer", "SetHTTPRequestUserAgentInfo", "SetHTTPRequestRequiresVerifiedCertificate", "SetHTTPRequestAbsoluteTimeoutMS", "GetHTTPRequestWasTimedOut" };

    private static void HttpApi()
    {
        foreach (var spec in SpecStore.Names().Where(n => Regex.IsMatch(n, @"^STEAMHTTP_INTERFACE_VERSION\d+$")).OrderBy(n => n))
        {
            var o = Obj(spec); var v = spec.Substring(spec.Length - 3); var v1 = v == "001"; var t = "HTTP " + v + ": ";
            var names = o.Slots.Where(x => x != null).Select(x => x.Row.Name).ToList();
            bool Has(string n) => names.Contains(n);
            Check(names.Count == (v1 ? 15 : 25), t + "slot count (" + names.Count + ")");
            Check(HttpOnlyV2.All(n => Has(n) == !v1), t + "the names that only v002/v003 list are " + (v1 ? "absent" : "present"));
            Check(names.All(n => Http.Handled.Contains(n)), t + "every slot name has a handler (by name, never by slot number)");
            Check(!Has("CreateCookieContainer") || o.Slots.First(x => x != null && x.Row.Name == "CreateCookieContainer").Impl != null, t + "CreateCookieContainer is bound");

            var buf = Marshal.AllocHGlobal(64);
            try
            {
                Check(C(o, "CreateHTTPRequest", 0, S("https://a.example/x")) == 0 && C(o, "CreateHTTPRequest", 8, S("https://a.example/x")) == 0, t + "invalid method gives the invalid handle");
                Check(C(o, "CreateHTTPRequest", 1, S("ftp://a.example/x")) == 0 && C(o, "CreateHTTPRequest", 1, S("/relative")) == 0 && C(o, "CreateHTTPRequest", 1, S("https://u:p@a.example/")) == 0, t + "non-http, relative and userinfo URLs give the invalid handle");

                var g = (uint)C(o, "CreateHTTPRequest", 1, S("https://a.example/x?k=1"));
                Check(g != 0 && Http.TryGet(g, out _), t + "GET request created");
                Check(C(o, "SetHTTPRequestHeaderValue", g, S("Accept"), S("text/json")) == 1 && C(o, "SetHTTPRequestHeaderValue", g, S("Authorization"), S("SECRET-VALUE")) == 1 && C(o, "SetHTTPRequestHeaderValue", g, S("accept"), S("*/*")) == 1, t + "headers accepted");
                Check(C(o, "SetHTTPRequestHeaderValue", g, S("Content-Length"), S("1")) == 0 && C(o, "SetHTTPRequestHeaderValue", g, S("host"), S("x")) == 0 && C(o, "SetHTTPRequestHeaderValue", g, S("Connection"), S("x")) == 0 && C(o, "SetHTTPRequestHeaderValue", g, S("Transfer-Encoding"), S("x")) == 0 && C(o, "SetHTTPRequestHeaderValue", g, S(""), S("x")) == 0, t + "Content-Length, Host, Connection, Transfer-Encoding and empty names are refused");
                Http.TryGet(g, out var gq);
                Check(gq.Headers.Count == 2 && gq.Headers[0].Key == "accept" && gq.Headers[0].Value == "*/*", t + "header names are case-insensitive, the last write wins, order kept");
                Check(C(o, "SetHTTPRequestGetOrPostParameter", g, S("a b"), S("c&d")) == 1 && C(o, "SetHTTPRequestGetOrPostParameter", g, S("z"), S("1")) == 1, t + "parameters accepted");
                Check(C(o, "SetHTTPRequestRawPostBody", g, S("text/plain"), (long)buf, 4) == 0, t + "a raw body after parameters is refused");
                Check(gq.FinalUrl == "https://a.example/x?k=1&a%20b=c%26d&z=1", t + "GET parameters are merged into the query (" + gq.FinalUrl + ")");
                Check(C(o, "SetHTTPRequestNetworkActivityTimeout", g, 30) == 1 && gq.NetworkTimeoutSec == 30, t + "network activity timeout kept");
                Check(C(o, "SetHTTPRequestContextValue", g, 77) == 1 && gq.Ctx == 77, t + "context value kept");
                if (!v1)
                {
                    Check(C(o, "SetHTTPRequestAbsoluteTimeoutMS", g, 5000) == 1 && gq.AbsoluteTimeoutMs == 5000 && C(o, "SetHTTPRequestUserAgentInfo", g, S("ua/1")) == 1 && gq.UserAgentInfo == "ua/1"
                        && C(o, "SetHTTPRequestRequiresVerifiedCertificate", g, 0x100) == 1 && !gq.VerifiedCertificate, t + "absolute timeout, user agent info and certificate flag kept (flag read from the low byte only)");
                    Marshal.WriteByte(buf, 0xCC); Check(C(o, "GetHTTPRequestWasTimedOut", g, (long)buf) == 1 && Marshal.ReadByte(buf) == 0 && C(o, "GetHTTPRequestWasTimedOut", 99999, (long)buf) == 0, t + "WasTimedOut false for a known request, call false for an unknown one");
                    var ck = C(o, "CreateCookieContainer", 1);
                    Check(ck != 0 && C(o, "SetCookie", ck, S("a.example"), S("/"), S("n=v")) == 1 && C(o, "SetHTTPRequestCookieContainer", g, ck) == 1 && gq.CookieContainer == (uint)ck, t + "cookie container: valid handle " + ck + ", SetCookie and request binding accepted");
                    Check(C(o, "SetHTTPRequestCookieContainer", g, 424242) == 0 && C(o, "SetCookie", 424242, S("h"), S("/"), S("c")) == 0, t + "unknown cookie container refused");
                    Check(C(o, "ReleaseCookieContainer", ck) == 1 && C(o, "ReleaseCookieContainer", ck) == 0 && C(o, "SetCookie", ck, S("h"), S("/"), S("c")) == 0, t + "cookie container released once");
                }

                var p = (uint)C(o, "CreateHTTPRequest", 3, S("https://a.example/post"));
                Check(C(o, "SetHTTPRequestRawPostBody", p, S("text/plain"), (long)buf, 4) == 1 && C(o, "SetHTTPRequestGetOrPostParameter", p, S("a"), S("b")) == 0, t + "raw body, then a parameter is refused");
                Http.TryGet(p, out var pq);
                Check(pq.SendBody!.Length == 4 && pq.SendBodyType == "text/plain", t + "raw body and content type kept");
                var f = (uint)C(o, "CreateHTTPRequest", 3, S("https://a.example/form"));
                C(o, "SetHTTPRequestGetOrPostParameter", f, S("a"), S("b c")); C(o, "SetHTTPRequestGetOrPostParameter", f, S("d"), S("e"));
                Http.TryGet(f, out var fq);
                Check(System.Text.Encoding.UTF8.GetString(fq.SendBody!) == "a=b%20c&d=e" && fq.SendBodyType == "application/x-www-form-urlencoded" && fq.FinalUrl == "https://a.example/form", t + "POST parameters become a form body");

                // the log description: names, sizes and API calls, never header values
                C(o, "SetHTTPRequestHeaderValue", p, S("Cookie"), S("COOKIE-SECRET"));
                var d = Http.Describe(p, pq);
                Check(d.Contains(" POST https://a.example/post") && d.Contains("headers=[Cookie]") && d.Contains("params=[]") && d.Contains("body=4B type=text/plain") && d.Contains("SetHTTPRequestRawPostBody") && !d.Contains("COOKIE-SECRET"), t + "log description: " + d);
                var dg = Http.Describe(g, gq);
                Check(dg.Contains("headers=[accept,Authorization]") && dg.Contains("params=[a b,z]") && !dg.Contains("SECRET-VALUE"), t + "log description lists header and parameter names only");

                // send, completion, progress, release
                Drain();
                var call = Marshal.AllocHGlobal(8);
                try
                {
                    Marshal.WriteInt32(buf, 0xCC);
                    Check(C(o, "GetHTTPDownloadProgressPct", g, (long)buf) == 1 && Marshal.ReadInt32(buf) == 0, t + "progress is 0 before the response");
                    Check(C(o, "SendHTTPRequest", g, (long)call) == 1 && C(o, "SendHTTPRequest", 99999, (long)call) == 0, t + "send of an unknown request is false");
                    var id = (ulong)Marshal.ReadInt64(call); byte[]? res = null; var t0 = Environment.TickCount;
                    while (Environment.TickCount - t0 < 3000 && (res = Result(id, 32, 2101)) == null) Thread.Sleep(5);
                    Check(res != null && BitConverter.ToUInt32(res, 0) == g && BitConverter.ToUInt64(res, 8) == 77 && BitConverter.ToInt32(res, 20) == 200, t + "completion carries handle, context and status 200");
                    Check(C(o, "GetHTTPDownloadProgressPct", g, (long)buf) == 1 && Marshal.ReadInt32(buf) == BitConverter.ToInt32(BitConverter.GetBytes(100f), 0), t + "progress is 100 after the response");
                    Check(Http.Describe(g, gq).Contains("SendHTTPRequest"), t + "the API calls used include the send");
                }
                finally { Marshal.FreeHGlobal(call); }
                Check(C(o, "ReleaseHTTPRequest", g) == 1 && C(o, "ReleaseHTTPRequest", g) == 0 && C(o, "SetHTTPRequestHeaderValue", g, S("A"), S("b")) == 0, t + "release once; a released request is unknown");
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    // ---- 12. ISteamHTTP log lines: no userinfo, no query values, bounded ----
    private static void HttpLog()
    {
        var spec = SpecStore.Names().Where(n => Regex.IsMatch(n, @"^STEAMHTTP_INTERFACE_VERSION\d+$")).OrderBy(n => n).Last();
        var o = Obj(spec); var ms = new MemoryStream();
        Check(Http.LogUrl("https://u:p@h/x?token=ABC&k=1#f") == "https://h/x?[token,k]" && Http.LogUrl("https://h/a@b") == "https://h/a@b" && Http.LogUrl("/rel?a=1") == "/rel?[a]", "HTTP log URL: userinfo, fragment and query values dropped");
        Check(Http.LogUrl("https://h/" + new string('p', 500)).Length <= 203 && Http.LogUrl("https://h/x?" + string.Join("&", Enumerable.Range(0, 40).Select(i => "n" + i + "=v"))).Contains(",+24 more]"), "HTTP log URL: length and number of names are bounded");
        Log.OpenStream(ms);
        try
        {
            var buf = Marshal.AllocHGlobal(8);
            C(o, "CreateHTTPRequest", 1, S("https://u:p@h/x?token=ABC"));
            var h = C(o, "CreateHTTPRequest", 3, S("https://h/x?token=ABC&access_token=XYZ"));
            for (var i = 0; i < 30; i++) { C(o, "SetHTTPRequestHeaderValue", h, S("H" + i), S("hv" + i)); C(o, "SetHTTPRequestGetOrPostParameter", h, S("P" + i), S("pv" + i)); }
            Drain(); C(o, "SendHTTPRequest", h, (long)buf); Thread.Sleep(50); Log.Flush(2000);
            var text = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            Check(!text.Contains("u:p@") && !text.Contains("ABC") && !text.Contains("XYZ") && !text.Contains("pv1") && !text.Contains("hv1"), "HTTP log: userinfo, query values, header values and parameter values never appear");
            Check(text.Contains("HTTP create refused: method=1 url=https://h/x?[token]") && text.Contains("headers=[H0,") && text.Contains(",+14 more]") && !text.Contains("H29"), "HTTP log: refused URL redacted, header and parameter names capped at 16 plus a count");
            Marshal.FreeHGlobal(buf);
        }
        finally { Log.Open(Path.Combine(Path.GetTempPath(), "skynet-hook-selftest")); }
    }

    public static int Run()
    {
        _bad = 0;
        var oldDir = N.DataDir; var oldApp = Srv.C.AppId; var oldRep = Srv.C.ReportedAppId;
        var tmp = Path.Combine(Path.GetTempPath(), "skynet-smallifaces-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        N.DataDir = tmp; Srv.C.AppId = 4242; Srv.C.ReportedAppId = 4242;
        try { Binding(); Controller(); Screenshots(); Timeline(); Music(); VideoAndRemotePlay(); Html(); DefaultsAndAppList(); HttpAsync(); HttpPreview(); HttpApi(); HttpLog(); }
        catch (Exception ex) { _bad++; Console.WriteLine("smallifaces FAIL: exception " + ex); }
        finally { N.DataDir = oldDir; Srv.C.AppId = oldApp; Srv.C.ReportedAppId = oldRep; }
        Console.WriteLine("selftest smallifaces: controller, timeline, screenshots, music, music remote, video, remote play, HTML surface, app list, default-slot interfaces, HTTP completion, HTTP API per version" + (_bad == 0 ? " ok" : " FAIL"));
        return _bad;
    }
}
