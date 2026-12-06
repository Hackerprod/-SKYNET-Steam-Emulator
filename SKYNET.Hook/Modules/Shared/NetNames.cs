using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// The host names the process resolved, per address: ws2_32 getaddrinfo, GetAddrInfoW, GetAddrInfoExW and gethostbyname are hooked and every address they return is remembered with the
/// name that was asked for. A connect only carries an address, so the relay filter (NetRelay with a host list) asks here which names an address was resolved for. A GetAddrInfoExW that
/// completes asynchronously (an overlapped or callback call) gives no result at the call, so the name is resolved once more here first; the OS cache makes that answer immediate.
/// Names are lower case without a trailing dot, addresses are keyed by their text (an IPv4-mapped IPv6 address by its IPv4 text). A detour never throws into the process and keeps the
/// result and last error of the call it wraps.
/// </summary>
internal static class NetNames
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int GetAddrInfoD(IntPtr node, IntPtr service, IntPtr hints, IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int GetAddrInfoExD(IntPtr name, IntPtr service, uint ns, IntPtr provider, IntPtr hints, IntPtr result, IntPtr timeout, IntPtr overlapped, IntPtr completion, IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate IntPtr GetHostByNameD(IntPtr name);

    private const int MaxNamesPerAddress = 16;
    private const int MaxResults = 64;
    // x64 layouts: ADDRINFOA/W {flags, family, socktype, protocol: int; addrlen: size_t at 16; canonname at 24; addr at 32; next at 40}, ADDRINFOEXW has blob/bloblen/provider before next (64).
    // x86: {flags, family, socktype, protocol: int; addrlen: size_t at 16; canonname at 20; addr at 24; next at 28}, ADDRINFOEXW next at 40.
    private static readonly int OffFamily = 4, OffAddr = Abi.Is32 ? 24 : 32, OffNext = Abi.Is32 ? 28 : 40, OffNextEx = Abi.Is32 ? 40 : 64;
    // hostent: x64 {name 0, aliases 8, addrtype short 16, length short 18, addr_list 24}, x86 {0, 4, 8, 10, 12}.
    private static readonly int HostentType = Abi.Is32 ? 8 : 16, HostentLength = Abi.Is32 ? 10 : 18, HostentList = Abi.Is32 ? 12 : 24;

    private static readonly Dictionary<string, List<string>> Names = new Dictionary<string, List<string>>();
    private static readonly object Gate = new object();
    [ThreadStatic] private static bool _resolving;

    private static GetAddrInfoD? _getAddrInfo, _getAddrInfoW;
    private static GetAddrInfoExD? _getAddrInfoEx;
    private static GetHostByNameD? _getHostByName;

    /// <summary>Installs the resolver hooks; one that cannot be installed is listed in <see cref="NetRelay.Failures"/>.</summary>
    public static void Install()
    {
        NetRelay.Hook("ws2_32.dll", "getaddrinfo", new GetAddrInfoD((n, s, h, r) => GetAddrInfo(false, n, s, h, r)), out _getAddrInfo);
        NetRelay.Hook("ws2_32.dll", "GetAddrInfoW", new GetAddrInfoD((n, s, h, r) => GetAddrInfo(true, n, s, h, r)), out _getAddrInfoW);
        NetRelay.Hook("ws2_32.dll", "GetAddrInfoExW", new GetAddrInfoExD(GetAddrInfoEx), out _getAddrInfoEx);
        NetRelay.Hook("ws2_32.dll", "gethostbyname", new GetHostByNameD(GetHostByName), out _getHostByName);
    }

    /// <summary>True when the address was resolved for a name that one of the patterns matches; <paramref name="host"/> is that name.</summary>
    public static bool Claimed(IPAddress address, string[] patterns, out string host)
    {
        host = "";
        List<string>? names;
        lock (Gate) { if (!Names.TryGetValue(Key(address), out names)) return false; names = new List<string>(names); }
        foreach (var n in names)
            if (HostPatterns.Any(patterns, n)) { host = n; return true; }
        return false;
    }

    /// <summary>Forgets every name (self-checks).</summary>
    internal static void Clear() { lock (Gate) Names.Clear(); }

    private static string Key(IPAddress a) => (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();

    /// <summary>Records that the address was resolved for the name (the hooks do it for every resolution; the self-checks use it directly).</summary>
    internal static void Remember(string? name, IPAddress address)
    {
        if (string.IsNullOrEmpty(name) || name!.Length > 253 || IPAddress.TryParse(name, out _)) return;
        var n = HostPatterns.Normalize(name);
        var key = Key(address);
        lock (Gate)
        {
            if (!Names.TryGetValue(key, out var list)) Names[key] = list = new List<string>();
            if (list.Contains(n)) return;
            if (list.Count >= MaxNamesPerAddress) list.RemoveAt(0);
            list.Add(n);
        }
    }

    /// <summary>Remembers every address of an ADDRINFO chain for the name.</summary>
    private static void LearnChain(string? name, IntPtr head, int offNext)
    {
        try
        {
            var n = 0;
            for (var p = head; p != IntPtr.Zero && n < MaxResults; p = Marshal.ReadIntPtr(p, offNext), n++)
            {
                var family = Marshal.ReadInt32(p, OffFamily);
                var addr = Marshal.ReadIntPtr(p, OffAddr);
                if (addr == IntPtr.Zero) continue;
                if (family == 2) { var b = new byte[4]; Marshal.Copy(addr + 4, b, 0, 4); Remember(name, new IPAddress(b)); }
                else if (family == 23) { var b = new byte[16]; Marshal.Copy(addr + 8, b, 0, 16); Remember(name, new IPAddress(b)); }
            }
        }
        catch { }
    }

    private static int GetAddrInfo(bool wide, IntPtr node, IntPtr service, IntPtr hints, IntPtr result)
    {
        var real = wide ? _getAddrInfoW! : _getAddrInfo!;
        var rc = real(node, service, hints, result);
        var err = Marshal.GetLastWin32Error();
        try
        {
            if (rc == 0 && node != IntPtr.Zero && result != IntPtr.Zero)
                LearnChain(wide ? Marshal.PtrToStringUni(node) : Marshal.PtrToStringAnsi(node), Marshal.ReadIntPtr(result), OffNext);
        }
        catch { }
        NetThunk.Error(err);
        return rc;
    }

    private static int GetAddrInfoEx(IntPtr name, IntPtr service, uint ns, IntPtr provider, IntPtr hints, IntPtr result, IntPtr timeout, IntPtr ov, IntPtr completion, IntPtr handle)
    {
        var async = ov != IntPtr.Zero || completion != IntPtr.Zero;
        if (async && name != IntPtr.Zero && !_resolving)
        {
            _resolving = true;
            try { Dns.GetHostAddresses(Marshal.PtrToStringUni(name)); } catch { } finally { _resolving = false; }
        }
        var rc = _getAddrInfoEx!(name, service, ns, provider, hints, result, timeout, ov, completion, handle);
        var err = Marshal.GetLastWin32Error();
        try
        {
            if (rc == 0 && !async && name != IntPtr.Zero && result != IntPtr.Zero)
                LearnChain(Marshal.PtrToStringUni(name), Marshal.ReadIntPtr(result), OffNextEx);
        }
        catch { }
        NetThunk.Error(err);
        return rc;
    }

    /// <summary>gethostbyname: hostent, offsets above.</summary>
    private static IntPtr GetHostByName(IntPtr name)
    {
        var rc = _getHostByName!(name);
        var err = Marshal.GetLastWin32Error();
        try
        {
            if (rc != IntPtr.Zero && name != IntPtr.Zero && Marshal.ReadInt16(rc, HostentType) == 2 && Marshal.ReadInt16(rc, HostentLength) == 4)
            {
                var asked = Marshal.PtrToStringAnsi(name);
                var list = Marshal.ReadIntPtr(rc, HostentList);
                for (var i = 0; list != IntPtr.Zero && i < MaxResults; i++)
                {
                    var entry = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                    if (entry == IntPtr.Zero) break;
                    var b = new byte[4]; Marshal.Copy(entry, b, 0, 4);
                    Remember(asked, new IPAddress(b));
                }
            }
        }
        catch { }
        NetThunk.Error(err);
        return rc;
    }
}
