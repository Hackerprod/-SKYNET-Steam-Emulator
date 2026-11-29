using System.Runtime.InteropServices;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamHTMLSurface (STEAMHTMLSURFACE_INTERFACE_VERSION_001..005), every override of the interface in one place; the browser itself is
/// <see cref="HtmlSurfaceHost"/> (a port of the legacy host, tag legacy-steam-api). Init answers true without starting anything: the host (a UI thread
/// with a hidden form) is created by the first CreateBrowser, because a handle cannot exist before that, so every other call acts only while a host
/// exists (and a game that only calls Init/SetSize gets no UI thread). Shutdown disposes the host. A dedicated server process creates no browser:
/// CreateBrowser then completes with handle 0. Versions: V001 has no SetCookie / SetPageScaleFactor, V002 no SetBackgroundMode, V003 no
/// SetDPIScalingFactor, V004 no OpenDeveloperTools; KeyDown has the bIsSystemKey argument only in V005 (the row says). OpenDeveloperTools and
/// ViewSource do nothing. Client-only: the call results and callbacks go to the client queue. r[0] = this, r[1] = the browser handle.
/// Floats (SetDPIScalingFactor, SetPageScaleFactor) arrive through the float delegate of the factory in r[2].
/// </summary>
internal static class SteamHTMLSurface
{
    private static readonly object Gate = new object();
    private static HtmlSurfaceHost? _host;

    private static HtmlSurfaceHost? Host { get { lock (Gate) return _host; } }

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;
        switch (row.Name)
        {
            case "Init": return (o, r) => 1;
            case "Shutdown": return (o, r) => { HtmlSurfaceHost? h; lock (Gate) { h = _host; _host = null; } h?.Dispose(); return 1; };
            case "CreateBrowser": return (o, r) => (long)Create(N.ReadStr(r[1]), N.ReadStr(r[2]));
            case "RemoveBrowser": return (o, r) => { Host?.RemoveBrowser((uint)r[1]); return 0; };
            case "LoadURL": return (o, r) => { Host?.LoadUrl((uint)r[1], N.ReadStr(r[2]), N.ReadStr(r[3])); return 0; };
            case "AllowStartRequest": return (o, r) => { Host?.AllowStartRequest((uint)r[1], (byte)r[2] != 0); return 0; };
            case "AddHeader": return (o, r) => { Host?.AddHeader((uint)r[1], N.ReadStr(r[2]), N.ReadStr(r[3])); return 0; };
            case "SetSize": return (o, r) => { Host?.SetSize((uint)r[1], (uint)r[2], (uint)r[3]); return 0; };
            case "SetDPIScalingFactor": return (o, r) => { Host?.SetDpiScaling((uint)r[1], F(r[2])); return 0; };
            case "SetPageScaleFactor": return (o, r) => { Host?.SetPageScale((uint)r[1], F(r[2])); return 0; };
            case "SetBackgroundMode": return (o, r) => { Host?.SetBackgroundMode((uint)r[1], (byte)r[2] != 0); return 0; };
            case "ExecuteJavascript": return (o, r) => { Host?.ExecuteJavaScript((uint)r[1], N.ReadStr(r[2])); return 0; };
            case "Reload": return (o, r) => { Host?.Reload((uint)r[1]); return 0; };
            case "StopLoad": return (o, r) => { Host?.StopLoad((uint)r[1]); return 0; };
            case "GoBack": return (o, r) => { Host?.GoBack((uint)r[1]); return 0; };
            case "GoForward": return (o, r) => { Host?.GoForward((uint)r[1]); return 0; };
            case "SetHorizontalScroll": return (o, r) => { Host?.SetHorizontalScroll((uint)r[1], (uint)r[2]); return 0; };
            case "SetVerticalScroll": return (o, r) => { Host?.SetVerticalScroll((uint)r[1], (uint)r[2]); return 0; };
            case "SetKeyFocus": return (o, r) => { Host?.SetKeyFocus((uint)r[1], (byte)r[2] != 0); return 0; };
            case "KeyDown": return (o, r) => { Host?.KeyDown((uint)r[1], (uint)r[2]); return 0; };   // the 4th argument of V005 (bIsSystemKey) changes nothing
            case "KeyUp": return (o, r) => { Host?.KeyUp((uint)r[1], (uint)r[2]); return 0; };
            case "KeyChar": return (o, r) => { Host?.KeyChar((uint)r[1], (uint)r[2]); return 0; };
            case "MouseMove": return (o, r) => { Host?.SendMouseMove((uint)r[1], (int)r[2], (int)r[3]); return 0; };
            case "MouseDown": return (o, r) => { Host?.SendMouseButton((uint)r[1], (int)r[2], true, false); return 0; };
            case "MouseUp": return (o, r) => { Host?.SendMouseButton((uint)r[1], (int)r[2], false, false); return 0; };
            case "MouseDoubleClick": return (o, r) => { Host?.SendMouseButton((uint)r[1], (int)r[2], true, true); return 0; };
            case "MouseWheel": return (o, r) => { Host?.SendMouseWheel((uint)r[1], (int)r[2]); return 0; };
            case "CopyToClipboard": return (o, r) => { Host?.CopyToClipboard((uint)r[1]); return 0; };
            case "PasteFromClipboard": return (o, r) => { Host?.PasteFromClipboard((uint)r[1]); return 0; };
            case "Find": return (o, r) => { Host?.Find((uint)r[1], N.ReadStr(r[2]), (byte)r[4] != 0); return 0; };
            case "StopFind": return (o, r) => { Host?.Find((uint)r[1], "", false); return 0; };
            case "GetLinkAtPosition": return (o, r) => { Host?.GetLinkAtPosition((uint)r[1], (int)r[2], (int)r[3]); return 0; };
            case "JSDialogResponse": return (o, r) => { Host?.JavaScriptDialogResponse((uint)r[1], (byte)r[2] != 0); return 0; };
            case "FileLoadDialogResponse": return (o, r) => { Host?.FileDialogResponse((uint)r[1], ReadPaths(r[2])); return 0; };
            case "SetCookie": return (o, r) => { SetCookie(N.ReadStr(r[1]), N.ReadStr(r[2]), N.ReadStr(r[3]), N.ReadStr(r[4]), (uint)r[5], (byte)r[6] != 0, (byte)r[7] != 0); return 0; };
        }
        return null;   // the destructor slot, OpenDeveloperTools and ViewSource stay default no-ops
    }

    private static float F(long v) => BitConverter.ToSingle(BitConverter.GetBytes((int)v), 0);

    /// <summary>The host is created here, by the first CreateBrowser (never in a dedicated server process: the call then completes with handle 0).</summary>
    private static ulong Create(string userAgent, string userCss)
    {
        HtmlSurfaceHost? h = null;
        if (!Srv.Dedicated) lock (Gate) h = _host ??= new HtmlSurfaceHost();
        if (h != null) return h.CreateBrowser(userAgent, userCss);
        var call = Hub.NewCall();
        Hub.CompleteCall(call, 4501, new byte[4]);
        return call;
    }

    /// <summary>The NULL-terminated array of UTF-8 paths of FileLoadDialogResponse: at most 256 entries of at most 32768 bytes.</summary>
    private static List<string> ReadPaths(long array)
    {
        var files = new List<string>();
        if (array == 0) return files;
        for (var i = 0; i < 256; i++)
        {
            var p = Marshal.ReadIntPtr((IntPtr)array, i * IntPtr.Size);
            if (p == IntPtr.Zero) break;
            var len = 0;
            while (len < 32768 && Marshal.ReadByte(p, len) != 0) len++;
            var bytes = new byte[len];
            Marshal.Copy(p, bytes, 0, len);
            var path = System.Text.Encoding.UTF8.GetString(bytes);
            if (!string.IsNullOrWhiteSpace(path)) files.Add(path);
        }
        return files;
    }

    /// <summary>Stores a cookie in the WinINet jar the embedded browser reads: "key=value; path=...[; expires=...][; secure]" for the host's URL (HttpOnly sets INTERNET_COOKIE_HTTPONLY).</summary>
    private static void SetCookie(string host, string key, string value, string path, uint expires, bool secure, bool httpOnly)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(key)) return;
        try
        {
            var uri = new Uri(host.Contains("://") ? host : (secure ? "https" : "http") + "://" + host);
            var cookie = key + "=" + Uri.EscapeDataString(value ?? "") + "; path=" + (string.IsNullOrEmpty(path) ? "/" : path);
            if (expires != 0) cookie += "; expires=" + DateTimeOffset.FromUnixTimeSeconds(expires).UtcDateTime.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            if (secure) cookie += "; secure";
            InternetSetCookieEx(uri.AbsoluteUri, null, cookie, httpOnly ? 0x00002000 : 0, IntPtr.Zero);
        }
        catch (Exception ex) { Log.W("HTML cookie failed: " + ex.Message); }
    }

    [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint InternetSetCookieEx(string url, string? cookieName, string cookieData, int flags, IntPtr reserved);
}
