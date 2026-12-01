using System;

namespace SKYNET.Hook;

/// <summary>
/// The network recording of a process, installed the same way by the emulated launch (HookEntryPoint.RunEmulator) and by the capture role (CaptureRole): NetRelay (redirect of the
/// outgoing TCP connections to the server's net relay) first, NetTap (records, sent to api/captures/&lt;session&gt;/net) second, so NetTap sees the destination the game asked for.
/// The relay alone (a relay port without the network recording) redirects the same connections so the server can answer them, and records nothing in the hook.
/// Neither arms any emulator piece. A recorder that cannot be installed is reported and the other one stays.
/// </summary>
internal static class NetRecorders
{
    /// <param name="serverUrl">Base URL of the SKYNET server (it receives the records and is never recorded itself).</param>
    /// <param name="relayPort">TCP port of the server's net relay; 0 = no redirect, only the recorder.</param>
    /// <param name="session">Capture session name (the folder name on the server).</param>
    /// <param name="relayHosts">Host patterns (HostPatterns): the relay redirects only the connections to those names; empty = every connection.</param>
    /// <param name="captureNet">True: NetTap records the traffic after the relay. False: only the relay redirect is installed and nothing is recorded or uploaded by the hook.</param>
    /// <param name="report">Receives a line of text and whether it is a warning.</param>
    public static void Install(string serverUrl, int relayPort, string session, string[] relayHosts, bool captureNet, Action<string, bool> report)
    {
        if (relayPort > 0)
        {
            try
            {
                NetRelay.Install(serverUrl, relayPort, session, relayHosts);
                report("net relay armed: port " + relayPort + (relayHosts.Length > 0 ? ", hosts " + string.Join(",", relayHosts) : "") + ", session " + (session.Length > 0 ? session : "-") + (NetRelay.Failures.Count > 0 ? ", hooks missing: " + string.Join("; ", NetRelay.Failures) : "") + (NetRelay.ConnectExPointersMatch ? "" : ", ConnectEx pointers of the families differ"), false);
            }
            catch (Exception ex) { report("NET-WARN net relay not installed (connections stay direct): " + ex.Message, true); }
        }
        if (!captureNet) return;
        try
        {
            NetTap.Install(IngestUrl(serverUrl, session), serverUrl);
            report("network recorder installed, session " + session, false);
        }
        catch (Exception ex) { report("NET-WARN network recorder not installed: " + ex.Message, true); }
    }

    /// <summary>The server URL that receives the records of one file of a capture session (api/captures/&lt;session&gt;/&lt;file&gt;).</summary>
    public static string IngestUrl(string serverUrl, string session, string file = "net") =>
        (serverUrl.EndsWith("/") ? serverUrl : serverUrl + "/") + "api/captures/" + session + "/" + file;
}
