namespace SKYNET;

/// <summary>Minimal stand-in for the emulator's SteamEmulator.Write, so steam_api\Managers\SdrCertPatcher.cs can be linked unchanged.</summary>
internal static class SteamEmulator
{
    public static void Write(string tag, object message) => SKYNET.OrigSpike.Log.W(tag + ": " + message);
}
