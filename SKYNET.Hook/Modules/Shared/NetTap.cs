using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using EasyHook;
using SKYNET.Capture;

namespace SKYNET.Hook;

/// <summary>
/// Opt-in network traffic recorder of a hooked process: ws2_32 socket calls (connect, WSAConnect, send, recv, sendto, recvfrom, WSASend, WSARecv, WSASendTo, WSARecvFrom,
/// closesocket) and the SChannel plaintext (sspicli!EncryptMessage / DecryptMessage, the TLS layer under WinHTTP, WinInet and SslStream) are hooked and every transfer is
/// sent as a JSON line to the SKYNET server (POST api/captures/&lt;session&gt;/net; nothing is written on this machine). Fields: t (ms since install), pid, tid, layer (socket|tls), api,
/// dir (send|recv|meta), sock or ctx (the SSPI context handle), peer (ip:port, when connect/WSAConnect or the datagram address told it), size (bytes transferred), b64 (all the bytes).
/// Limits: the WSA* functions are recorded only when they are called without an OVERLAPPED and complete synchronously (the byte counts come from the out parameters);
/// overlapped/IOCP traffic and accepted sockets (accept is not hooked, so their peer is unknown) are not attributed. EncryptMessage is recorded before the real call
/// (the plaintext is only there then), DecryptMessage after it succeeded.
/// The SKYNET server endpoint is never recorded at the socket layer (the recorder would otherwise capture its own traffic), and a thread inside the recorder is never recorded.
/// Records go to a CaptureUploader: an unbounded in-memory queue drained by one background thread that keeps every record until the server acknowledged it. Nothing is dropped or cut.
/// A detour never throws into the process and never changes the result or the last error of the call it wraps.
/// </summary>
internal static class NetTap
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int ConnectD(IntPtr s, IntPtr name, int len);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int WsaConnectD(IntPtr s, IntPtr name, int len, IntPtr callerData, IntPtr calleeData, IntPtr sqos, IntPtr gqos);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int SendD(IntPtr s, IntPtr buf, int len, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int SendToD(IntPtr s, IntPtr buf, int len, int flags, IntPtr to, int toLen);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int RecvFromD(IntPtr s, IntPtr buf, int len, int flags, IntPtr from, IntPtr fromLen);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int WsaSendD(IntPtr s, IntPtr bufs, uint count, IntPtr sent, uint flags, IntPtr ov, IntPtr completion);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int WsaRecvD(IntPtr s, IntPtr bufs, uint count, IntPtr recvd, IntPtr flags, IntPtr ov, IntPtr completion);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int WsaSendToD(IntPtr s, IntPtr bufs, uint count, IntPtr sent, uint flags, IntPtr to, int toLen, IntPtr ov, IntPtr completion);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int WsaRecvFromD(IntPtr s, IntPtr bufs, uint count, IntPtr recvd, IntPtr flags, IntPtr from, IntPtr fromLen, IntPtr ov, IntPtr completion);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int CloseD(IntPtr s);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int EncryptD(IntPtr ctx, uint qop, IntPtr desc, uint seq);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)] private delegate int DecryptD(IntPtr ctx, IntPtr desc, uint seq, IntPtr qop);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string name);

    private const int WouldBlock = 10035;
    private const uint SecBufferData = 1, SecBufferTypeMask = 0xFFFFFF;

    private sealed class Rec
    {
        public long T; public int Tid; public string Layer = "", Api = "", Dir = "", Note = "", Detail = "";
        public long Sock = -1; public string? Ctx, Peer; public int Size; public byte[]? Data;
    }

    private sealed class Peer { public string Text = ""; public bool Server; }

    private static readonly List<LocalHook> Hooks = new List<LocalHook>();      // kept for the process lifetime
    private static readonly List<Delegate> Detours = new List<Delegate>();
    private static readonly ConcurrentDictionary<long, Peer> Peers = new ConcurrentDictionary<long, Peer>();
    private static readonly HashSet<string> ServerEndpoints = new HashSet<string>(StringComparer.Ordinal);
    private static readonly Stopwatch Clock = new Stopwatch();
    private static readonly object InstallLock = new object();
    [ThreadStatic] private static bool _inside;

    private static int _pid;
    private static bool _installed;
    internal static bool IsInstalled => _installed;
    private static CaptureUploader? _uploader;

    private static ConnectD? _connect; private static WsaConnectD? _wsaConnect; private static SendD? _send, _recv; private static SendToD? _sendTo; private static RecvFromD? _recvFrom;
    private static WsaSendD? _wsaSend; private static WsaRecvD? _wsaRecv; private static WsaSendToD? _wsaSendTo; private static WsaRecvFromD? _wsaRecvFrom;
    private static CloseD? _close; private static EncryptD? _encrypt; private static DecryptD? _decrypt;

    /// <summary>Installs the hooks (once per process). <paramref name="ingestUrl"/> is the server URL that receives the records; a hook that cannot be installed is noted as a record and the others stay.</summary>
    public static void Install(string ingestUrl, string serverUrl)
    {
        lock (InstallLock)
        {
            if (_installed) return;
            _pid = Process.GetCurrentProcess().Id;
            _uploader = new CaptureUploader(ingestUrl, () => { _inside = true; NetRelay.MarkThread(); });   // the uploader's own HTTP traffic is never recorded
            Clock.Start();
            var exe = "";
            try { exe = Path.GetFileName(Process.GetCurrentProcess().MainModule!.FileName); } catch { }
            Enqueue(new Rec { Dir = "meta", Note = "net-tap-installed", Detail = exe });

            // the process is suspended: both libraries may not be loaded yet, and the server name is resolved before any hook is armed
            LoadLibraryW("ws2_32.dll"); LoadLibraryW("sspicli.dll");
            ResolveServer(serverUrl);

            Hook("ws2_32.dll", "connect", new ConnectD(Connect), out _connect);
            Hook("ws2_32.dll", "WSAConnect", new WsaConnectD(WsaConnect), out _wsaConnect);
            Hook("ws2_32.dll", "send", new SendD(Send), out _send);
            Hook("ws2_32.dll", "recv", new SendD(Recv), out _recv);
            Hook("ws2_32.dll", "sendto", new SendToD(SendTo), out _sendTo);
            Hook("ws2_32.dll", "recvfrom", new RecvFromD(RecvFrom), out _recvFrom);
            Hook("ws2_32.dll", "WSASend", new WsaSendD(WsaSend), out _wsaSend);
            Hook("ws2_32.dll", "WSARecv", new WsaRecvD(WsaRecv), out _wsaRecv);
            Hook("ws2_32.dll", "WSASendTo", new WsaSendToD(WsaSendTo), out _wsaSendTo);
            Hook("ws2_32.dll", "WSARecvFrom", new WsaRecvFromD(WsaRecvFrom), out _wsaRecvFrom);
            Hook("ws2_32.dll", "closesocket", new CloseD(Close), out _close);
            Hook("sspicli.dll", "EncryptMessage", new EncryptD(Encrypt), out _encrypt);
            Hook("sspicli.dll", "DecryptMessage", new DecryptD(Decrypt), out _decrypt);
            _installed = true;
        }
    }

    private static void Hook<T>(string module, string name, T detour, out T? real) where T : Delegate
    {
        real = null;
        try
        {
            var addr = LocalHook.GetProcAddress(module, name);
            var r = Marshal.GetDelegateForFunctionPointer<T>(addr);
            var h = LocalHook.Create(addr, NetThunk.Wrap(detour), null);
            h.ThreadACL.SetExclusiveACL(new[] { 0 });
            Hooks.Add(h); Detours.Add(detour);
            real = r;
        }
        catch (Exception ex) { Enqueue(new Rec { Dir = "meta", Note = "hook-failed", Api = name, Detail = ex.Message }); }
    }

    private static void ResolveServer(string serverUrl)
    {
        try
        {
            var u = new Uri(serverUrl);
            foreach (var a in Dns.GetHostAddresses(u.Host)) ServerEndpoints.Add(Endpoint(a, u.Port));
        }
        catch (Exception ex) { Enqueue(new Rec { Dir = "meta", Note = "server-not-resolved", Detail = ex.Message }); }
    }

    private static string Endpoint(IPAddress a, int port)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        return (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + a + "]" : a.ToString()) + ":" + port;
    }

    /// <summary>Marks the calling thread as the recorder's own: its calls are never recorded.</summary>
    internal static void MarkThread() { _inside = true; }

    /// <summary>Test hook: waits until the server acknowledged everything recorded so far.</summary>
    internal static bool Drain(int timeoutMs) => _uploader!.Flush(timeoutMs);

    // ------------------------------------------------------------------ record -> uploader

    private static void Enqueue(Rec r)
    {
        r.T = Clock.ElapsedMilliseconds; r.Tid = Environment.CurrentManagedThreadId;
        _uploader!.Enqueue(Format(r));
    }

    private static string Format(Rec r)
    {
        var sb = new StringBuilder(160 + (r.Data == null ? 0 : r.Data.Length * 4 / 3 + 8));
        sb.Append("{\"t\":").Append(r.T).Append(",\"pid\":").Append(_pid).Append(",\"tid\":").Append(r.Tid);
        if (r.Layer.Length > 0) sb.Append(",\"layer\":\"").Append(r.Layer).Append('"');
        if (r.Api.Length > 0) sb.Append(",\"api\":\"").Append(r.Api).Append('"');
        sb.Append(",\"dir\":\"").Append(r.Dir).Append('"');
        if (r.Sock >= 0) sb.Append(",\"sock\":").Append(r.Sock);
        if (r.Ctx != null) sb.Append(",\"ctx\":\"").Append(r.Ctx).Append('"');
        if (r.Peer != null) sb.Append(",\"peer\":\"").Append(Esc(r.Peer)).Append('"');
        if (r.Dir == "meta")
        {
            if (r.Note.Length > 0) sb.Append(",\"note\":\"").Append(Esc(r.Note)).Append('"');
            if (r.Detail.Length > 0) sb.Append(",\"detail\":\"").Append(Esc(r.Detail)).Append('"');
        }
        sb.Append(",\"size\":").Append(r.Size);
        if (r.Data != null) sb.Append(",\"b64\":\"").Append(Convert.ToBase64String(r.Data)).Append('"');
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string Esc(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ helpers

    private static string? ParseSockaddr(IntPtr p, int len)
    {
        if (p == IntPtr.Zero || len < 8) return null;
        var family = Marshal.ReadInt16(p);
        var port = (ushort)System.Net.IPAddress.NetworkToHostOrder(Marshal.ReadInt16(p, 2));
        if (family == 2) { var b = new byte[4]; Marshal.Copy(p + 4, b, 0, 4); return Endpoint(new IPAddress(b), port); }
        if (family == 23 && len >= 24) { var b = new byte[16]; Marshal.Copy(p + 8, b, 0, 16); return Endpoint(new IPAddress(b), port); }
        return null;
    }

    private static byte[] Copy(IntPtr p, int n)
    {
        var b = new byte[n];
        Marshal.Copy(p, b, 0, n);
        return b;
    }

    /// <summary>Concatenates the first <paramref name="total"/> bytes of a WSABUF array (ULONG len; PVOID buf at +pointer size; x64 16 bytes each, x86 8).</summary>
    private static byte[] Gather(IntPtr bufs, uint count, int total)
    {
        var b = new byte[total];
        var at = 0;
        for (var i = 0; i < count && at < b.Length; i++)
        {
            var len = Marshal.ReadInt32(bufs, i * WsaBufSize); var ptr = Marshal.ReadIntPtr(bufs, i * WsaBufSize + IntPtr.Size);
            var n = Math.Min(Math.Min(len, b.Length - at), int.MaxValue);
            if (n > 0 && ptr != IntPtr.Zero) { Marshal.Copy(ptr, b, at, n); at += n; }
        }
        return b;
    }

    private static readonly int WsaBufSize = IntPtr.Size * 2, SecBufSize = 8 + IntPtr.Size;

    private static bool IsServer(string? peer) => peer != null && ServerEndpoints.Contains(peer);

    private static void RecordSocket(string api, string dir, IntPtr s, string? addr, byte[] data, int size)
    {
        string? peer = addr;
        if (peer == null && Peers.TryGetValue((long)s, out var p)) { if (p.Server) return; peer = p.Text; }
        else if (IsServer(peer)) return;
        Enqueue(new Rec { Layer = "socket", Api = api, Dir = dir, Sock = (long)s, Peer = peer, Size = size, Data = data });
    }

    private static void Remember(IntPtr s, string? peer)
    {
        if (peer == null) return;
        Peers[(long)s] = new Peer { Text = peer, Server = IsServer(peer) };
    }

    // ------------------------------------------------------------------ detours: connect / close

    private static int Connect(IntPtr s, IntPtr name, int len)
    {
        if (_inside) return NetThunk.Keep(_connect!(s, name, len));
        _inside = true;
        try
        {
            var rc = _connect!(s, name, len); var err = Marshal.GetLastWin32Error();
            try { AfterConnect("connect", s, name, len, rc, err); } catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static int WsaConnect(IntPtr s, IntPtr name, int len, IntPtr cd, IntPtr ce, IntPtr sq, IntPtr gq)
    {
        if (_inside) return NetThunk.Keep(_wsaConnect!(s, name, len, cd, ce, sq, gq));
        _inside = true;
        try
        {
            var rc = _wsaConnect!(s, name, len, cd, ce, sq, gq); var err = Marshal.GetLastWin32Error();
            try { AfterConnect("connect", s, name, len, rc, err); } catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static void AfterConnect(string api, IntPtr s, IntPtr name, int len, int rc, int err)
    {
        if (rc != 0 && err != WouldBlock && err != 0) return;      // a non-blocking connect reports WSAEWOULDBLOCK and completes later
        var peer = ParseSockaddr(name, len);
        Remember(s, peer);
        if (IsServer(peer)) return;
        Enqueue(new Rec { Layer = "socket", Api = api, Dir = "meta", Sock = (long)s, Peer = peer });
    }

    private static int Close(IntPtr s)
    {
        if (_inside) return NetThunk.Keep(_close!(s));
        _inside = true;
        try { Peers.TryRemove((long)s, out _); } catch { }
        finally { _inside = false; }
        return NetThunk.Keep(_close!(s));
    }

    // ------------------------------------------------------------------ detours: plain socket calls

    private static int Send(IntPtr s, IntPtr buf, int len, int flags)
    {
        if (_inside || NetRelay.Emitting) return NetThunk.Keep(_send!(s, buf, len, flags));       // the relay's preamble is not the game's traffic
        _inside = true;
        try
        {
            var rc = _send!(s, buf, len, flags); var err = Marshal.GetLastWin32Error();
            try { if (rc > 0) RecordSocket("send", "send", s, null, Copy(buf, rc), rc); } catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static int Recv(IntPtr s, IntPtr buf, int len, int flags)
    {
        if (_inside) return NetThunk.Keep(_recv!(s, buf, len, flags));
        _inside = true;
        try
        {
            var rc = _recv!(s, buf, len, flags); var err = Marshal.GetLastWin32Error();
            try { if (rc > 0 && (flags & 2) == 0) RecordSocket("recv", "recv", s, null, Copy(buf, rc), rc); } catch { }   // MSG_PEEK (2) would record the same bytes twice
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static int SendTo(IntPtr s, IntPtr buf, int len, int flags, IntPtr to, int toLen)
    {
        if (_inside) return NetThunk.Keep(_sendTo!(s, buf, len, flags, to, toLen));
        _inside = true;
        try
        {
            var rc = _sendTo!(s, buf, len, flags, to, toLen); var err = Marshal.GetLastWin32Error();
            try { if (rc > 0) RecordSocket("sendto", "send", s, ParseSockaddr(to, toLen), Copy(buf, rc), rc); } catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static int RecvFrom(IntPtr s, IntPtr buf, int len, int flags, IntPtr from, IntPtr fromLen)
    {
        if (_inside) return NetThunk.Keep(_recvFrom!(s, buf, len, flags, from, fromLen));
        _inside = true;
        try
        {
            var rc = _recvFrom!(s, buf, len, flags, from, fromLen); var err = Marshal.GetLastWin32Error();
            try { if (rc > 0 && (flags & 2) == 0) RecordSocket("recvfrom", "recv", s, from != IntPtr.Zero && fromLen != IntPtr.Zero ? ParseSockaddr(from, Marshal.ReadInt32(fromLen)) : null, Copy(buf, rc), rc); } catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    // ------------------------------------------------------------------ detours: WSA* (synchronous completions only)

    private static int WsaSend(IntPtr s, IntPtr bufs, uint count, IntPtr sent, uint flags, IntPtr ov, IntPtr completion)
    {
        if (_inside) return NetThunk.Keep(_wsaSend!(s, bufs, count, sent, flags, ov, completion));
        _inside = true;
        try
        {
            var rc = _wsaSend!(s, bufs, count, sent, flags, ov, completion); var err = Marshal.GetLastWin32Error();
            try { if (rc == 0 && ov == IntPtr.Zero && sent != IntPtr.Zero) { var n = Marshal.ReadInt32(sent); if (n > 0) RecordSocket("send", "send", s, null, Gather(bufs, count, n), n); } } catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static int WsaRecv(IntPtr s, IntPtr bufs, uint count, IntPtr recvd, IntPtr flags, IntPtr ov, IntPtr completion)
    {
        if (_inside) return NetThunk.Keep(_wsaRecv!(s, bufs, count, recvd, flags, ov, completion));
        _inside = true;
        try
        {
            var peek = flags != IntPtr.Zero && (Marshal.ReadInt32(flags) & 2) != 0;
            var rc = _wsaRecv!(s, bufs, count, recvd, flags, ov, completion); var err = Marshal.GetLastWin32Error();
            try { if (rc == 0 && ov == IntPtr.Zero && !peek && recvd != IntPtr.Zero) { var n = Marshal.ReadInt32(recvd); if (n > 0) RecordSocket("recv", "recv", s, null, Gather(bufs, count, n), n); } } catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static int WsaSendTo(IntPtr s, IntPtr bufs, uint count, IntPtr sent, uint flags, IntPtr to, int toLen, IntPtr ov, IntPtr completion)
    {
        if (_inside) return NetThunk.Keep(_wsaSendTo!(s, bufs, count, sent, flags, to, toLen, ov, completion));
        _inside = true;
        try
        {
            var rc = _wsaSendTo!(s, bufs, count, sent, flags, to, toLen, ov, completion); var err = Marshal.GetLastWin32Error();
            try { if (rc == 0 && ov == IntPtr.Zero && sent != IntPtr.Zero) { var n = Marshal.ReadInt32(sent); if (n > 0) RecordSocket("sendto", "send", s, ParseSockaddr(to, toLen), Gather(bufs, count, n), n); } } catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    private static int WsaRecvFrom(IntPtr s, IntPtr bufs, uint count, IntPtr recvd, IntPtr flags, IntPtr from, IntPtr fromLen, IntPtr ov, IntPtr completion)
    {
        if (_inside) return NetThunk.Keep(_wsaRecvFrom!(s, bufs, count, recvd, flags, from, fromLen, ov, completion));
        _inside = true;
        try
        {
            var peek = flags != IntPtr.Zero && (Marshal.ReadInt32(flags) & 2) != 0;
            var rc = _wsaRecvFrom!(s, bufs, count, recvd, flags, from, fromLen, ov, completion); var err = Marshal.GetLastWin32Error();
            try
            {
                if (rc == 0 && ov == IntPtr.Zero && !peek && recvd != IntPtr.Zero)
                {
                    var n = Marshal.ReadInt32(recvd);
                    if (n > 0) RecordSocket("recvfrom", "recv", s, from != IntPtr.Zero && fromLen != IntPtr.Zero ? ParseSockaddr(from, Marshal.ReadInt32(fromLen)) : null, Gather(bufs, count, n), n);
                }
            }
            catch { }
            NetThunk.Error(err);
            return rc;
        }
        finally { _inside = false; }
    }

    // ------------------------------------------------------------------ detours: SChannel plaintext

    /// <summary>Concatenates the SECBUFFER_DATA buffers of a SecBufferDesc ({ULONG ver; ULONG count; PSecBuffer at +8}, SecBuffer {ULONG cb; ULONG type; PVOID pv at +8}, 16 bytes on x64, 12 on x86).</summary>
    private static byte[]? DataBuffers(IntPtr desc, out int size)
    {
        size = 0;
        if (desc == IntPtr.Zero) return null;
        var count = Marshal.ReadInt32(desc, 4); var arr = Marshal.ReadIntPtr(desc, 8);
        if (arr == IntPtr.Zero || count <= 0 || count > 64) return null;
        var ms = new MemoryStream();
        for (var i = 0; i < count; i++)
        {
            var cb = Marshal.ReadInt32(arr, i * SecBufSize); var type = (uint)Marshal.ReadInt32(arr, i * SecBufSize + 4); var pv = Marshal.ReadIntPtr(arr, i * SecBufSize + 8);
            if ((type & SecBufferTypeMask) != SecBufferData || pv == IntPtr.Zero || cb <= 0) continue;
            size += cb;
            var b = new byte[cb]; Marshal.Copy(pv, b, 0, cb); ms.Write(b, 0, cb);
        }
        return size == 0 ? null : ms.ToArray();
    }

    private static void RecordTls(string api, string dir, IntPtr ctx, IntPtr desc)
    {
        var data = DataBuffers(desc, out var size);
        if (data == null) return;
        Enqueue(new Rec { Layer = "tls", Api = api, Dir = dir, Ctx = ctx == IntPtr.Zero ? "0x0" : "0x" + Marshal.ReadIntPtr(ctx).ToInt64().ToString("x"), Size = size, Data = data });
    }

    private static int Encrypt(IntPtr ctx, uint qop, IntPtr desc, uint seq)
    {
        if (_inside) return _encrypt!(ctx, qop, desc, seq);
        _inside = true;
        try
        {
            try { RecordTls("encrypt", "send", ctx, desc); } catch { }       // the plaintext is replaced by the ciphertext in place
            return _encrypt!(ctx, qop, desc, seq);
        }
        finally { _inside = false; }
    }

    private static int Decrypt(IntPtr ctx, IntPtr desc, uint seq, IntPtr qop)
    {
        if (_inside) return _decrypt!(ctx, desc, seq, qop);
        _inside = true;
        try
        {
            var rc = _decrypt!(ctx, desc, seq, qop);
            if (rc == 0) { try { RecordTls("decrypt", "recv", ctx, desc); } catch { } }
            return rc;
        }
        finally { _inside = false; }
    }
}
