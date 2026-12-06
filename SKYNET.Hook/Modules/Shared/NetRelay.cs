using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using EasyHook;

namespace SKYNET.Hook;

/// <summary>
/// Opt-in redirection of the process's outgoing TCP connections to the SKYNET server's net relay, and the trust policy that lets a TLS client accept the relay's certificates.
/// Redirect: ws2_32!connect, WSAConnect and mswsock's ConnectEx (not an export: its address is read once through WSAIoctl(SIO_GET_EXTENSION_FUNCTION_POINTER) on a throw-away
/// socket of each family, which is the same address every caller of the provider gets; a socket is never cleaned up with WSACleanup here) get a replacement destination:
/// the relay (first IPv4 address of the server host, relay port), written into a stack sockaddr that only has to live for the call (the kernel copies it; an AF_INET6 socket gets
/// the relay as an IPv4-mapped address). The first bytes on a redirected connection are one preamble line that tells the relay where the game wanted to go, then the game's own
/// stream unchanged; the relay sends nothing back for it:
///   SKYNETRELAY 1 &lt;ipv4&gt; &lt;port&gt; - &lt;session|-&gt; &lt;pid&gt;\n
/// The preamble is written lazily: before the first send/WSASend/recv/WSARecv of the socket (a connect that is overlapped or non-blocking gives no completion point to hook),
/// and eagerly right after a blocking connect/WSAConnect returned 0 (a protocol where the server speaks first would otherwise wait forever). Each redirected socket has a state
/// object with a lock, so the preamble is always the first thing on the wire even when two threads start I/O at once. A new connect on a socket handle (handle values are reused)
/// and closesocket drop any pending state. A first I/O through WSASendMsg, TransmitFile or WriteFile is not covered: the relay then records a flow without preamble.
/// Not redirected: non-TCP sockets, loopback, unspecified, multicast/broadcast, private (10/8, 172.16/12, 192.168/16), link-local (169.254/16), CGNAT (100.64/10) and every
/// IPv4 address of the server host (any port, so the hook's own API traffic and the relay itself are never looped); a ConnectEx that carries its own send buffer. A connect to a
/// global IPv6 address fails with WSAENETUNREACH (the relay is IPv4; address-list loops fall back to the A record); IPv6 loopback/link-local/unique-local pass through.
/// WSAConnectByNameA/W do not pass through the connect/WSAConnect/ConnectEx entry points above (measured: an unhooked call reaches the real destination), so they are hooked too:
/// the name is resolved here, the call is made with the relay's address and port instead (blocking call, so the preamble follows at once; it carries the resolved IPv4 and the name).
/// getpeername on a redirected socket answers the relay's address.
/// Trust: the relay presents certificates of its own CA. crypt32!CertVerifyCertificateChainPolicy returns TRUE when it ran and reports the verdict in
/// CERT_CHAIN_POLICY_STATUS.dwError (+4; the chain/element indexes follow at +8/+12); for the base (1) and SSL (4) policies a failing verdict is replaced by "no error" only when the root of the chain is the relay CA of the configured server (its thumbprint comes from api/netrelay/info of that server; a chain of any other root keeps its real verdict). That
/// covers SChannel, WinHTTP and TLS layers that ask CryptoAPI for the policy verdict; a client that reads CERT_CHAIN_CONTEXT.TrustStatus itself, or has its own root store,
/// needs the CA in the Windows root store instead.
/// Host filter (the optional pattern list of Install; see HostPatterns): only a connect to an address that the process resolved for a matching name (NetNames) is redirected, the preamble then
/// carries that name; every other connect, a literal address nobody resolved and a global IPv6 address of another name included, is left alone. No list = every connection is redirected.
/// Install the relay BEFORE NetTap: the later hook is the outer one, so NetTap records the destination the game asked for and never the preamble.
/// A detour never throws into the process and keeps the result and last error of the call it wraps.
/// </summary>
internal static class NetRelay
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int ConnectD(IntPtr s, IntPtr name, int len);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int WsaConnectD(IntPtr s, IntPtr name, int len, IntPtr callerData, IntPtr calleeData, IntPtr sqos, IntPtr gqos);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int ConnectExD(IntPtr s, IntPtr name, int len, IntPtr sendBuf, uint sendLen, IntPtr bytesSent, IntPtr overlapped);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int SendD(IntPtr s, IntPtr buf, int len, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int WsaSendD(IntPtr s, IntPtr bufs, uint count, IntPtr sent, uint flags, IntPtr ov, IntPtr completion);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int WsaRecvD(IntPtr s, IntPtr bufs, uint count, IntPtr recvd, IntPtr flags, IntPtr ov, IntPtr completion);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int ConnectByNameD(IntPtr s, IntPtr node, IntPtr service, IntPtr localLen, IntPtr local, IntPtr remoteLen, IntPtr remote, IntPtr timeout, IntPtr reserved);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int CloseD(IntPtr s);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int CertVerifyD(IntPtr policyOid, IntPtr chain, IntPtr para, IntPtr status);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string name);
    [DllImport("ws2_32.dll")] private static extern int WSAStartup(ushort version, byte[] data);
    [DllImport("ws2_32.dll", SetLastError = true)] private static extern IntPtr socket(int af, int type, int protocol);
    [DllImport("ws2_32.dll")] private static extern int closesocket(IntPtr s);
    [DllImport("ws2_32.dll")] private static extern int getsockopt(IntPtr s, int level, int name, out int value, ref int len);
    [DllImport("ws2_32.dll")] private static extern int WSAIoctl(IntPtr s, uint code, ref Guid input, int inLen, out IntPtr output, int outLen, out int returned, IntPtr ov, IntPtr completion);

    private const int WouldBlock = 10035, NotConnected = 10057, NetUnreachable = 10051, IoPending = 997;
    private const int SolSocket = 0xFFFF, SoType = 0x1008, SockStream = 1;
    private const uint SioGetExtensionFunctionPointer = 0xC8000006;
    private static readonly Guid WsaIdConnectEx = new Guid("25a207b9-ddf3-4660-8ee9-76e58c74063e");

    /// <summary>The preamble of one redirected socket that has not been written yet.</summary>
    private sealed class Pending
    {
        public readonly object Gate = new object();
        public readonly byte[] Data;
        public int Sent;
        public bool Done;
        public Pending(byte[] data) { Data = data; }
    }

    private enum Verdict { Pass, Redirect, Unreachable }

    private static readonly List<LocalHook> Hooks = new List<LocalHook>();      // kept for the process lifetime
    private static readonly List<Delegate> Detours = new List<Delegate>();
    private static readonly ConcurrentDictionary<long, Pending> Sockets = new ConcurrentDictionary<long, Pending>();
    private static readonly HashSet<uint> ServerAddresses = new HashSet<uint>();
    private static readonly object InstallLock = new object();
    [ThreadStatic] private static bool _inside;
    [ThreadStatic] private static bool _emitting;

    private static int _pending;
    private static bool _installed, _armed;
    private static byte[] _relayAddress = new byte[4];
    private static ushort _relayPort;
    private static string _session = "-";
    private static string[]? _hosts;                // null = every connection is redirected; else only those to an address resolved for a matching name
    private static int _pid;
    private static string _caThumbprint = "";       // SHA-1 (hex, upper case) of the relay CA of the configured server; empty = the verdict is never overridden
    /// <summary>Self-check seam: the CA thumbprint to use instead of asking the server (null = ask).</summary>
    internal static string? CaThumbprintOverride;
    /// <summary>Self-checks: replaces the CA thumbprint of the installed relay.</summary>
    internal static string CaThumbprintForCheck { get => _caThumbprint; set => _caThumbprint = value; }

    private static ConnectD? _connect; private static WsaConnectD? _wsaConnect; private static ConnectExD? _connectEx;
    private static ConnectByNameD? _byNameW, _byNameA;
    private static SendD? _rawSend, _send, _recv; private static WsaSendD? _wsaSend; private static WsaRecvD? _wsaRecv; private static CloseD? _close; private static CertVerifyD? _certVerify;

    /// <summary>Hooks that could not be installed ("name: reason"); the others stay.</summary>
    internal static readonly List<string> Failures = new List<string>();
    /// <summary>True when the AF_INET and AF_INET6 sockets returned the same ConnectEx address (and both were readable).</summary>
    internal static bool ConnectExPointersMatch;
    /// <summary>Redirected sockets whose preamble has not been written yet.</summary>
    internal static int PendingCount => Volatile.Read(ref _pending);
    /// <summary>True while this thread writes a preamble (NetTap ignores that send).</summary>
    internal static bool Emitting => _emitting;

    /// <summary>Marks the calling thread as a recorder thread: its calls are never redirected.</summary>
    internal static void MarkThread() { _inside = true; }

    /// <summary>
    /// Resolves the server and the relay, probes the relay with one TCP connect (no redirect is armed when it does not answer: the game then connects directly) and installs the hooks.
    /// Call before the process runs (the hook thread is excluded from the detours). Throws when the relay is unusable; an individual hook that fails is listed in <see cref="Failures"/>.
    /// </summary>
    public static void Install(string serverUrl, int relayPort, string session, string[]? hosts = null)
    {
        lock (InstallLock)
        {
            if (_installed) return;
            if (relayPort < 1 || relayPort > 65535) throw new ArgumentException("relay port " + relayPort);
            _pid = Process.GetCurrentProcess().Id;
            _session = SafeToken(session, 64);
            _hosts = hosts is { Length: > 0 } ? hosts : null;
            _relayPort = (ushort)relayPort;

            LoadLibraryW("ws2_32.dll"); LoadLibraryW("mswsock.dll"); LoadLibraryW("crypt32.dll");
            var host = new Uri(serverUrl).Host;
            IPAddress? relay = null;
            foreach (var a in Dns.GetHostAddresses(host))
            {
                var v4 = a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
                if (v4.AddressFamily != AddressFamily.InterNetwork) continue;
                ServerAddresses.Add(ToUInt(v4.GetAddressBytes()));
                relay ??= v4;
            }
            if (relay == null) throw new InvalidOperationException("no IPv4 address for " + host);
            _relayAddress = relay.GetAddressBytes();

            // the probe uses the real connect: nothing is hooked yet
            using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                var ar = probe.BeginConnect(new IPEndPoint(relay, relayPort), null, null);
                if (!ar.AsyncWaitHandle.WaitOne(1000)) throw new InvalidOperationException("relay " + relay + ":" + relayPort + " did not answer within 1 s");
                try { probe.EndConnect(ar); } catch (Exception ex) { throw new InvalidOperationException("relay " + relay + ":" + relayPort + " refused: " + ex.Message); }
            }

            _caThumbprint = CaThumbprintOverride ?? FetchCaThumbprint(serverUrl);
            WSAStartup(0x0202, new byte[512]);
            var ex4 = ConnectExPointer(2); var ex6 = ConnectExPointer(23);
            ConnectExPointersMatch = ex4 != IntPtr.Zero && ex4 == ex6;

            _rawSend = Marshal.GetDelegateForFunctionPointer<SendD>(LocalHook.GetProcAddress("ws2_32.dll", "send"));
            Hook("ws2_32.dll", "connect", new ConnectD(Connect), out _connect);
            Hook("ws2_32.dll", "WSAConnect", new WsaConnectD(WsaConnect), out _wsaConnect);
            HookAddress("ConnectEx", ex4 != IntPtr.Zero ? ex4 : ex6, new ConnectExD(ConnectEx), out _connectEx);
            Hook("ws2_32.dll", "WSAConnectByNameW", new ConnectByNameD((a, b, c, d, e, f, g, h, i) => ConnectByName(true, a, b, c, d, e, f, g, h, i)), out _byNameW);
            Hook("ws2_32.dll", "WSAConnectByNameA", new ConnectByNameD((a, b, c, d, e, f, g, h, i) => ConnectByName(false, a, b, c, d, e, f, g, h, i)), out _byNameA);
            Hook("ws2_32.dll", "send", new SendD(Send), out _send);
            Hook("ws2_32.dll", "recv", new SendD(Recv), out _recv);
            Hook("ws2_32.dll", "WSASend", new WsaSendD(WsaSend), out _wsaSend);
            Hook("ws2_32.dll", "WSARecv", new WsaRecvD(WsaRecv), out _wsaRecv);
            Hook("ws2_32.dll", "closesocket", new CloseD(Close), out _close);
            if (_hosts != null) NetNames.Install();
            Hook("crypt32.dll", "CertVerifyCertificateChainPolicy", new CertVerifyD(CertVerify), out _certVerify);
            _armed = _connect != null || _wsaConnect != null || _connectEx != null || _byNameW != null || _byNameA != null;
            _installed = true;
        }
    }

    /// <summary>The thumbprint the configured server reports for its relay CA (GET api/netrelay/info, short timeout); empty when it cannot be read.</summary>
    private static string FetchCaThumbprint(string serverUrl)
    {
        try
        {
            var req = System.Net.WebRequest.Create((serverUrl.EndsWith("/") ? serverUrl : serverUrl + "/") + "api/netrelay/info");
            req.Timeout = 2000;
            using var resp = req.GetResponse();
            using var rd = new System.IO.StreamReader(resp.GetResponseStream());
            var m = System.Text.RegularExpressions.Regex.Match(rd.ReadToEnd(), "\"caThumbprint\"\\s*:\\s*\"([0-9A-Fa-f]{40})\"");
            return m.Success ? m.Groups[1].Value.ToUpperInvariant() : "";
        }
        catch { return ""; }
    }

    private static uint ToUInt(byte[] b) => (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);

    private static string SafeToken(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "-";
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (sb.Length >= max) break;
            sb.Append(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '.' || c == '_' || c == '-' ? c : '_');
        }
        return sb.Length == 0 ? "-" : sb.ToString();
    }

    /// <summary>Throw-away stream socket of the family just to learn the provider's ConnectEx address; the real closesocket (not hooked yet) closes it.</summary>
    private static IntPtr ConnectExPointer(int family)
    {
        var s = socket(family, SockStream, 6);
        if (s == (IntPtr)(-1)) return IntPtr.Zero;
        try
        {
            var guid = WsaIdConnectEx;
            return WSAIoctl(s, SioGetExtensionFunctionPointer, ref guid, 16, out var fn, IntPtr.Size, out _, IntPtr.Zero, IntPtr.Zero) == 0 ? fn : IntPtr.Zero;
        }
        finally { closesocket(s); }
    }

    internal static void Hook<T>(string module, string name, T detour, out T? real) where T : Delegate
    {
        IntPtr addr;
        try { addr = LocalHook.GetProcAddress(module, name); }
        catch (Exception ex) { real = null; Failures.Add(name + ": " + ex.Message); return; }
        HookAddress(name, addr, detour, out real);
    }

    private static void HookAddress<T>(string name, IntPtr addr, T detour, out T? real) where T : Delegate
    {
        real = null;
        try
        {
            if (addr == IntPtr.Zero) throw new InvalidOperationException("no address");
            var r = Marshal.GetDelegateForFunctionPointer<T>(addr);
            var h = LocalHook.Create(addr, NetThunk.Wrap(detour), null);
            h.ThreadACL.SetExclusiveACL(new[] { 0 });
            Hooks.Add(h); Detours.Add(detour);
            real = r;
        }
        catch (Exception ex) { Failures.Add(name + ": " + ex.Message); }
    }

    // ------------------------------------------------------------------ pending preambles

    private static void Arm(IntPtr s, byte[] preamble)
    {
        Forget(s);
        Sockets[(long)s] = new Pending(preamble);
        Interlocked.Increment(ref _pending);
    }

    private static void Forget(IntPtr s)
    {
        if (Volatile.Read(ref _pending) == 0) return;
        if (Sockets.TryRemove((long)s, out _)) Interlocked.Decrement(ref _pending);
    }

    /// <summary>Writes the pending preamble of the socket (once, under the socket's lock). Not connected yet / send buffer full keeps it pending; any other failure drops it.</summary>
    private static void Emit(IntPtr s)
    {
        if (!Sockets.TryGetValue((long)s, out var p)) return;
        lock (p.Gate)
        {
            if (p.Done) return;
            _emitting = true;
            var pin = GCHandle.Alloc(p.Data, GCHandleType.Pinned);
            try
            {
                while (p.Sent < p.Data.Length)
                {
                    var n = _rawSend!(s, pin.AddrOfPinnedObject() + p.Sent, p.Data.Length - p.Sent, 0);
                    if (n > 0) { p.Sent += n; continue; }
                    var err = Marshal.GetLastWin32Error();
                    if (err == NotConnected || err == WouldBlock) return;
                    break;
                }
                p.Done = true;
                if (Sockets.TryGetValue((long)s, out var cur) && ReferenceEquals(cur, p)) Forget(s);
            }
            finally { pin.Free(); _emitting = false; }
        }
    }

    /// <summary>Before the game's own first I/O on a socket: the preamble goes first.</summary>
    private static void Before(IntPtr s)
    {
        if (_inside || Volatile.Read(ref _pending) == 0) return;
        _inside = true;
        try { Emit(s); } catch { } finally { _inside = false; }
    }

    // ------------------------------------------------------------------ redirect decision

    private static unsafe Verdict Decide(IntPtr s, IntPtr name, int len, byte* buf, out int newLen, out byte[]? preamble)
    {
        newLen = 0; preamble = null;
        try
        {
            if (!_armed || name == IntPtr.Zero || len < 16) return Verdict.Pass;
            var family = Marshal.ReadInt16(name);
            if (family != 2 && family != 23) return Verdict.Pass;
            var optLen = 4;
            if (getsockopt(s, SolSocket, SoType, out var type, ref optLen) != 0 || type != SockStream) return Verdict.Pass;
            var port = (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(name, 2));
            if (port == 0) return Verdict.Pass;

            var ip4 = new byte[4];
            var v6socket = family == 23;
            if (family == 2) Marshal.Copy(name + 4, ip4, 0, 4);
            else
            {
                if (len < 28) return Verdict.Pass;
                var b = new byte[16]; Marshal.Copy(name + 8, b, 0, 16);
                var mapped = true;
                for (var i = 0; i < 10; i++) if (b[i] != 0) mapped = false;
                if (b[10] != 0xFF || b[11] != 0xFF) mapped = false;
                if (!mapped)
                {
                    var zeros = true; for (var i = 0; i < 15; i++) if (b[i] != 0) zeros = false;
                    if (zeros && b[15] <= 1) return Verdict.Pass;                         // :: and ::1
                    if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return Verdict.Pass;      // fe80::/10 link-local
                    if ((b[0] & 0xFE) == 0xFC) return Verdict.Pass;                       // fc00::/7 unique local
                    if (b[0] == 0xFF) return Verdict.Pass;                                // multicast
                    if (_hosts != null && !NetNames.Claimed(new IPAddress(b), _hosts, out _)) return Verdict.Pass;
                    return Verdict.Unreachable;                                           // global: the relay is IPv4
                }
                Array.Copy(b, 12, ip4, 0, 4);
            }
            if (!Redirectable(ip4)) return Verdict.Pass;
            var host = "-";
            if (_hosts != null)
            {
                if (!NetNames.Claimed(new IPAddress(ip4), _hosts, out var claimed)) return Verdict.Pass;
                host = SafeToken(claimed, 255);
            }

            if (v6socket)
            {
                for (var i = 0; i < 28; i++) buf[i] = 0;
                buf[0] = 23; buf[2] = (byte)(_relayPort >> 8); buf[3] = (byte)_relayPort;
                buf[18] = 0xFF; buf[19] = 0xFF;
                for (var i = 0; i < 4; i++) buf[20 + i] = _relayAddress[i];
                newLen = 28;
            }
            else
            {
                for (var i = 0; i < 16; i++) buf[i] = 0;
                buf[0] = 2; buf[2] = (byte)(_relayPort >> 8); buf[3] = (byte)_relayPort;
                for (var i = 0; i < 4; i++) buf[4 + i] = _relayAddress[i];
                newLen = 16;
            }
            preamble = Preamble(ip4[0] + "." + ip4[1] + "." + ip4[2] + "." + ip4[3], port, host);
            return Verdict.Redirect;
        }
        catch { return Verdict.Pass; }
    }

    private static byte[] Preamble(string ip, int port, string host) => Encoding.ASCII.GetBytes("SKYNETRELAY 1 " + ip + " " + port + " " + host + " " + _session + " " + _pid + "\n");

    private static bool Redirectable(byte[] a)
    {
        if (a[0] == 0 || a[0] == 127 || a[0] >= 224) return false;                    // unspecified, loopback, multicast, broadcast
        if (a[0] == 10 || (a[0] == 172 && (a[1] & 0xF0) == 16) || (a[0] == 192 && a[1] == 168)) return false;
        if (a[0] == 169 && a[1] == 254) return false;
        if (a[0] == 100 && (a[1] & 0xC0) == 64) return false;
        return !ServerAddresses.Contains(ToUInt(a));
    }

    // ------------------------------------------------------------------ detours: connect

    private static unsafe int Connect(IntPtr s, IntPtr name, int len)
    {
        if (_inside) return NetThunk.Keep(_connect!(s, name, len));
        _inside = true;
        try
        {
            Forget(s);
            var buf = stackalloc byte[28];
            var v = Decide(s, name, len, buf, out var newLen, out var preamble);
            if (v == Verdict.Pass) return NetThunk.Keep(_connect!(s, name, len));
            if (v == Verdict.Unreachable) { NetThunk.Error(NetUnreachable); return -1; }
            Arm(s, preamble!);
            var rc = _connect!(s, (IntPtr)buf, newLen); var err = Marshal.GetLastWin32Error();
            if (rc == 0) { try { Emit(s); } catch { } }
            else if (err != WouldBlock && err != 0) Forget(s);
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static unsafe int WsaConnect(IntPtr s, IntPtr name, int len, IntPtr cd, IntPtr ce, IntPtr sq, IntPtr gq)
    {
        if (_inside) return NetThunk.Keep(_wsaConnect!(s, name, len, cd, ce, sq, gq));
        _inside = true;
        try
        {
            Forget(s);
            var buf = stackalloc byte[28];
            var v = Decide(s, name, len, buf, out var newLen, out var preamble);
            if (v == Verdict.Pass) return NetThunk.Keep(_wsaConnect!(s, name, len, cd, ce, sq, gq));
            if (v == Verdict.Unreachable) { NetThunk.Error(NetUnreachable); return -1; }
            Arm(s, preamble!);
            var rc = _wsaConnect!(s, (IntPtr)buf, newLen, cd, ce, sq, gq); var err = Marshal.GetLastWin32Error();
            if (rc == 0) { try { Emit(s); } catch { } }
            else if (err != WouldBlock && err != 0) Forget(s);
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    /// <summary>ConnectEx (BOOL result; ERROR_IO_PENDING is the normal answer of an overlapped call). A call that carries its own send buffer is left alone: nothing could go in front of it.</summary>
    private static unsafe int ConnectEx(IntPtr s, IntPtr name, int len, IntPtr sendBuf, uint sendLen, IntPtr bytesSent, IntPtr ov)
    {
        if (_inside) return NetThunk.Keep(_connectEx!(s, name, len, sendBuf, sendLen, bytesSent, ov));
        _inside = true;
        try
        {
            Forget(s);
            if (sendBuf != IntPtr.Zero && sendLen > 0) return NetThunk.Keep(_connectEx!(s, name, len, sendBuf, sendLen, bytesSent, ov));
            var buf = stackalloc byte[28];
            var v = Decide(s, name, len, buf, out var newLen, out var preamble);
            if (v == Verdict.Pass) return NetThunk.Keep(_connectEx!(s, name, len, sendBuf, sendLen, bytesSent, ov));
            if (v == Verdict.Unreachable) { NetThunk.Error(NetUnreachable); return 0; }
            Arm(s, preamble!);
            var rc = _connectEx!(s, (IntPtr)buf, newLen, sendBuf, sendLen, bytesSent, ov); var err = Marshal.GetLastWin32Error();
            if (rc == 0 && err != IoPending && err != 0) Forget(s);
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    /// <summary>WSAConnectByNameA/W (blocking, BOOL result): the relay's address and port replace the name and service; the preamble follows once the call succeeded.</summary>
    private static int ConnectByName(bool wide, IntPtr s, IntPtr node, IntPtr service, IntPtr localLen, IntPtr local, IntPtr remoteLen, IntPtr remote, IntPtr timeout, IntPtr reserved)
    {
        var real = wide ? _byNameW! : _byNameA!;
        if (_inside) return NetThunk.Keep(real(s, node, service, localLen, local, remoteLen, remote, timeout, reserved));
        _inside = true;
        try
        {
            Forget(s);
            if (!PlanByName(wide, s, node, service, out var preamble)) return NetThunk.Keep(real(s, node, service, localLen, local, remoteLen, remote, timeout, reserved));
            Arm(s, preamble!);
            var relayNode = wide ? Marshal.StringToHGlobalUni(new IPAddress(_relayAddress).ToString()) : Marshal.StringToHGlobalAnsi(new IPAddress(_relayAddress).ToString());
            var relayService = wide ? Marshal.StringToHGlobalUni(_relayPort.ToString()) : Marshal.StringToHGlobalAnsi(_relayPort.ToString());
            int rc, err;
            try { rc = real(s, relayNode, relayService, localLen, local, remoteLen, remote, timeout, reserved); err = Marshal.GetLastWin32Error(); }
            finally { Marshal.FreeHGlobal(relayNode); Marshal.FreeHGlobal(relayService); }
            if (rc != 0) { try { Emit(s); } catch { } }
            else Forget(s);
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static bool PlanByName(bool wide, IntPtr s, IntPtr node, IntPtr service, out byte[]? preamble)
    {
        preamble = null;
        try
        {
            if (!_armed || node == IntPtr.Zero || service == IntPtr.Zero) return false;
            var optLen = 4;
            if (getsockopt(s, SolSocket, SoType, out var type, ref optLen) != 0 || type != SockStream) return false;
            var name = wide ? Marshal.PtrToStringUni(node) : Marshal.PtrToStringAnsi(node);
            var svc = wide ? Marshal.PtrToStringUni(service) : Marshal.PtrToStringAnsi(service);
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(svc)) return false;
            int port;
            if (svc == "http") port = 80; else if (svc == "https") port = 443; else if (!int.TryParse(svc, out port) || port < 1 || port > 65535) return false;

            IPAddress[] addresses;
            var literal = IPAddress.TryParse(name, out var lit);
            if (literal) addresses = new[] { lit! };
            else { try { addresses = Dns.GetHostAddresses(name); } catch { return false; } }
            foreach (var a in addresses)
            {
                var v4 = a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
                if (v4.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = v4.GetAddressBytes();
                if (!Redirectable(b)) continue;
                string? claimed = null;
                if (_hosts != null && (literal ? !NetNames.Claimed(v4, _hosts, out claimed) : !HostPatterns.Any(_hosts, name!))) continue;
                var host = claimed != null ? SafeToken(claimed, 255) : literal || name!.Length > 255 || SafeToken(name, 255) != name ? "-" : name;
                preamble = Preamble(v4.ToString(), port, host);
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ detours: first I/O, close

    private static int Send(IntPtr s, IntPtr buf, int len, int flags) { Before(s); return NetThunk.Keep(_send!(s, buf, len, flags)); }
    private static int Recv(IntPtr s, IntPtr buf, int len, int flags) { Before(s); return NetThunk.Keep(_recv!(s, buf, len, flags)); }
    private static int WsaSend(IntPtr s, IntPtr bufs, uint count, IntPtr sent, uint flags, IntPtr ov, IntPtr cb) { Before(s); return NetThunk.Keep(_wsaSend!(s, bufs, count, sent, flags, ov, cb)); }
    private static int WsaRecv(IntPtr s, IntPtr bufs, uint count, IntPtr recvd, IntPtr flags, IntPtr ov, IntPtr cb) { Before(s); return NetThunk.Keep(_wsaRecv!(s, bufs, count, recvd, flags, ov, cb)); }

    private static int Close(IntPtr s)
    {
        try { Forget(s); } catch { }
        return NetThunk.Keep(_close!(s));
    }

    // ------------------------------------------------------------------ detour: certificate policy

    /// <summary>
    /// True when the last element of the first simple chain is the relay CA (SHA-1 of its encoded certificate). CERT_CHAIN_CONTEXT {cbSize, TrustStatus (8), cChain at 12, rgpChain at 16};
    /// CERT_SIMPLE_CHAIN {cbSize, TrustStatus (8), cElement at 12, rgpElement at 16}; CERT_CHAIN_ELEMENT {cbSize, pCertContext at pointer size}; CERT_CONTEXT {type, pbCertEncoded at pointer size, cbCertEncoded at twice the pointer size}.
    /// An unreadable chain, a chain of another root and an unknown CA thumbprint all answer false: the real verdict then stands.
    /// </summary>
    private static bool RootIsRelayCa(IntPtr chain)
    {
        try
        {
            if (_caThumbprint.Length == 0 || chain == IntPtr.Zero || Marshal.ReadInt32(chain, 12) < 1) return false;
            var simple = Marshal.ReadIntPtr(Marshal.ReadIntPtr(chain, 16));
            var count = Marshal.ReadInt32(simple, 12);
            if (count < 1 || count > 64) return false;
            var element = Marshal.ReadIntPtr(Marshal.ReadIntPtr(simple, 16), (count - 1) * IntPtr.Size);
            var context = Marshal.ReadIntPtr(element, IntPtr.Size);
            var len = Marshal.ReadInt32(context, IntPtr.Size * 2);
            if (len < 16 || len > 16384) return false;
            var der = new byte[len]; Marshal.Copy(Marshal.ReadIntPtr(context, IntPtr.Size), der, 0, len);
            using var sha = System.Security.Cryptography.SHA1.Create();
            return BitConverter.ToString(sha.ComputeHash(der)).Replace("-", "") == _caThumbprint;
        }
        catch { return false; }
    }

    /// <summary>CertVerifyCertificateChainPolicy: the first argument is an LPCSTR OID or, below 0x10000, a predefined policy number (1 = base, 4 = SSL).</summary>
    private static int CertVerify(IntPtr policy, IntPtr chain, IntPtr para, IntPtr status)
    {
        var rc = _certVerify!(policy, chain, para, status);
        try
        {
            var id = (long)policy;
            if (rc != 0 && (id == 1 || id == 4) && status != IntPtr.Zero && RootIsRelayCa(chain) && Marshal.ReadInt32(status) >= 16 && Marshal.ReadInt32(status, 4) != 0)
            {
                Marshal.WriteInt32(status, 4, 0);
                Marshal.WriteInt32(status, 8, -1);
                Marshal.WriteInt32(status, 12, -1);
            }
        }
        catch { }
        return rc;
    }
}
