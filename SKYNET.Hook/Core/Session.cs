namespace SKYNET.Hook;

/// <summary>The server session of the process: opened (once) when the game first asks for the ISteamClient interface, or when a game server logs on.</summary>
internal static class Session
{
    private static readonly object L = new object();
    private static bool _started;

    public static void Start()
    {
        lock (L) { if (_started) return; _started = true; }
        // One bounded attempt on the init call, then keep trying in the background.
        var ok = false;
        try { ok = Srv.EnsureSession(5000); } catch (Exception ex) { Log.W("session: " + ex.Message); }
        if (!ok) ThreadPool.QueueUserWorkItem(_ =>
        {
            while (!Srv.HasSession) { Thread.Sleep(3000); try { Srv.EnsureSession(5000); } catch { } }
            Social.Refresh(true);
            EventLoop.Start();
        });
        if (ok)
        {
            // friends loaded right away so the first GetFriendCount of the game already sees them
            try { Social.Refresh(true); } catch (Exception ex) { Log.W("friends: " + ex.Message); }
            EventLoop.Start();
        }
    }
}
