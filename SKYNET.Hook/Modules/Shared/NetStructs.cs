using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// Native layouts of ISteamNetworkingSockets (Windows x64, Steamworks 1.65, pack 8 / pack 1 regions verified against the headers):
///  SteamNetworkingIdentity 136 bytes (i32 type @0, i32 size @4, u64 steamid @8; type 16 = SteamID),
///  SteamNetConnectionInfo_t 696, SteamNetConnectionStatusChangedCallback_t 712 (id 1221), SteamNetworkingMessage_t 216.
/// </summary>
internal static class NetStructs
{
    public const int IdentitySize = 136, InfoSize = 696, StatusCallbackSize = 712, MessageSize = 216, StatusCallbackId = 1221;
    private const int IdentitySteamId = 16;

    /// <summary>The SteamID inside a SteamNetworkingIdentity, 0 when the identity is not of type SteamID.</summary>
    public static ulong ReadIdentity(IntPtr p)
    {
        if (p == IntPtr.Zero || Marshal.ReadInt32(p, 0) != IdentitySteamId) return 0;
        return (ulong)Marshal.ReadInt64(p, 8);
    }

    private static void PutIdentity(byte[] b, int off, ulong id)
    {
        BitConverter.GetBytes(IdentitySteamId).CopyTo(b, off); BitConverter.GetBytes(8).CopyTo(b, off + 4); BitConverter.GetBytes(id).CopyTo(b, off + 8);
    }

    private static void PutText(byte[] b, int off, int capacity, string s)
    {
        var t = Encoding.UTF8.GetBytes(s ?? "");
        Array.Copy(t, 0, b, off, Math.Min(t.Length, capacity - 1));
    }

    /// <summary>SteamNetConnectionInfo_t of a connection (the caller holds the engine lock).</summary>
    public static byte[] Info(NetConn c)
    {
        var b = new byte[InfoSize];
        PutIdentity(b, 0, c.RemoteId);
        BitConverter.GetBytes(-1L).CopyTo(b, 136);                  // m_nUserData (never set by the game: the default)
        BitConverter.GetBytes(c.ListenHandle).CopyTo(b, 144);
        var ep = Net.EndpointOf(c);
        if (ep.Ip != 0 || ep.Port != 0)                              // m_addrRemote: 16 bytes (IPv4 mapped) + port
        {
            b[148 + 10] = 0xFF; b[148 + 11] = 0xFF;
            b[148 + 12] = (byte)(ep.Ip >> 24); b[148 + 13] = (byte)(ep.Ip >> 16); b[148 + 14] = (byte)(ep.Ip >> 8); b[148 + 15] = (byte)ep.Ip;
            BitConverter.GetBytes(ep.Port).CopyTo(b, 164);
        }
        BitConverter.GetBytes(c.State).CopyTo(b, 176);
        BitConverter.GetBytes(c.EndReason).CopyTo(b, 180);
        PutText(b, 184, 128, c.EndDebug);
        PutText(b, 312, 128, "SKYNET " + (c.Loopback ? "loopback" : "relay") + " " + c.RemoteId);
        return b;
    }

    /// <summary>SteamNetConnectionStatusChangedCallback_t: hConn @0, info @8, previous state @704.</summary>
    public static byte[] StatusCallback(NetConn c, int oldState)
    {
        var b = new byte[StatusCallbackSize];
        BitConverter.GetBytes(c.Handle).CopyTo(b, 0);
        Info(c).CopyTo(b, 8);
        BitConverter.GetBytes(oldState).CopyTo(b, 704);
        return b;
    }

    // ---- SteamNetworkingMessage_t: data @0, size @8, conn @12, identity @16, connUserData @152, usec @160, number @168, pfnFree @176, pfnRelease @184, channel @192, flags @196, userData @200, lane @208 ----
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ReleaseFn(IntPtr msg);
    private static readonly ReleaseFn ReleaseDel = Release;
    private static readonly IntPtr ReleasePtr = Marshal.GetFunctionPointerForDelegate(ReleaseDel);
    private static readonly long T0 = Stopwatch.GetTimestamp();

    /// <summary>One native block: the struct followed by the payload; the game frees it by calling m_pfnRelease(msg) (no null check on its side).</summary>
    public static IntPtr NewMessage(NetConn c, byte[] data, long number, int flags)
    {
        var p = Marshal.AllocHGlobal(MessageSize + Math.Max(1, data.Length));
        for (var i = 0; i < MessageSize; i += 8) Marshal.WriteInt64(p, i, 0);
        var body = p + MessageSize;
        if (data.Length > 0) Marshal.Copy(data, 0, body, data.Length);
        Marshal.WriteIntPtr(p, 0, body);
        Marshal.WriteInt32(p, 8, data.Length);
        Marshal.WriteInt32(p, 12, unchecked((int)c.Handle));
        var id = new byte[IdentitySize]; PutIdentity(id, 0, c.RemoteId); Marshal.Copy(id, 0, p + 16, IdentitySize);
        Marshal.WriteInt64(p, 152, -1);
        Marshal.WriteInt64(p, 160, (Stopwatch.GetTimestamp() - T0) * 1000000L / Stopwatch.Frequency + 1);
        Marshal.WriteInt64(p, 168, number);
        Marshal.WriteIntPtr(p, 184, ReleasePtr);
        Marshal.WriteInt32(p, 192, -1);
        Marshal.WriteInt32(p, 196, flags);
        return p;
    }

    private static void Release(IntPtr msg) { if (msg != IntPtr.Zero) Marshal.FreeHGlobal(msg); }
}
