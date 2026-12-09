using System.Diagnostics;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Play;
namespace SKYNET.Aether.Client.Platform;

/// <summary>
/// The real trust store and the real shell start: the ONLY client file that names <c>NetRelayCa</c> (the launcher's own class, linked), the X509 store and <c>steam://</c>. The tests'
/// harness does not compile this file; it binds its own fakes to <see cref="IRelayCa"/> and <see cref="IShellStart"/>. Windows asks its own confirmation when a root is added or removed;
/// every call here may therefore block until the user answers, so callers run them on a pool thread.
/// </summary>
internal sealed class RelayCaStore : IRelayCa
{
    public bool IsInstalled(string thumbprint) => NetRelayCa.IsInstalled(thumbprint);
    public bool AnyInstalled() => NetRelayCa.AnyInstalled();
    public string Thumbprint(byte[] der) => NetRelayCa.Thumbprint(der);
    public void Install(byte[] der) => NetRelayCa.Install(der);
    public int RemoveAll() => NetRelayCa.RemoveAll();
}

/// <summary>OPEN DIAGNOSTICS FOLDER: the folder in the OS file manager. The only place that starts Explorer; the screens take it as a constructor parameter without a default.</summary>
internal static class ExplorerFolder
{
    public static void Open(string dir)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = false })?.Dispose(); } catch { /* nothing to open it with */ }
    }
}

/// <summary>PLAY with the admin Emulation switch off and no recorder: the real Steam is asked to start the game, as the WPF launcher does.</summary>
internal sealed class SteamShellStart : IShellStart
{
    public void RunSteam(uint appId) =>
        Process.Start(new ProcessStartInfo("steam://run/" + appId) { UseShellExecute = true })?.Dispose();
}
