using EasyHook;
using SKYNET.Hook;

namespace SKYNET.Hook.Bridge;

/// <summary>
/// Gives mscoree's ICLRRuntimeHost::ExecuteInDefaultAppDomain the static int Entry(string)
/// it can call (that native ABI only ever passes a single string argument -- plan-A17
/// §2 point 2). From inside it, hand-builds a minimal EasyHook RemoteHooking.IContext and
/// calls the real, unchanged SKYNET.Hook.HookEntryPoint exactly the way EasyHook's own
/// InjectionLoader already calls it for every existing injection path: construct with
/// (ctx, outDir, role, logSuffix, parentPid), then Run with the same arguments.
/// HookEntryPoint.Run already calls SignalReady() and only then its own infinite Main()
/// loop, on whatever thread called it -- this bridge calls Run directly on
/// SKYNET.Bootstrap's own worker thread and lets it block there forever, exactly the shape
/// EasyHook's own injected thread already gives the hook today (plan-A17 §2 point 3: no
/// stand-in "own thread" needed here, unlike the S1 no-op harness entry).
///
/// SKYNET.Hook/SKYNET.Hook.x86 are not touched: this is the only new caller of their
/// existing public IEntryPoint (ctor + Run), used exactly as EasyHook's own loader uses it.
///
/// The packed string is whatever GameInjector (a later slice, S3+) writes into
/// Local\SKYNET_HOOK_ARGS_&lt;pid&gt; -- SKYNET.Bootstrap's native worker thread hands it
/// over unparsed. Four pipe-delimited values, in the exact order HookEntryPoint's own
/// ctor/Run already expect: outDir|role|logSuffix|parentPid.
/// </summary>
public static class BridgeEntry
{
    public static int Entry(string packedArgs)
    {
        var parts = (packedArgs ?? string.Empty).Split('|');
        var outDir = parts.Length > 0 ? parts[0] : string.Empty;
        var role = parts.Length > 1 ? parts[1] : "client";
        var logSuffix = parts.Length > 2 ? parts[2] : string.Empty;
        var parentPid = parts.Length > 3 && int.TryParse(parts[3], out var p) ? p : 0;

        RemoteHooking.IContext ctx = new BridgeContext(parentPid);
        var entry = new HookEntryPoint(ctx, outDir, role, logSuffix, parentPid);
        entry.Run(ctx, outDir, role, logSuffix, parentPid);
        return 0; // never actually reached: Run() blocks forever in Main(), same as an EasyHook-injected hook does today
    }

    // RemoteHooking.IContext has exactly one member, HostPID (confirmed against the
    // installed EasyHook.xml doc, verdict-B19/B20: no .cs source ships with the NuGet
    // package). HookEntryPoint's ctor/Run never read ctx, not even .HostPID, so this
    // stand-in only needs to satisfy the parameter type.
    private sealed class BridgeContext : RemoteHooking.IContext
    {
        public BridgeContext(int hostPid) => HostPID = hostPid;
        public int HostPID { get; }
    }
}
