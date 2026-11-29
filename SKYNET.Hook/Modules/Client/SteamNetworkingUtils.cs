using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamNetworkingUtils (001..004). Follows the legacy steam_api SteamNetworkingUtils (tag legacy-steam-api):
///  - CheckPingDataUpToDate / GetRelayNetworkStatus answer "relay network available" and queue the matching status callbacks (SteamNetAuthenticationStatus_t 1222,
///    SteamRelayNetworkStatus_t 1281) on the queue of the calling side: the SDK's InitRelayNetworkAccess() maps to CheckPingDataUpToDate;
///  - SetConfigValue keeps the global callback function pointers the game registers (connection status 201, authentication 202, relay 203, messages session
///    request 204 / failed 205, fake IP result 207); the SDK passes a pointer to the function pointer, dereferenced once. Status changes are delivered to the
///    pointer on the game thread, in addition to the callback queue (<see cref="Deliver"/>);
///  - AllocateMessage hands out a message block the game fills and gives to SendMessages;
///  - ping location, POP list and config-value queries answer neutrally (no relay network: location "us=8+5", every estimate 15 ms, no POPs);
///  - IP address / identity text conversions follow the SDK's formats (a.b.c.d[:port], [v6]:port; steamid:N, ip:addr, str:text, gen:hex);
///  - the fake IP queries answer "not a fake IP" / NoMatch. Struct layouts are the 1.65 ones for every version (the offsets used are the stable ones).
/// r[0] = this. Per-connection status pointers in the connection options array are not read (only the global pointer is).
/// </summary>
internal static class SteamNetworkingUtils
{
    private const int NoMatch = 42, Current = 100, ConfigPtr = 5, GlobalScope = 1;
    private const int CbStatus = 201, CbAuth = 202, CbRelay = 203, CbMsgRequest = 204, CbMsgFailed = 205, CbFakeIp = 207, AllowWithoutAuth = 23, Unencrypted = 34;

    internal static IntPtr ConnectionStatusFn, AuthStatusFn, RelayStatusFn, MessagesSessionRequestFn, MessagesSessionFailedFn, FakeIPResultFn;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void StatusFn(IntPtr status);

    /// <summary>Calls a registered global function pointer with a copy of a callback structure, on the game thread (nothing when none is registered).</summary>
    internal static void Deliver(IntPtr fn, byte[] data)
    {
        if (fn == IntPtr.Zero) return;
        GamePump.Post(() =>
        {
            var p = Marshal.AllocHGlobal(Math.Max(8, data.Length));
            try { Marshal.Copy(data, 0, p, data.Length); Marshal.GetDelegateForFunctionPointer<StatusFn>(fn)(p); }
            finally { Marshal.FreeHGlobal(p); }
        });
    }

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "AllocateMessage": return (o, r) => (long)NetStructs.NewOutbound((int)r[1]);
            case "CheckPingDataUpToDate": return (o, r) => { NetSerialized.AnnounceStatus(o.Gs); return 1; };
            case "GetRelayNetworkStatus": return (o, r) => RelayStatus(o.Gs, (IntPtr)r[1]);
            case "GetLocalTimestamp": return (o, r) => NetStructs.Micros();
            case "GetLocalPingLocation": return row.Ret == "float" ? (Func<IfaceObj, long[], long>)((o, r) => LocalPingLocation((IntPtr)r[1])) : null;
            case "EstimatePingTimeBetweenTwoLocations": return (o, r) => 15;
            case "EstimatePingTimeFromLocalHost": return (o, r) => 15;
            case "ConvertPingLocationToString": return (o, r) => { NetStructs.PutString((IntPtr)r[2], (int)r[3], "us=8+5"); return 0; };
            case "ParsePingLocationString": return (o, r) => 1;
            case "GetPingToDataCenter": return (o, r) => { if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], 0); return 0; };
            case "SetConfigValue": return (o, r) => SetConfigValue(o.Gs, (int)r[1], (int)r[2], (int)r[4], (IntPtr)r[5]);
            case "GetConfigValue": return (o, r) => { if (r[4] != 0) Marshal.WriteInt32((IntPtr)r[4], 0); return 0; };
            case "GetConfigValueInfo":
                if (row.Ret == "bool")   // 001-003: (value, const char** name, type*, scope*, next*) -> nothing known
                    return (o, r) => { WriteZero(r[2], 8); WriteZero(r[3], 4); WriteZero(r[4], 4); WriteZero(r[5], 4); return 0; };
                return (o, r) => { WriteZero(r[2], 4); WriteZero(r[3], 4); return (long)N.Str(""); };   // 004: (value, type*, scope*) -> ""
            case "GetRealIdentityForFakeIP": return (o, r) => NoMatch;
            case "SteamNetworkingIPAddr_ToString": return (o, r) => { NetStructs.PutString((IntPtr)r[2], (int)r[3], r[1] == 0 ? "" : FormatAddr((IntPtr)r[1], (byte)r[4] != 0)); return 0; };
            case "SteamNetworkingIPAddr_ParseString": return (o, r) => ParseAddr((IntPtr)r[1], N.ReadStr(r[2])) ? 1 : 0;
            case "SteamNetworkingIdentity_ToString": return (o, r) => { NetStructs.PutString((IntPtr)r[2], (int)r[3], r[1] == 0 ? "" : FormatIdentity((IntPtr)r[1])); return 0; };
            case "SteamNetworkingIdentity_ParseString": return (o, r) => ParseIdentity((IntPtr)r[1], N.ReadStr(r[2])) ? 1 : 0;
        }
        return null;
    }

    private static void WriteZero(long p, int bytes) { if (p != 0) for (var i = 0; i < bytes; i += 4) Marshal.WriteInt32((IntPtr)p, i, 0); }

    // ---------------------------------------------------------------- status

    /// <summary>GetRelayNetworkStatus: fills SteamRelayNetworkStatus_t (272 bytes) and answers Current; the callbacks are announced once per side, not on every poll.</summary>
    private static long RelayStatus(bool gs, IntPtr details)
    {
        var b = NetSerialized.RelayStatus();
        if (details != IntPtr.Zero) Marshal.Copy(b, 0, details, b.Length);
        NetSerialized.AnnounceStatus(gs);
        return Current;
    }

    /// <summary>GetLocalPingLocation: the 512-byte location gets a version byte (20) and the call answers 2.0 (the age of the data in seconds), -1 for a NULL result.</summary>
    private static long LocalPingLocation(IntPtr result)
    {
        if (result == IntPtr.Zero) return Bits(-1.0f);
        for (var i = 0; i < 512; i += 8) Marshal.WriteInt64(result, i, 0);
        Marshal.WriteByte(result, 0, 20);
        return Bits(2.0f);
    }

    private static long Bits(float f) => BitConverter.ToInt32(BitConverter.GetBytes(f), 0);

    /// <summary>SetConfigValue: a Ptr value of the global callback range is read through its pointer (the SDK passes the address of the function pointer; NULL clears it); the
    /// authentication and relay ones are answered at once with the current status. Only the global scope (k_ESteamNetworkingConfig_Global) is acted on: pointers of a connection
    /// or listen socket scope are accepted without effect, like every other value.</summary>
    private static long SetConfigValue(bool gs, int value, int scope, int dataType, IntPtr arg)
    {
        if (dataType == ConfigPtr && scope == GlobalScope && value >= CbStatus && value <= CbFakeIp)
        {
            var fn = arg == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(arg);
            switch (value)
            {
                case CbStatus: ConnectionStatusFn = fn; break;
                case CbAuth: AuthStatusFn = fn; NetSerialized.PostStatus(gs); break;
                case CbRelay: RelayStatusFn = fn; NetSerialized.PostStatus(gs); break;
                case CbMsgRequest: MessagesSessionRequestFn = fn; break;
                case CbMsgFailed: MessagesSessionFailedFn = fn; break;
                case CbFakeIp: FakeIPResultFn = fn; break;
            }
            return 1;
        }
        if (value == AllowWithoutAuth || value == Unencrypted) NetSerialized.PostStatus(gs);
        return 1;
    }

    // ---------------------------------------------------------------- text conversions

    private const int TypeIp = 1, TypeString = 2, TypeBytes = 3, TypeSteam = 16;

    /// <summary>SteamNetworkingIPAddr (18 bytes: 16-byte address, host-order port) as text: a.b.c.d[:port] for IPv4 (stored as ::ffff:a.b.c.d), [v6]:port with the port, plain v6 without.</summary>
    private static string FormatAddr(IntPtr a, bool withPort)
    {
        var b = new byte[16]; Marshal.Copy(a, b, 0, 16);
        var port = (ushort)Marshal.ReadInt16(a, 16);
        var v4 = b.Take(10).All(x => x == 0) && b[10] == 0xFF && b[11] == 0xFF;
        if (v4) return b[12] + "." + b[13] + "." + b[14] + "." + b[15] + (withPort ? ":" + port : "");
        var ip = new IPAddress(b).ToString();
        return withPort ? "[" + ip + "]:" + port : ip;
    }

    private static bool ParseAddr(IntPtr dest, string text)
    {
        var b = new byte[18];
        var ok = TryParseAddr(text, b);
        if (dest != IntPtr.Zero) Marshal.Copy(ok ? b : new byte[18], 0, dest, 18);
        return ok;
    }

    private static bool TryParseAddr(string text, byte[] b)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return false;
        string host = text; var port = 0;
        if (text[0] == '[')
        {
            var close = text.IndexOf(']');
            if (close < 0) return false;
            host = text.Substring(1, close - 1);
            var rest = text.Substring(close + 1);
            if (rest.Length > 0 && (rest[0] != ':' || !int.TryParse(rest.Substring(1), out port) || port < 0 || port > 65535)) return false;
        }
        else if (text.IndexOf(':') >= 0 && text.IndexOf(':') == text.LastIndexOf(':'))
        {
            host = text.Substring(0, text.IndexOf(':'));
            if (!int.TryParse(text.Substring(text.IndexOf(':') + 1), out port) || port < 0 || port > 65535) return false;
        }
        if (!IPAddress.TryParse(host, out var ip)) return false;
        var raw = ip.GetAddressBytes();
        if (raw.Length == 4) { b[10] = 0xFF; b[11] = 0xFF; Array.Copy(raw, 0, b, 12, 4); } else Array.Copy(raw, 0, b, 0, 16);
        BitConverter.GetBytes((ushort)port).CopyTo(b, 16);
        return true;
    }

    /// <summary>SteamNetworkingIdentity (type @0, size @4, data @8) as text: steamid:N, ip:addr, str:text, gen:hex; "" for any other type.</summary>
    private static string FormatIdentity(IntPtr p)
    {
        var type = Marshal.ReadInt32(p, 0); var size = Math.Max(0, Math.Min(128, Marshal.ReadInt32(p, 4)));
        switch (type)
        {
            case TypeSteam: return "steamid:" + (ulong)Marshal.ReadInt64(p, 8);
            case TypeIp: return "ip:" + FormatAddr(p + 8, true);
            case TypeString: { var b = new byte[size]; Marshal.Copy(p + 8, b, 0, size); var n = Array.IndexOf(b, (byte)0); return "str:" + Encoding.UTF8.GetString(b, 0, n < 0 ? size : n); }
            case TypeBytes: { var b = new byte[size]; Marshal.Copy(p + 8, b, 0, size); return "gen:" + BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }
        }
        return "";
    }

    private static bool ParseIdentity(IntPtr dest, string text)
    {
        var b = new byte[NetStructs.IdentitySize];
        var ok = TryParseIdentity(text ?? "", b);
        if (dest != IntPtr.Zero) Marshal.Copy(ok ? b : new byte[b.Length], 0, dest, b.Length);
        return ok;
    }

    private static bool TryParseIdentity(string text, byte[] b)
    {
        void Head(int type, int size) { BitConverter.GetBytes(type).CopyTo(b, 0); BitConverter.GetBytes(size).CopyTo(b, 4); }
        if (text.StartsWith("steamid:", StringComparison.Ordinal))
        {
            if (!ulong.TryParse(text.Substring(8), out var id) || id == 0) return false;
            Head(TypeSteam, 8); BitConverter.GetBytes(id).CopyTo(b, 8); return true;
        }
        if (text.StartsWith("ip:", StringComparison.Ordinal))
        {
            var a = new byte[18];
            if (!TryParseAddr(text.Substring(3), a)) return false;
            Head(TypeIp, 18); a.CopyTo(b, 8); return true;
        }
        if (text.StartsWith("str:", StringComparison.Ordinal))
        {
            var t = Encoding.UTF8.GetBytes(text.Substring(4));
            if (t.Length + 1 > 128) return false;
            Head(TypeString, t.Length + 1); t.CopyTo(b, 8); return true;
        }
        if (text.StartsWith("gen:", StringComparison.Ordinal))
        {
            var hex = text.Substring(4);
            if (hex.Length < 2 || (hex.Length & 1) != 0 || hex.Length / 2 > 128) return false;
            var raw = new byte[hex.Length / 2];
            for (var i = 0; i < raw.Length; i++) if (!byte.TryParse(hex.Substring(i * 2, 2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out raw[i])) return false;
            Head(TypeBytes, raw.Length); raw.CopyTo(b, 8); return true;
        }
        return false;
    }
}
