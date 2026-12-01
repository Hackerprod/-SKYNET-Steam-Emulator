using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// ISteamClient (SteamClient0xx): the pipe/user handle bookkeeping the original steam_api64.dll relies on (one file per Steam interface).
/// Pipe numbers: 1, 3, 4, ...; 2 is reserved for the local game server (SteamClientShim.GsHandle). The GetISteam* accessors route a call that carries
/// the game-server handles to the separate game-server interface object.
/// </summary>
internal static class SteamClient
{
    private static int _pipes;
    private static readonly HashSet<int> Open = new HashSet<int>();
    private static void PipeOpened(int p) { lock (Open) Open.Add(p); StallWatch.Paused = false; }
    private static void PipeClosed(int p) { bool none; lock (Open) { Open.Remove(p); none = Open.Count == 0; } if (none) StallWatch.Paused = true; }
    private static bool AllClosed() { lock (Open) return Open.Count == 0; }

    /// <summary>Pipe numbers: 1, 3, 4, ...; 2 is reserved for the local game server (SteamClientShim.GsHandle).</summary>
    private static int NextPipe(string via)
    {
        var p = Interlocked.Increment(ref _pipes);
        if (p == SteamClientShim.GsHandle) p = Interlocked.Increment(ref _pipes);
        Log.W("ISteamClient." + via + " -> pipe " + p);
        return p;
    }

    /// <summary>Releasing the game-server pipe/user clears its callback queue and handle, so a later local game server starts clean.</summary>
    private static long ReleasePipe(string via, int pipe)
    {
        PipeClosed(pipe);
        if (pipe == SteamClientShim.GsHandle) { var n = Hub.ClearGs(); Hub.GsPipe = false; Log.W("ISteamClient." + via + "(GS 2): cleared " + n + " queued callbacks"); }
        else Log.W("ISteamClient." + via + "(" + pipe + ")");
        if (AllClosed()) { RemoteStorage.Flush(1000); Log.Flush(1000); }   // the game is shutting down: staged saves and queued log lines must reach the disk
        return 1;
    }

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var m = row.Name;
        switch (m)
        {
            case "CreateSteamPipe": return (o, r) => { var p = NextPipe("CreateSteamPipe"); Hub.ClientPipe = true; PipeOpened(p); return p; };
            case "BReleaseSteamPipe": return (o, r) => ReleasePipe("BReleaseSteamPipe", (int)r[1]);
            case "ConnectToGlobalUser": return (o, r) => { var u = r[1] == 0 ? 1 : (int)r[1]; Hub.ClientUser = u; Log.W("ISteamClient.ConnectToGlobalUser(pipe=" + r[1] + ") -> user " + u); return u; };
            case "CreateLocalUser": return (o, r) =>
            {   // CreateLocalUser(HSteamPipe* phSteamPipe, EAccountType): makes its own pipe and returns it through the pointer; a game-server account gets the GS handle
                var type = (int)r[2];
                var gsUser = type == 3 || type == 4;
                var pipe = gsUser ? SteamClientShim.GsHandle : NextPipe("CreateLocalUser");
                if (gsUser) Hub.GsPipe = true; else Hub.ClientPipe = true;
                if (r[1] != 0) Marshal.WriteInt32((IntPtr)r[1], pipe);
                PipeOpened(pipe);
                Log.W("ISteamClient.CreateLocalUser(type=" + type + ") -> user/pipe " + pipe);
                return pipe;
            };
            case "ReleaseUser": return (o, r) => { ReleasePipe("ReleaseUser", (int)r[2] == SteamClientShim.GsHandle ? (int)r[2] : (int)r[1]); return 0; };
            case "Set_SteamAPI_CCheckCallbackRegisteredInProcess": return (o, r) => { SteamClientShim.SetCheckFn((IntPtr)r[1]); return 0; };
            case "BShutdownIfAllPipesClosed": return (o, r) => { var all = AllClosed(); Log.W("ISteamClient.BShutdownIfAllPipesClosed -> " + all); return all ? 1 : 0; };
        }
        var vi = Array.IndexOf(row.ParamNames, "pchVersion");
        if (vi >= 0 && (m.StartsWith("GetISteam", StringComparison.Ordinal)))
        {
            var isGs = m.StartsWith("GetISteamGameServer", StringComparison.Ordinal);
            // A client process that hosts a local game server asks for its interfaces with the handles
            // SteamGameServer_GetHSteamUser/Pipe returned (SteamClientShim.GsHandle): those calls get the separate GS object.
            var hIdx = new System.Collections.Generic.List<int>();
            for (int i = 0; i < row.ParamNames.Length; i++)
                if (row.ParamNames[i].StartsWith("hSteam", StringComparison.OrdinalIgnoreCase)) hIdx.Add(1 + i);
            return (o, r) =>
            {
                var gsHandle = false;
                foreach (var h in hIdx) if ((int)r[h] == SteamClientShim.GsHandle) gsHandle = true;
                var ver = N.ReadStr(r[1 + vi]);
                if (gsHandle && !isGs && !gs) Log.W("GS handle route: " + m + " " + ver);
                return (long)Factory.Get(ver, isGs || gs || gsHandle);
            };
        }
        return null;
    }
}
