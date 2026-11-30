using EasyHook;
using SKYNET.Capture;

namespace SKYNET.Gc.Capture;

/// <summary>
/// Injected into the game process (real Steam) by `capture start`: records every game coordinator message to a
/// JSON-lines file through the shared recorder (Shared\GcTap.cs). Nothing else Steam does is recorded.
/// </summary>
public sealed class GcHookEntryPoint : IEntryPoint
{
    public GcHookEntryPoint(RemoteHooking.IContext context, string logPath) { }

    public void Run(RemoteHooking.IContext context, string logPath)
    {
        var tap = new GcTap(logPath);
        tap.Run();
        GC.KeepAlive(tap);
    }
}
