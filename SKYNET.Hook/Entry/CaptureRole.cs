using System;
using System.Threading;
using EasyHook;
using SKYNET.Capture;

namespace SKYNET.Hook;

/// <summary>
/// The role "capture" of the hook: the process runs against the real Steam client, nothing of the emulator is armed and nothing is written on this machine.
/// The role string names the recorders: "capture:gc" (game coordinator messages, GcTap, sent to api/captures/&lt;session&gt;/gc), "capture:net" (NetRecorders: net relay redirect when a relay
/// port is given, plus the network recorder, sent to api/captures/&lt;session&gt;/net) or "capture:gc,net" (both in one session).
/// </summary>
internal sealed class CaptureRole
{
    public bool Gc { get; }
    public bool Net { get; }

    private CaptureRole(bool gc, bool net) { Gc = gc; Net = net; }

    /// <summary>True for any role string of this mode.</summary>
    public static bool Is(string role) => role == "capture" || role.StartsWith("capture:", StringComparison.Ordinal);

    /// <summary>Reads "capture:gc", "capture:net" or "capture:gc,net"; anything else (including a bare "capture") throws.</summary>
    public static CaptureRole Parse(string role)
    {
        bool gc = false, net = false;
        if (role.StartsWith("capture:", StringComparison.Ordinal))
            foreach (var name in role.Substring(8).Split(','))
            {
                if (name == "gc") gc = true;
                else if (name == "net") net = true;
                else { gc = net = false; break; }
            }
        if (!gc && !net) throw new ArgumentException("capture role names no recorder: " + role);
        return new CaptureRole(gc, net);
    }

    /// <summary>
    /// Installs the recorders the role names. <paramref name="relayPort"/> is the server's net relay port (0 = none). The game coordinator tap is returned unstarted
    /// (<see cref="GcTap.Run"/> waits for the interface), null when the role has none; <paramref name="gcUploader"/> is its uploader, which also carries the recorders' warnings.
    /// </summary>
    public GcTap? Arm(string serverUrl, string session, int relayPort, out CaptureUploader? gcUploader)
    {
        gcUploader = null;
        GcTap? tap = null;
        if (Gc)
        {
            var uploader = gcUploader = new CaptureUploader(NetRecorders.IngestUrl(serverUrl, session, "gc"));
            tap = new GcTap(uploader.Enqueue);
        }
        if (Net)
        {
            var uploader = gcUploader;
            NetRecorders.Install(serverUrl, relayPort, session, Array.Empty<string>(), true, (text, warning) => { if (warning && uploader != null) Meta(uploader, "net-warning: " + text); });
        }
        return tap;
    }

    /// <summary>Arms the recorders and never returns (the process ending ends the thread). An error is sent to the server as a meta record of the game coordinator file when the role has one.</summary>
    public static void Run(string role, string serverUrl, string session, int relayPort)
    {
        CaptureUploader? uploader = null;
        try
        {
            var tap = Parse(role).Arm(serverUrl, session, relayPort, out uploader);
            if (tap != null)
            {
                tap.Run();
                GC.KeepAlive(tap);
            }
            else
            {
                try { RemoteHooking.WakeUpProcess(); } catch { }
                while (true) Thread.Sleep(1000);
            }
        }
        catch (Exception ex)
        {
            if (uploader != null) Meta(uploader, "hook-error: " + ex);
            try { RemoteHooking.WakeUpProcess(); } catch { }
            try { uploader?.Flush(5000); } catch { }
        }
    }

    private static void Meta(CaptureUploader uploader, string note)
    {
        try { uploader.Enqueue("{\"t\":0,\"dir\":\"meta\",\"type\":0,\"proto\":false,\"size\":0,\"note\":\"" + note.Replace("\\", "/").Replace("\"", "'").Replace("\r", " ").Replace("\n", " ") + "\"}\n"); } catch { }
    }
}
