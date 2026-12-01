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
        var gate = new object();
        // the developer CLI keeps its own local file; the injected client hook sends to the server instead
        var tap = new GcTap(line => { lock (gate) File.AppendAllText(logPath, line); });
        tap.Run();
        GC.KeepAlive(tap);
    }
}
