using SKYNET.Iface;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamUser voice overrides (plus the session, identity and ticket overrides), following the legacy AudioManager:
/// the microphone is captured with winmm waveIn (default device, 48 kHz, 16 bit, mono) into a ring of 20 ms buffers; "compressed" voice
/// is the raw PCM (no codec: DecompressVoice is a copy) and it never travels through SKYNET, the game sends it over its own network.
/// Capture is driven by the driver; the game thread only polls the completed buffers (never blocks).
/// </summary>
internal static class SteamUser
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "GetAuthSessionTicket": return (o, r) => Auth.GetTicket((IntPtr)r[1], (int)r[2], (IntPtr)r[3], false);
            case "BeginAuthSession": return (o, r) => Auth.Begin((IntPtr)r[1], (int)r[2], (ulong)r[3], false);
            case "EndAuthSession": return (o, r) => { Auth.End((ulong)r[1], false); return 0; };
            case "CancelAuthTicket": return (o, r) => { Auth.Cancel((uint)r[1], false); return 0; };
            case "GetSteamID": return (o, r) => { Marshal.WriteInt64((IntPtr)r[1], (long)(Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId)); return r[1]; };
            case "BLoggedOn": return (o, r) => 1;
            case "GetHSteamUser": return (o, r) => o.Gs ? SteamClientShim.GsHandle : Hub.ClientUser;
            case "GetUserDataFolder": return (o, r) => RemoteStorage.GetUserDataFolder(r);
            case "StartVoiceRecording": return (o, r) => StartVoiceRecording();
            case "StopVoiceRecording": return (o, r) => StopVoiceRecording();
            case "GetAvailableVoice": return (o, r) => GetAvailableVoice(r);
            case "GetVoice": return (o, r) => GetVoice(r);
            case "DecompressVoice": return (o, r) => DecompressVoice(r);
            case "GetVoiceOptimalSampleRate": return (o, r) => GetVoiceOptimalSampleRate();
            // the game-connection blob is a session ticket: only the blob and its size are read, the other parameters differ between versions
            case "InitiateGameConnection": case "InitiateGameConnection_DEPRECATED": return (o, r) => Auth.TicketBlob((IntPtr)r[1], (int)r[2]);
            case "AdvertiseGame": return (o, r) => AdvertiseGame((ulong)r[1], (uint)r[2], (ushort)r[3]);
            case "RequestEncryptedAppTicket": return (o, r) => RequestEncryptedAppTicket((IntPtr)r[1], (int)r[2], o.Gs);
            case "GetEncryptedAppTicket": return (o, r) => GetEncryptedAppTicket((IntPtr)r[1], (int)r[2], (IntPtr)r[3]);
            case "GetPlayerSteamLevel": return (o, r) => Math.Max(0, Srv.PlayerLevel);
            case "BIsPhoneVerified": return (o, r) => 1;
            case "GetDurationControl": return (o, r) => GetDurationControl(o.Gs);
            case "BSetDurationControlOnlineState": return (o, r) => (int)r[1] >= 1 && (int)r[1] <= 3 ? 1 : 0;   // Offline, Online, OnlineHighPri; 0 is Invalid
            case "GetAuthTicketForWebApi": return (o, r) => 1;   // the legacy answered "a ticket" with handle 1 (no GetTicketForWebApiResponse_t follows)
        }
        return null;
    }

    // ---- advertised game server, encrypted app ticket, duration control ----

    /// <summary>void AdvertiseGame(CSteamID server, uint32 ip, uint16 port): the server publishes it as the game this user is in (fire and forget).</summary>
    private static long AdvertiseGame(ulong server, uint ip, ushort port)
    {
        ThreadPool.QueueUserWorkItem(_ => { Srv.Call("PUT", "api/presence/game-server", new Dictionary<string, object> { ["SteamId"] = server, ["Ip"] = ip, ["Port"] = (int)port }, 5000, out var st); Log.W("AdvertiseGame server=" + server + " status=" + st); });
        return 0;
    }

    private const int EncOk = 1, EncNoConnection = 3, EncInvalidParam = 8, EncLimit = 25, EncDuplicate = 29, EncCorrupt = 53;   // EResult
    private static readonly object EncGate = new object();
    private static bool _encPending;
    private static DateTime _encLast = DateTime.MinValue;
    private static byte[] _encTicket = new byte[0];

    /// <summary>SteamAPICall_t RequestEncryptedAppTicket(void* data, int cb): EncryptedAppTicketResponse_t (154). Invalid arguments, a request in flight and a request within 60 s of the previous one complete at once.</summary>
    private static long RequestEncryptedAppTicket(IntPtr data, int cb, bool gs)
    {
        var call = Hub.NewCall(gs);
        void Done(int result) => Hub.CompleteCall(call, 154, BitConverter.GetBytes(result));
        if (cb < 0 || cb > 65536 || (cb > 0 && data == IntPtr.Zero)) { Done(EncInvalidParam); return (long)call; }
        lock (EncGate)
        {
            if (_encPending) { Done(EncDuplicate); return (long)call; }
            if (DateTime.UtcNow - _encLast < TimeSpan.FromSeconds(60)) { Done(EncLimit); return (long)call; }
            _encPending = true; _encLast = DateTime.UtcNow;
        }
        var user = new byte[cb];
        if (cb > 0) Marshal.Copy(data, user, 0, cb);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var result = EncNoConnection; byte[]? ticket = null;
            try
            {
                var t = Srv.Call("POST", "api/auth/tickets/encrypted", new Dictionary<string, object> { ["AppId"] = Srv.C.AppId, ["UserDataBase64"] = Convert.ToBase64String(user) }, 8000, out var st);
                var o = t == null || st / 100 != 2 ? null : J.Parse(t);
                if (o != null)
                {
                    result = J.I(o, "Result");
                    if (result == EncOk) { try { ticket = Convert.FromBase64String(J.S(o, "TicketBase64")); } catch (FormatException) { } if (ticket == null || ticket.Length == 0) result = EncCorrupt; }
                }
            }
            catch (Exception ex) { Log.W("RequestEncryptedAppTicket: " + ex.Message); }
            finally { lock (EncGate) { if (result == EncOk && ticket != null) _encTicket = ticket; _encPending = false; } }
            Done(result);
        });
        return (long)call;
    }

    /// <summary>bool GetEncryptedAppTicket(void* ticket, int cbMax, uint32* pcb): the size is written first; false when there is no ticket or the buffer is too small.</summary>
    private static long GetEncryptedAppTicket(IntPtr buf, int max, IntPtr pcb)
    {
        if (pcb == IntPtr.Zero) return 0;
        byte[] t; lock (EncGate) t = _encTicket;
        Marshal.WriteInt32(pcb, t.Length);
        if (t.Length == 0 || buf == IntPtr.Zero || max < t.Length) return 0;
        Marshal.Copy(t, 0, buf, t.Length);
        return 1;
    }

    /// <summary>SteamAPICall_t GetDurationControl(): DurationControl_t (167, 32 bytes) with duration control not applicable.</summary>
    private static long GetDurationControl(bool gs)
    {
        var call = Hub.NewCall(gs);
        Hub.CompleteCall(call, 167, N.Struct(32, b => { N.W32(b, 0, 1); N.W32(b, 4, (int)Srv.C.ReportedAppId); N.W32(b, 16, 1); }));   // eResult OK, appid, applicable 0, progress Full (1), notification None, no time counted
        return (long)call;
    }

    private const int Rate = 48000, Chunk = Rate / 50 * 2, Buffers = 16, Cap = Rate * 2 * 2, HdrSize = 48;   // 20 ms of s16 mono, 16 buffers, 2 s of backlog, sizeof(WAVEHDR) x64
    private const int Ok = 0, NotRecording = 2, NoData = 3;                                                   // EVoiceResult

    [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr h, uint dev, IntPtr fmt, IntPtr cb, IntPtr inst, uint flags);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr h);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr h);

    private static readonly object L = new object();
    private static readonly List<byte> Pcm = new List<byte>();
    private static IntPtr _dev;
    private static readonly IntPtr[] Hdr = new IntPtr[Buffers];   // WAVEHDR: lpData@0 dwBufferLength@8 dwBytesRecorded@12 dwFlags@24 (WHDR_DONE = 1)
    private static bool _rec;
    private static int _next;   // header the driver completes next

    public static long StartVoiceRecording()
    {
        lock (L)
        {
            if (_rec) return 0;
            try
            {
                if (_dev == IntPtr.Zero && !Open()) return 0;
                Pump(false);   // requeue what a previous Stop returned, discarding stale audio
                Pcm.Clear();
                _rec = waveInStart(_dev) == 0;
            }
            catch (Exception e) { Log.W("StartVoiceRecording failed: " + e.GetType().Name + ": " + e.Message); }
            Log.W("StartVoiceRecording = " + _rec);
        }
        return 0;
    }

    public static long StopVoiceRecording()
    {
        lock (L)
        {
            if (_rec) try { waveInReset(_dev); } catch { }
            _rec = false;
            Pcm.Clear();
        }
        return 0;
    }

    /// <summary>EVoiceResult GetAvailableVoice(uint32* pcbCompressed, uint32* pcbUncompressed[, uint32 rate]): both sizes are the PCM backlog.</summary>
    public static long GetAvailableVoice(long[] r)
    {
        uint n = 0;
        lock (L)
        {
            if (!_rec) { W32(r[1], 0); W32(r[2], 0); return NotRecording; }
            Pump(true);
            n = (uint)Pcm.Count;
        }
        W32(r[1], n); W32(r[2], n);
        return n == 0 ? NoData : Ok;
    }

    /// <summary>EVoiceResult GetVoice(bool wantComp, void* dst, uint32 cb, uint32* written, bool wantUncomp, void* udst, uint32 ucb, uint32* uwritten[, uint32 rate]).</summary>
    public static long GetVoice(long[] r)
    {
        bool comp = (byte)r[1] != 0, unc = (byte)r[5] != 0;
        uint cb = (uint)r[3], ucb = (uint)r[7], nc = 0, nu = 0;
        byte[] b;
        lock (L)
        {
            if (!_rec) { W32(r[4], 0); W32(r[8], 0); return NotRecording; }
            Pump(true);
            var max = Math.Max(comp ? cb : 0, unc ? ucb : 0);
            var take = (int)Math.Min(max, (uint)Pcm.Count);
            if (take == 0) { W32(r[4], 0); W32(r[8], 0); return NoData; }
            b = Pcm.GetRange(0, take).ToArray();
            Pcm.RemoveRange(0, take);
        }
        if (comp && r[2] != 0) { nc = Math.Min(cb, (uint)b.Length); Marshal.Copy(b, 0, (IntPtr)r[2], (int)nc); }
        if (unc && r[6] != 0) { nu = Math.Min(ucb, (uint)b.Length); Marshal.Copy(b, 0, (IntPtr)r[6], (int)nu); }
        W32(r[4], nc); W32(r[8], nu);
        return Ok;
    }

    /// <summary>EVoiceResult DecompressVoice(const void* comp, uint32 cb, void* dst, uint32 cbDst, uint32* written[, uint32 rate]): the stream is raw PCM, so a copy.</summary>
    public static long DecompressVoice(long[] r)
    {
        uint n = Math.Min((uint)r[2], (uint)r[4]);
        if (n == 0 || r[1] == 0 || r[3] == 0) { W32(r[5], 0); return NoData; }
        var b = new byte[n];
        Marshal.Copy((IntPtr)r[1], b, 0, (int)n);
        Marshal.Copy(b, 0, (IntPtr)r[3], (int)n);
        W32(r[5], n);
        return Ok;
    }

    public static long GetVoiceOptimalSampleRate() => Rate;

    private static void W32(long p, uint v) { if (p != 0) Marshal.WriteInt32((IntPtr)p, unchecked((int)v)); }

    private static bool Open()
    {
        var f = Marshal.AllocHGlobal(18);   // WAVEFORMATEX: PCM, 1 channel, 48000 Hz, 96000 B/s, align 2, 16 bit
        try
        {
            Marshal.WriteInt16(f, 0, 1); Marshal.WriteInt16(f, 2, 1); Marshal.WriteInt32(f, 4, Rate); Marshal.WriteInt32(f, 8, Rate * 2);
            Marshal.WriteInt16(f, 12, 2); Marshal.WriteInt16(f, 14, 16); Marshal.WriteInt16(f, 16, 0);
            var rc = waveInOpen(out var h, 0xFFFFFFFF, f, IntPtr.Zero, IntPtr.Zero, 0);   // WAVE_MAPPER, CALLBACK_NULL: completed buffers are polled
            if (rc != 0) { Log.W("waveInOpen failed: " + rc); return false; }
            for (int i = 0; i < Buffers; i++)
            {
                var hd = Marshal.AllocHGlobal(HdrSize + Chunk);
                for (int o = 0; o < HdrSize; o += 8) Marshal.WriteInt64(hd, o, 0);
                Marshal.WriteInt64(hd, 0, (long)(hd + HdrSize)); Marshal.WriteInt32(hd, 8, Chunk);
                Hdr[i] = hd;
                if (waveInPrepareHeader(h, hd, HdrSize) != 0) { Log.W("waveInPrepareHeader failed"); return false; }
                waveInAddBuffer(h, hd, HdrSize);
            }
            _dev = h;
            Log.W("voice capture opened (default device, " + Rate + " Hz, 16 bit, mono)");
            return true;
        }
        finally { Marshal.FreeHGlobal(f); }
    }

    /// <summary>Moves the completed buffers (WHDR_DONE) into the backlog (when keep) and queues them again, in header order (= recording order).</summary>
    private static void Pump(bool keep)
    {
        if (_dev == IntPtr.Zero) return;
        for (int k = 0; k < Buffers; k++)
        {
            var hd = Hdr[_next];
            if ((Marshal.ReadInt32(hd, 24) & 1) == 0) break;
            _next = (_next + 1) % Buffers;
            var n = Math.Min(Marshal.ReadInt32(hd, 12), Chunk);
            if (keep && n > 0) { var b = new byte[n]; Marshal.Copy(hd + HdrSize, b, 0, n); Pcm.AddRange(b); }
            Marshal.WriteInt32(hd, 12, 0); Marshal.WriteInt32(hd, 24, Marshal.ReadInt32(hd, 24) & ~1);
            waveInAddBuffer(_dev, hd, HdrSize);
        }
        if (Pcm.Count > Cap) Pcm.RemoveRange(0, Pcm.Count - Cap);
    }
}
