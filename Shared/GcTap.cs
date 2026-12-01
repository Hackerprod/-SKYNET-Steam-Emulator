using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using EasyHook;

namespace SKYNET.Capture;

/// <summary>
/// Read-only recorder of the game coordinator traffic of a process that runs against the real Steam client.
/// Wraps the send and retrieve methods of the process's own ISteamGameCoordinator and hands every message, already decrypted by Steam,
/// to a sink as one JSON line (the injected hook sends it to the server, the developer CLI appends it to a file); the original methods always run and their results are untouched.
/// Record: {"t":ms,"dir":"send|recv|meta","type":N,"proto":bool,"size":N,"b64":"..."[,"note":"..."]}
/// where b64 is the exact buffer handed to / received from the interface (8-byte or 18-byte GC header + protobuf body).
/// Compiled into every assembly that records (the injected hook of the client and the developer CLI's hook exe), so the record format has a single writer.
/// This is not an EasyHook entry point: the owning assembly's own entry point creates it and keeps it alive for the lifetime of the process.
/// </summary>
internal sealed class GcTap
{
    private readonly Action<string> _sink;
    private readonly DateTime _start = DateTime.UtcNow;
    private readonly List<LocalHook> _hooks = new List<LocalHook>();
    private SendDelegate? _origSend;
    private RetrieveDelegate? _origRetrieve;
    private bool _hooked;

    /// <param name="sink">Receives each record as a complete JSON line ending in a line break; it must not block, it is called on the game's threads.</param>
    public GcTap(Action<string> sink) { _sink = sink; }

    /// <summary>Records the hook-loaded marker, lets the suspended process run, then polls until the interface can be resolved and wrapped once. Never returns; the process ending ends the thread.</summary>
    public void Run()
    {
        try { Write("meta", 0, 0, IntPtr.Zero, 0, "hook-loaded"); } catch { }
        try { RemoteHooking.WakeUpProcess(); } catch { }

        // The Steam API module loads and initialises well after process start; poll until the interface can be resolved.
        while (true)
        {
            try
            {
                if (!_hooked) TryHook();
            }
            catch (Exception ex) { try { Write("meta", 0, 0, IntPtr.Zero, 0, "hook-error: " + ex.Message); } catch { } }
            Thread.Sleep(250);
        }
    }

    private void TryHook()
    {
        var api = GetModuleHandle("steam_api64.dll");
        if (api == IntPtr.Zero) return;
        var getUser = GetProcAddress(api, "SteamAPI_GetHSteamUser");
        var find = GetProcAddress(api, "SteamInternal_FindOrCreateUserInterface");
        if (getUser == IntPtr.Zero || find == IntPtr.Zero) return;

        var user = Marshal.GetDelegateForFunctionPointer<GetUserDelegate>(getUser)();
        if (user == 0) return;
        var iface = Marshal.GetDelegateForFunctionPointer<FindDelegate>(find)(user, "SteamGameCoordinator001");
        if (iface == IntPtr.Zero) return;
        Wrap(iface);
    }

    /// <summary>Reads the original send (slot 0) and retrieve (slot 2) methods from the interface object and installs the two detours.</summary>
    internal void Wrap(IntPtr iface)
    {
        var (pSend, pRetrieve) = Bind(iface);
        var hSend = LocalHook.Create(pSend, new SendDelegate(SendDetour), this);
        hSend.ThreadACL.SetExclusiveACL(new int[0]);
        var hRecv = LocalHook.Create(pRetrieve, new RetrieveDelegate(RetrieveDetour), this);
        hRecv.ThreadACL.SetExclusiveACL(new int[0]);
        _hooks.Add(hSend);
        _hooks.Add(hRecv);
        _hooked = true;
        Write("meta", 0, 0, IntPtr.Zero, 0, "gc-interface-hooked");
    }

    /// <summary>Captures the original methods without patching anything (the detours then call straight through).</summary>
    internal (IntPtr send, IntPtr retrieve) Bind(IntPtr iface)
    {
        var vtable = Marshal.ReadIntPtr(iface);
        var pSend = Marshal.ReadIntPtr(vtable, 0 * IntPtr.Size);
        var pRetrieve = Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size);
        _origSend = Marshal.GetDelegateForFunctionPointer<SendDelegate>(pSend);
        _origRetrieve = Marshal.GetDelegateForFunctionPointer<RetrieveDelegate>(pRetrieve);
        return (pSend, pRetrieve);
    }

    internal int SendDetour(IntPtr self, uint type, IntPtr data, uint size)
    {
        try { Write("send", type & 0x7FFFFFFF, (type & 0x80000000) != 0 ? 1 : 0, data, size, null); } catch { }
        return _origSend!(self, type, data, size);
    }

    internal int RetrieveDetour(IntPtr self, ref uint type, IntPtr dest, uint destSize, ref uint size)
    {
        var result = _origRetrieve!(self, ref type, dest, destSize, ref size);
        if (result == 0)
        {
            try { Write("recv", type & 0x7FFFFFFF, (type & 0x80000000) != 0 ? 1 : 0, dest, size, null); } catch { }
        }
        return result;
    }

    private void Write(string dir, uint type, int proto, IntPtr data, uint size, string? note)
    {
        byte[]? bytes = null;
        if (data != IntPtr.Zero && size > 0) { bytes = new byte[size]; Marshal.Copy(data, bytes, 0, (int)size); }
        _sink(Record((long)(DateTime.UtcNow - _start).TotalMilliseconds, dir, type, proto == 1, bytes, size, note));
    }

    /// <summary>The one writer of a record line (a complete JSON object ending in a line break); b64 is left out when there are no bytes.</summary>
    internal static string Record(long t, string dir, uint type, bool proto, byte[]? bytes, uint size, string? note)
    {
        var sb = new StringBuilder(128 + (int)size * 2);
        sb.Append("{\"t\":").Append(t)
          .Append(",\"dir\":\"").Append(dir).Append("\",\"type\":").Append(type)
          .Append(",\"proto\":").Append(proto ? "true" : "false")
          .Append(",\"size\":").Append(size);
        if (bytes != null && size > 0) sb.Append(",\"b64\":\"").Append(Convert.ToBase64String(bytes, 0, (int)size)).Append('"');
        if (note != null) sb.Append(",\"note\":\"").Append(note.Replace("\\", "\\\\").Replace("\"", "'")).Append('"');
        sb.Append("}\n");
        return sb.ToString();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetUserDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] private delegate IntPtr FindDelegate(int user, string version);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int SendDelegate(IntPtr self, uint type, IntPtr data, uint size);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int RetrieveDelegate(IntPtr self, ref uint type, IntPtr dest, uint destSize, ref uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
}
