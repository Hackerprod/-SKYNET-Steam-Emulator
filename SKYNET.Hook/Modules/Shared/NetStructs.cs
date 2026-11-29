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

    /// <summary>Writes a SteamID identity (type 16, 8 bytes) into native memory, zeroing the rest of the 136 bytes.</summary>
    public static void WriteIdentity(IntPtr p, ulong id)
    {
        if (p == IntPtr.Zero) return;
        var b = new byte[IdentitySize]; PutIdentity(b, 0, id); Marshal.Copy(b, 0, p, IdentitySize);
    }

    /// <summary>The identity of the local host (an IP address identity, ::1 port 0): what a socket pair reports for a peer the game gave no identity for.</summary>
    public static byte[] LocalHostIdentity()
    {
        var b = new byte[IdentitySize];
        BitConverter.GetBytes(1).CopyTo(b, 0); BitConverter.GetBytes(18).CopyTo(b, 4); b[8 + 15] = 1;
        return b;
    }

    /// <summary>A copy of the 136-byte identity at <paramref name="p"/>.</summary>
    public static byte[] CopyIdentity(IntPtr p)
    {
        var b = new byte[IdentitySize]; Marshal.Copy(p, b, 0, IdentitySize); return b;
    }

    /// <summary>UTF-8 text into a caller's buffer: NUL terminated and cut to the buffer size (nothing written for a null buffer or a size below 1).</summary>
    public static void PutString(IntPtr buf, int max, string s)
    {
        if (buf == IntPtr.Zero || max <= 0) return;
        var t = Encoding.UTF8.GetBytes(s ?? "");
        var n = Math.Min(t.Length, max - 1);
        if (n > 0) Marshal.Copy(t, 0, buf, n);
        Marshal.WriteByte(buf, n, 0);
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
        if (c.Identity != null) c.Identity.CopyTo(b, 0); else PutIdentity(b, 0, c.RemoteId);
        BitConverter.GetBytes(c.UserData).CopyTo(b, 136);           // m_nUserData: -1 until the game sets one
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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ReleaseFn(IntPtr msg);
    private static readonly ReleaseFn ReleaseDel = Release;
    private static readonly IntPtr ReleasePtr = Marshal.GetFunctionPointerForDelegate(ReleaseDel);
    private static readonly long T0 = Stopwatch.GetTimestamp();

    /// <summary>Microseconds on the library's local clock (what SteamNetworkingMessage_t.m_usecTimeReceived and GetLocalTimestamp use): monotonic, never 0.</summary>
    public static long Micros() => (Stopwatch.GetTimestamp() - T0) * 1000000L / Stopwatch.Frequency + 1;

    /// <summary>One native block: the struct followed by the payload; the game frees it by calling m_pfnRelease(msg) (no null check on its side).</summary>
    public static IntPtr NewMessage(NetConn c, byte[] data, long number, int flags)
    {
        var id = new byte[IdentitySize];
        if (c.Identity != null) c.Identity.CopyTo(id, 0); else PutIdentity(id, 0, c.RemoteId);
        return NewMessage(id, c.Handle, c.UserData, data, number, flags, -1);
    }

    /// <summary>A message from <paramref name="from"/> that belongs to no connection (the messages API): the channel it arrived on is stored at 192.</summary>
    public static IntPtr NewMessage(ulong from, int channel, byte[] data, long number)
    {
        var id = new byte[IdentitySize]; PutIdentity(id, 0, from);
        return NewMessage(id, 0, -1, data, number, 0, channel);
    }

    private static IntPtr NewMessage(byte[] identity, uint conn, long connUserData, byte[] data, long number, int flags, int channel)
    {
        var p = Marshal.AllocHGlobal(MessageSize + Math.Max(1, data.Length));
        for (var i = 0; i < MessageSize; i += 8) Marshal.WriteInt64(p, i, 0);
        var body = p + MessageSize;
        if (data.Length > 0) Marshal.Copy(data, 0, body, data.Length);
        Marshal.WriteIntPtr(p, 0, body);
        Marshal.WriteInt32(p, 8, data.Length);
        Marshal.WriteInt32(p, 12, unchecked((int)conn));
        Marshal.Copy(identity, 0, p + 16, IdentitySize);
        Marshal.WriteInt64(p, 152, connUserData);
        Marshal.WriteInt64(p, 160, Micros());
        Marshal.WriteInt64(p, 168, number);
        Marshal.WriteIntPtr(p, 184, ReleasePtr);
        Marshal.WriteInt32(p, 192, channel);
        Marshal.WriteInt32(p, 196, flags);
        return p;
    }

    /// <summary>ISteamNetworkingUtils::AllocateMessage: an empty message with room for <paramref name="cb"/> payload bytes (m_pData and m_cbSize set), to be filled by the game and passed to SendMessages.</summary>
    public static IntPtr NewOutbound(int cb) => NewMessage(new byte[IdentitySize], 0, -1, new byte[Math.Max(0, cb)], 0, 0, -1);

    /// <summary>What SendMessages reads from a message the game built: payload, connection handle and flags.</summary>
    public static bool ReadOutbound(IntPtr m, out uint conn, out byte[] data, out int flags)
    {
        conn = 0; data = new byte[0]; flags = 0;
        if (m == IntPtr.Zero) return false;
        var size = Marshal.ReadInt32(m, 8); var body = Marshal.ReadIntPtr(m, 0);
        if (size < 0 || (size > 0 && body == IntPtr.Zero)) return false;
        data = new byte[size]; if (size > 0) Marshal.Copy(body, data, 0, size);
        conn = (uint)Marshal.ReadInt32(m, 12); flags = Marshal.ReadInt32(m, 196);
        return true;
    }

    /// <summary>Calls the message's own m_pfnRelease (SendMessages releases every message it is given, sent or not).</summary>
    public static void ReleaseMessage(IntPtr m)
    {
        if (m == IntPtr.Zero) return;
        var fn = Marshal.ReadIntPtr(m, 184);
        if (fn != IntPtr.Zero) Marshal.GetDelegateForFunctionPointer<ReleaseFn>(fn)(m);
    }

    private static void Release(IntPtr msg) { if (msg != IntPtr.Zero) Marshal.FreeHGlobal(msg); }
}
