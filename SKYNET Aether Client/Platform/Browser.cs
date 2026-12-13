using System.Diagnostics;

namespace SKYNET.Aether.Client.Platform;

/// <summary>Opens a web page in the default browser.</summary>
internal static class Browser
{
    /// <summary>http/https only; a missing browser or a bad URL does nothing.</summary>
    public static void Open(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch { /* no default browser: nothing to show here */ }
    }
}
