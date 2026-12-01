using System.Collections.Concurrent;

namespace SKYNET.Hook;

/// <summary>
/// Work that must run on the game thread: the game's own C++ objects (server-browser responses) and the global function pointers it registered
/// (connection status, messages session request) are called from here, never from a worker thread. <see cref="Run"/> is called at the top of
/// every Steam_BGetCallback, i.e. from the game's callback pump, behind one volatile read of <see cref="HasWork"/>.
/// </summary>
internal static class GamePump
{
    private static readonly ConcurrentQueue<Action> Queue = new ConcurrentQueue<Action>();
    public static volatile bool HasWork;

    public static void Post(Action a) { Queue.Enqueue(a); HasWork = true; }

    public static void Run()
    {
        HasWork = false;
        var tok = StallWatch.Enter("game callbacks (not hook code)");   // the game's own code runs here; a long run is billed to the game, not to a hook
        try
        {
            while (Queue.TryDequeue(out var a))
                try { a(); } catch (Exception ex) { Log.W("[pump] " + ex.Message); }
        }
        finally { StallWatch.Leave(tok); }
    }
}
