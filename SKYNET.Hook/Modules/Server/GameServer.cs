using SKYNET.Iface;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamGameServer overrides for the dedicated server, talking to the api/gameservers/* endpoints of the server. State changes are sent from one worker thread (never on the game's thread).
/// </summary>
internal static class Gs
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var m = row.Name;
        if (m == "InitGameServer")
        {   // the original SteamInternal_GameServer_Init_V2 / SteamGameServer_Init ends here (011-015 only); the parameters are bound by name
            var iIp = Array.IndexOf(row.ParamNames, "unIP"); var iGp = Array.IndexOf(row.ParamNames, "usGamePort");
            var iQp = Array.IndexOf(row.ParamNames, "usQueryPort"); var iVer = Array.IndexOf(row.ParamNames, "pchVersionString");
            if (iIp < 0 || iGp < 0 || iQp < 0 || iVer < 0) Log.W(DiagMarkers.ShimWarn + " ISteamGameServer.InitGameServer: parameters unIP/usGamePort/usQueryPort/pchVersionString not found by name in the spec (" + string.Join(",", row.ParamNames) + "): the server will NOT register");
            else
                return (o, r) =>
                {
                    var ver = N.ReadStr(r[1 + iVer]);
                    Log.W("ISteamGameServer.InitGameServer ip=" + (uint)r[1 + iIp] + " port=" + (ushort)r[1 + iGp] + " query=" + (ushort)r[1 + iQp] + " version=" + ver);
                    Init((uint)r[1 + iIp], (ushort)r[1 + iGp], (ushort)r[1 + iQp], ver);
                    return 1;
                };
        }
        if (m == "LogOn")
        {   // 0 parameters (v002..010: anonymous), (account, password) (v011: no token), (token) (v012+): never read a register the version does not have
            var n = row.ParamNames.Length;
            return (o, r) => n == 0 ? LogOn("", true) : LogOn(n == 1 ? S(r, 1) : "", false);
        }
        if (m == "SendUserConnectAndAuthenticate" && row.ParamNames.Length == 4 && row.ParamNames[0] == "steamIDUser")
            return (o, r) => ConnectAndAuthenticate(new[] { r[0], r[2], r[3], r[4], 0L }, (ulong)r[1]);   // v004: void (steamID, ipClient, blob, size)
        return Handled.Contains(m) ? (o, r) => Dispatch(m, r) : null;
    }

    private static readonly object L = new object();
    private static readonly Dictionary<string, string> _kv = new Dictionary<string, string>(StringComparer.Ordinal);
    private static string _product = "", _desc = "", _modDir = "", _name = "", _map = "", _specName = "", _tags = "", _data = "", _region = "", _version = "";
    private static bool _dedicated, _password, _logged, _anonymous = true, _advertise = true;
    private static int _max, _bots, _port, _query;
    private static uint _specPort, _ip, _flags;
    private static uint _appId => Srv.C.AppId;
    private static ulong _steamId;
    private static readonly HashSet<ulong> Issued = new HashSet<ulong>();   // every id this process has handed out as its game-server id (the server may reassign it after the register round trip)
    private static string _token = "";
    private static readonly ConcurrentQueue<Action> Work = new ConcurrentQueue<Action>();
    private static readonly AutoResetEvent Signal = new AutoResetEvent(false);
    private static int _started;
    private static Timer? _beat;
    public static readonly ConcurrentDictionary<ulong, string> Players = new ConcurrentDictionary<ulong, string>();

    public static bool LoggedOn => _logged;

    public static ulong SteamId
    {
        get
        {
            lock (L)
            {
                if (_steamId == 0)
                {
                    // anonymous game server id (universe 1, type 3 GameServer, instance 1); the server hands out the canonical one on logon
                    var acct = (ulong)(Environment.TickCount & 0x7FFFFFFF) | 1UL;
                    _steamId = (1UL << 56) | (3UL << 52) | (1UL << 32) | acct;
                }
                Issued.Add(_steamId);
                return _steamId;
            }
        }
    }

    /// <summary>True when the id is (or was) the game-server id of this process: a connection to it never leaves the process.</summary>
    public static bool OwnsId(ulong id) { lock (L) return id != 0 && Issued.Contains(id); }

    /// <summary>Public IPv4 (host order) and game port this server registered with (what a connection to it reports as its remote address).</summary>
    public static (uint Ip, ushort Port) Endpoint { get { lock (L) return (_ip, (ushort)_port); } }

    /// <summary>The state the server stores for this game server (what the browser lists), or null while it is not logged on or not advertised.</summary>
    public static Dictionary<string, object>? Listed()
    {
        lock (L) { if (!_logged || !_advertise) return null; }
        var d = Dto();
        d["Players"] = Players.Select(p => (object)new Dictionary<string, object> { ["SteamId"] = p.Key, ["Name"] = p.Value }).ToList();
        return d;
    }

    private static void Enqueue(string what, Action a)
    {
        Work.Enqueue(() => { try { a(); } catch (Exception ex) { Log.W("GS " + what + ": " + ex.Message); } });
        if (Interlocked.Exchange(ref _started, 1) == 0) new Thread(Loop) { IsBackground = true, Name = "skynet-gs" }.Start();
        Signal.Set();
    }

    private static void Loop()
    {
        while (true)
        {
            Signal.WaitOne(500);
            while (Work.TryDequeue(out var a)) a();
        }
    }

    private static Dictionary<string, object> Dto()
    {
        lock (L)
        {
            return new Dictionary<string, object>
            {
                ["SteamId"] = SteamId, ["AppId"] = _appId, ["IP"] = _ip, ["Port"] = _port, ["QueryPort"] = _query, ["Flags"] = _flags,
                ["Secure"] = 0, ["VersionString"] = _version, ["Product"] = _product, ["Description"] = _desc, ["ModDir"] = _modDir,
                ["Dedicated"] = _dedicated, ["MaxPlayers"] = _max, ["BotPlayers"] = _bots, ["ServerName"] = _name, ["MapName"] = _map,
                ["PasswordProtected"] = _password, ["SpectatorPort"] = _specPort, ["SpectatorServerName"] = _specName,
                ["GameTags"] = _tags, ["GameData"] = _data, ["Region"] = _region, ["LoggedOn"] = _logged, ["AdvertiseActive"] = _advertise,
                ["KeyValues"] = new Dictionary<string, string>(_kv),
            };
        }
    }

    private static void ApplyResult(object? o)
    {
        if (o == null) return;
        var id = J.U64(o, "SteamId"); var ip = (uint)J.U64(o, "PublicIP");
        lock (L) { if (id != 0) { _steamId = id; Issued.Add(id); } if (ip != 0) _ip = ip; }
        Log.W("GS server result steamId=" + id + " publicIp=" + ip);
    }

    private static void Sync()
    {
        if (!_logged) return;
        Enqueue("state", () => { Srv.Send("PUT", "api/gameservers/state", Dto(), 5000, out _); });
    }

    private static string S(long[] r, int i) => N.ReadStr(r[i]);

    private static long Set(Action a) { a(); Sync(); return 0; }

    public static readonly HashSet<string> Handled = new HashSet<string>
    {
        "SetProduct", "SetGameDescription", "SetModDir", "SetDedicatedServer", "SetMaxPlayerCount", "SetBotPlayerCount", "SetServerName",
        "SetMapName", "SetPasswordProtected", "SetSpectatorPort", "SetSpectatorServerName", "SetGameTags", "SetGameData", "SetRegion",
        "ClearAllKeyValues", "SetKeyValue", "SetAdvertiseServerActive", "LogOn", "LogOnAnonymous", "LogOff", "BLoggedOn", "BSecure",
        "WasRestartRequested", "GetSteamID", "CreateUnauthenticatedUserConnection", "SendUserConnectAndAuthenticate",
        "SendUserConnectAndAuthenticate_DEPRECATED", "SendUserDisconnect", "SendUserDisconnect_DEPRECATED", "BUpdateUserData",
        "GetAuthSessionTicket", "BeginAuthSession", "EndAuthSession", "CancelAuthTicket", "UserHasLicenseForApp", "RequestUserGroupStatus",
        "HandleIncomingPacket", "GetNextOutgoingPacket", "EnableHeartbeats", "SetHeartbeatInterval", "ForceHeartbeat", "GetPublicIP", "GetPublicIP_old",
    };

    public static long Dispatch(string m, long[] r)
    {
        switch (m)
        {
            case "SetProduct": return Set(() => _product = S(r, 1));
            case "SetGameDescription": return Set(() => _desc = S(r, 1));
            case "SetModDir": return Set(() => _modDir = S(r, 1));
            case "SetDedicatedServer": return Set(() => _dedicated = (r[1] & 0xFF) != 0);
            case "SetMaxPlayerCount": return Set(() => _max = (int)r[1]);
            case "SetBotPlayerCount": return Set(() => _bots = (int)r[1]);
            case "SetServerName": return Set(() => _name = S(r, 1));
            case "SetMapName": return Set(() => _map = S(r, 1));
            case "SetPasswordProtected": return Set(() => _password = (r[1] & 0xFF) != 0);
            case "SetSpectatorPort": return Set(() => _specPort = (ushort)r[1]);
            case "SetSpectatorServerName": return Set(() => _specName = S(r, 1));
            case "SetGameTags": return Set(() => _tags = S(r, 1));
            case "SetGameData": return Set(() => _data = S(r, 1));
            case "SetRegion": return Set(() => _region = S(r, 1));
            case "ClearAllKeyValues": return Set(() => _kv.Clear());
            case "SetKeyValue": return Set(() => { var k = S(r, 1); if (!string.IsNullOrWhiteSpace(k)) _kv[k] = S(r, 2); });
            case "SetAdvertiseServerActive": return Set(() => _advertise = (r[1] & 0xFF) != 0);
            case "LogOn": return LogOn(S(r, 1), false);
            case "LogOnAnonymous": return LogOn("", true);
            case "LogOff": return LogOff();
            case "BLoggedOn": return _logged ? 1 : 0;
            case "BSecure": return 0;
            case "WasRestartRequested": return 0;
            case "GetSteamID": Marshal.WriteInt64((IntPtr)r[1], (long)SteamId); return r[1];
            case "CreateUnauthenticatedUserConnection":
            {
                var id = (1UL << 56) | (1UL << 52) | (1UL << 32) | (uint)(Environment.TickCount & 0x7FFFFFFF);   // unauthenticated user instance
                Marshal.WriteInt64((IntPtr)r[1], (long)id); Players[id] = ""; return r[1];
            }
            case "SendUserConnectAndAuthenticate": case "SendUserConnectAndAuthenticate_DEPRECATED": return ConnectAndAuthenticate(r);
            case "SendUserDisconnect": case "SendUserDisconnect_DEPRECATED": return Disconnect((ulong)r[1]);
            case "BUpdateUserData": return UpdateUser((ulong)r[1], S(r, 2), (uint)r[3]);
            case "GetAuthSessionTicket": return Auth.GetTicket((IntPtr)r[1], (int)r[2], (IntPtr)r[3], true);
            case "BeginAuthSession": return Auth.Begin((IntPtr)r[1], (int)r[2], (ulong)r[3], true);
            case "EndAuthSession": Auth.End((ulong)r[1], true); return 0;
            case "CancelAuthTicket": Auth.Cancel((uint)r[1], true); return 0;
            case "UserHasLicenseForApp": return 0;   // k_EUserHasLicenseResultHasLicense
            case "RequestUserGroupStatus": case "HandleIncomingPacket": case "GetNextOutgoingPacket": return 0;   // no GSClientGroupStatus_t is ever posted; no packets are handled
            case "EnableHeartbeats": case "SetHeartbeatInterval": case "ForceHeartbeat": return 0;
            case "GetPublicIP_old": lock (L) return _ip;   // uint32 return of the old versions (host order)
            case "GetPublicIP":
            {
                // SteamIPAddress_t returned through the hidden pointer: ipv4 @0 (host order), zero padding, type @16 (0 = IPv4)
                uint ip; lock (L) ip = _ip;
                var d = (IntPtr)r[1];
                Marshal.WriteInt32(d, 0, unchecked((int)ip)); Marshal.WriteInt32(d, 4, 0); Marshal.WriteInt64(d, 8, 0); Marshal.WriteInt32(d, 16, 0);
                return r[1];
            }
        }
        return long.MinValue;   // not handled: caller falls back to the default (logging) slot
    }

    private static long LogOn(string token, bool anonymous)
    {
        Log.W("GS LogOn anonymous=" + anonymous);
        lock (L) { _token = token; _anonymous = anonymous; _logged = true; }
        Session.Start();
        Enqueue("logon", () =>
        {
            if (!Srv.EnsureSession(6000)) { Log.W("GS logon: no session"); return; }
            var body = new Dictionary<string, object> { ["Server"] = Dto(), ["Token"] = token, ["Anonymous"] = anonymous };
            var t = Srv.Send("POST", "api/gameservers/logon", body, 8000, out var st);
            Log.W("GS POST api/gameservers/logon status=" + st);
            ApplyResult(t == null ? null : J.Parse(t));
            Sync();
        });
        _beat?.Dispose();
        _beat = new Timer(_ => Enqueue("heartbeat", Heartbeat), null, 15000, 15000);
        Hub.Post(101, new byte[8], true);                 // SteamServersConnected_t
        Hub.Post(115, new byte[8], true);                 // GSPolicyResponse_t { secure = 0 }
        return 0;
    }

    private static void Heartbeat()
    {
        if (!_logged || !Srv.HasSession) return;
        Srv.Send("POST", "api/gameservers/heartbeat", Dto(), 5000, out var st);
        if (st / 100 != 2)
        {
            var body = new Dictionary<string, object> { ["Server"] = Dto(), ["Token"] = _token, ["Anonymous"] = _anonymous };
            ApplyResult(J.Parse(Srv.Send("POST", "api/gameservers/logon", body, 8000, out _) ?? ""));
        }
    }

    private static long LogOff()
    {
        Log.W("GS LogOff");
        var id = SteamId;
        _logged = false; _beat?.Dispose();
        Enqueue("logoff", () => Srv.Send("DELETE", "api/gameservers/" + id, null, 5000, out _));
        var dis = new byte[16]; dis[0] = 1; Hub.Post(103, dis, true);   // SteamServersDisconnected_t { result = k_EResultOK }
        return 0;
    }

    private static long ConnectAndAuthenticate(long[] r, ulong known = 0)
    {
        var ipClient = (uint)r[1]; var blobPtr = (IntPtr)r[2]; var size = (uint)r[3]; var outId = (IntPtr)r[4];
        var blob = blobPtr == IntPtr.Zero || size == 0 ? new byte[0] : Auth.Bytes(blobPtr, (int)size);
        var id = known != 0 ? known : Auth.SteamIdFromTicket(blob);
        if (id == 0) { id = Srv.SelfId; Log.W("GS connect: blob has no SteamID, using local user"); }
        if (outId != IntPtr.Zero) Marshal.WriteInt64(outId, (long)id);
        Players[id] = "";
        var b = new byte[16]; BitConverter.GetBytes(id).CopyTo(b, 0); BitConverter.GetBytes(id).CopyTo(b, 8);
        Hub.Post(201, b, true);                            // GSClientApprove_t
        Log.W("GS connect approved id=" + id + " blob=" + size);
        var req = new Dictionary<string, object> { ["IpClient"] = ipClient, ["SteamId"] = id, ["AuthBlobBase64"] = Convert.ToBase64String(blob), ["AppId"] = _appId };
        Enqueue("connect", () => Srv.Send("POST", "api/gameservers/users/connect", req, 8000, out _));
        return 1;
    }

    private static long Disconnect(ulong id)
    {
        Players.TryRemove(id, out _);
        Enqueue("disconnect", () => Srv.Send("POST", "api/gameservers/users/disconnect", new Dictionary<string, object> { ["SteamId"] = id }, 5000, out _));
        Sync();
        return 0;
    }

    private static long UpdateUser(ulong id, string name, uint score)
    {
        Players[id] = name;
        Enqueue("userdata", () => Srv.Send("PUT", "api/gameservers/users/data", new Dictionary<string, object> { ["SteamId"] = id, ["PlayerName"] = name, ["Score"] = score }, 5000, out _));
        Sync();
        return 1;
    }

    /// <summary>ISteamGameServer::InitGameServer (reached from the original SteamInternal_GameServer_Init_V2 / SteamGameServer_Init): remember the address and register the server.</summary>
    public static void Init(uint ip, ushort gamePort, ushort queryPort, string version)
    {
        lock (L) { _ip = ip; _port = gamePort; _query = queryPort; _version = version; }
        Session.Start();
        Enqueue("register", () =>
        {
            if (!Srv.EnsureSession(6000)) return;
            var t = Srv.Send("POST", "api/gameservers/register", new Dictionary<string, object> { ["Server"] = Dto(), ["Anonymous"] = false }, 8000, out var st);
            Log.W("GS POST api/gameservers/register status=" + st);
            ApplyResult(t == null ? null : J.Parse(t));
        });
    }
}

/// <summary>Auth tickets (24-byte local ticket: 20, token, steamid, date).</summary>
internal static class Auth
{
    private static uint _current;
    private static readonly object L = new object();

    public static byte[] Bytes(IntPtr p, int n) { var b = new byte[n]; Marshal.Copy(p, b, 0, n); return b; }

    public static ulong SteamIdFromTicket(byte[] t)
    {
        if (t == null || t.Length < 24) return 0;
        var magic = BitConverter.ToUInt32(t, 0);
        if (magic == 20) return BitConverter.ToUInt64(t, 12);
        if (magic == 0x554D4548 && t.Length >= 0x18) return BitConverter.ToUInt64(t, 0x10);
        if (t.Length >= 0x18 && BitConverter.ToUInt32(t, 8) == 0x00726576) return BitConverter.ToUInt64(t, 0x10);
        return 0;
    }

    /// <summary>The auth blob of ISteamUser::InitiateGameConnection: a session ticket written into the caller's buffer; returns its size (0 when the buffer is too small).</summary>
    public static long TicketBlob(IntPtr buf, int max)
    {
        var pcb = Marshal.AllocHGlobal(4);
        try { Marshal.WriteInt32(pcb, 0); GetTicket(buf, max, pcb, false, false); return Marshal.ReadInt32(pcb); }
        finally { Marshal.FreeHGlobal(pcb); }
    }

    private static uint NewHandle() { lock (L) { _current++; if (_current == 0) _current++; return _current; } }

    private static byte[] Build(uint h, ulong me)
    {
        var b = new byte[24];
        BitConverter.GetBytes(20u).CopyTo(b, 0);
        BitConverter.GetBytes(((ulong)h << 32) | (uint)Environment.TickCount).CopyTo(b, 4);
        BitConverter.GetBytes(me).CopyTo(b, 12);
        BitConverter.GetBytes((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()).CopyTo(b, 20);
        return b;
    }

    private static void Register(ulong me, bool gs, int size)
    {
        var req = new Dictionary<string, object> { ["AppId"] = Srv.C.AppId, ["SteamId"] = me, ["GameServer"] = gs, ["TicketBufferSize"] = size };
        ThreadPool.QueueUserWorkItem(q0 => Srv.Send("POST", "api/auth/tickets/session", req, 5000, out _));
    }

    public static long GetTicket(IntPtr buf, int max, IntPtr pcb, bool gs, bool announce = true)
    {
        var h = NewHandle();
        var me = gs ? Gs.SteamId : Srv.SelfId;
        if (buf == IntPtr.Zero || max < 24) { if (pcb != IntPtr.Zero) Marshal.WriteInt32(pcb, 0); return 0; }
        Marshal.Copy(Build(h, me), 0, buf, 24);
        if (pcb != IntPtr.Zero) Marshal.WriteInt32(pcb, 24);
        var cb = new byte[8]; BitConverter.GetBytes(h).CopyTo(cb, 0);           // GetAuthSessionTicketResponse_t { handle, k_EResultOK }
        BitConverter.GetBytes(1).CopyTo(cb, 4);
        if (announce) Hub.Post(163, cb, gs);
        Register(me, gs, max);
        Log.W("GetAuthSessionTicket gs=" + gs + " handle=" + h + " id=" + me);
        return h;
    }

    private const int WebApiTicketMax = 2560;

    /// <summary>HAuthTicket GetAuthTicketForWebApi(const char* identity): a session ticket handle; shortly after, GetTicketForWebApiResponse_t (168: handle, eResult, cubTicket, ticket[2560]) carries the ticket.</summary>
    public static long GetWebApiTicket(string? identity, bool gs)
    {
        var h = NewHandle();
        var me = gs ? Gs.SteamId : Srv.SelfId;
        var t = Build(h, me);
        var cb = new byte[12 + WebApiTicketMax];
        BitConverter.GetBytes(h).CopyTo(cb, 0);
        BitConverter.GetBytes(1).CopyTo(cb, 4);
        BitConverter.GetBytes(t.Length).CopyTo(cb, 8);
        t.CopyTo(cb, 12);
        Register(me, gs, WebApiTicketMax);
        ThreadPool.QueueUserWorkItem(q0 => { Thread.Sleep(50); Hub.Post(168, cb, gs); });
        Log.W("GetAuthTicketForWebApi gs=" + gs + " handle=" + h + " id=" + me + " identity=" + identity);
        return h;
    }

    public static long Begin(IntPtr ticket, int cb, ulong steamId, bool gs)
    {
        var bytes = ticket == IntPtr.Zero || cb <= 0 ? new byte[0] : Bytes(ticket, cb);
        var owner = SteamIdFromTicket(bytes);
        if (owner != 0 && steamId != 0 && owner != steamId) { Validate(steamId, owner, 8 /* AuthTicketInvalid */, gs); return 1; }   // k_EBeginAuthSessionResultInvalidTicket
        if (owner == 0) owner = steamId;
        Validate(steamId, owner, 0, gs);
        var req = new Dictionary<string, object> { ["SteamId"] = steamId, ["TicketBase64"] = Convert.ToBase64String(bytes), ["GameServer"] = gs, ["AppId"] = Srv.C.AppId };
        ThreadPool.QueueUserWorkItem(q0 => Srv.Send("POST", "api/auth/tickets/validate", req, 5000, out _));
        Log.W("BeginAuthSession gs=" + gs + " id=" + steamId + " owner=" + owner + " size=" + cb);
        return 0;   // k_EBeginAuthSessionResultOK
    }

    private static void Validate(ulong id, ulong owner, int response, bool gs)
    {
        var b = new byte[24];
        BitConverter.GetBytes(id).CopyTo(b, 0); BitConverter.GetBytes(response).CopyTo(b, 8); BitConverter.GetBytes(owner).CopyTo(b, 16);
        Hub.Post(143, b, gs);
    }

    public static void End(ulong id, bool gs)
    {
        var req = new Dictionary<string, object> { ["SteamId"] = id, ["GameServer"] = gs };
        ThreadPool.QueueUserWorkItem(q0 => Srv.Send("POST", "api/auth/tickets/end-session", req, 5000, out _));
    }

    public static void Cancel(uint h, bool gs)
    {
        var req = new Dictionary<string, object> { ["Handle"] = h, ["GameServer"] = gs };
        ThreadPool.QueueUserWorkItem(q0 => Srv.Send("POST", "api/auth/tickets/cancel", req, 5000, out _));
    }
}


/// <summary>
/// ISteamNetworkingSocketsSerialized (002..005), the interface the networking library uses to get its SDR certificate and report its status:
/// GetCertAsync completes with the certificate the server signs (call result 1296; the SDR CA of the library is patched in memory first), and the network
/// status callbacks (1222 authentication, 1281 relay) report "Current". PostConnectionStateMsg re-posts them for the caller's side, BAllowDirectConnectToPeer
/// answers true, BeginAsyncRequestFakeIP 1. Rendezvous and relay ticket calls, the STUN server query and GetNetworkConfigJSON stay default slots (the library
/// takes its network configuration from the SDR config the HTTP interface serves).
/// </summary>
internal static class NetSerialized
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "GetCertAsync": return (o, r) => GetCertAsync(o.Gs);
            case "PostConnectionStateMsg": return (o, r) => { AnnounceStatus(o.Gs); return 0; };
            case "BAllowDirectConnectToPeer": return (o, r) => 1;
            case "BeginAsyncRequestFakeIP": return (o, r) => 1;   // a 32-bit int return
        }
        return null;
    }

    // SteamNetworkingSocketsCert_t: eResult@0, cbCert@4, cert[512]@8, caKeyID@0x208, cbSig@0x210, sig[128]@0x214, cbPriv@0x294, priv[128]@0x298; 0x318 bytes. id = 1200+96
    private const int CertId = 1296, AuthStatusId = 1222, RelayStatusId = 1281, Current = 100;

    public static long GetCertAsync(bool gs)
    {
        var call = Hub.NewCall(gs);   // a game-server object's call completes on the game-server queue
        // patch the native SDR CA on this (game) thread, like EnsureSecureCertMemoryPatched
        var patched = false;
        try { patched = SdrCertPatcher.TryPatchNow(); } catch (Exception ex) { Log.W("SdrCertPatcher: " + ex.Message); }
        Log.W("GetCertAsync -> call " + call + " CA patched=" + patched);
        ThreadPool.QueueUserWorkItem(q0 => Finish(call));
        return (long)call;
    }

    private static byte[] B64(string v) { try { return string.IsNullOrWhiteSpace(v) ? new byte[0] : Convert.FromBase64String(v); } catch { return new byte[0]; } }

    private static byte[] Fit(byte[] src, int size) { var b = new byte[size]; Array.Copy(src, b, Math.Min(src.Length, size)); return b; }

    private static void Finish(ulong call)
    {
        var cert = new byte[0x318];                                  // k_EResultNoConnection by default
        BitConverter.GetBytes(3).CopyTo(cert, 0);
        try
        {
            Srv.EnsureSession(6000);
            var id = Gs.LoggedOn ? Gs.SteamId : Srv.SelfId;
            var t = Srv.Send("POST", "api/networking/sdr/cert", new Dictionary<string, object> { ["SteamId"] = id, ["AppId"] = Srv.C.AppId }, 8000, out var st);
            var o = t == null ? null : J.Parse(t);
            var certB = B64(J.S(o, "CertBase64")); var sig = B64(J.S(o, "SignatureBase64")); var priv = B64(J.S(o, "PrivateKeyBase64")); var pub = B64(J.S(o, "PublicKeyBase64"));
            Log.W("POST api/networking/sdr/cert id=" + id + " status=" + st + " cert=" + certB.Length + " sig=" + sig.Length + " priv=" + priv.Length + " pub=" + pub.Length);
            if (certB.Length > 0 && certB.Length <= 512 && sig.Length == 64 && pub.Length == 32 && (priv.Length == 32 || priv.Length == 64))
            {
                var key = priv;
                if (priv.Length == 32) { key = new byte[64]; Array.Copy(pub, 0, key, 0, 32); Array.Copy(priv, 0, key, 32, 32); }
                BitConverter.GetBytes(1).CopyTo(cert, 0);                                           // k_EResultOK
                BitConverter.GetBytes((uint)certB.Length).CopyTo(cert, 4);
                Fit(certB, 512).CopyTo(cert, 8);
                BitConverter.GetBytes(J.U64(o, "CaKeyId")).CopyTo(cert, 0x208);
                BitConverter.GetBytes((uint)sig.Length).CopyTo(cert, 0x210);
                Fit(sig, 128).CopyTo(cert, 0x214);
                BitConverter.GetBytes((uint)key.Length).CopyTo(cert, 0x294);
                Fit(key, 128).CopyTo(cert, 0x298);
            }
        }
        catch (Exception ex) { Log.W("GetCertAsync failed: " + ex.Message); }
        Hub.CompleteCall(call, CertId, cert);
        Hub.Post(CertId, cert, false);
        Hub.Post(CertId, cert, true);
        PostStatus(false); PostStatus(true, false);   // the function pointers hear it once
        Log.W("GetCertAsync call " + call + " completed result=" + BitConverter.ToInt32(cert, 0));
    }

    /// <summary>SteamNetAuthenticationStatus_t (260 bytes): availability @0, debug text @4.</summary>
    internal static byte[] AuthStatus()
    {
        var a = new byte[260]; BitConverter.GetBytes(Current).CopyTo(a, 0);
        var m = System.Text.Encoding.UTF8.GetBytes("Secure SDR"); Array.Copy(m, 0, a, 4, m.Length);
        return a;
    }

    /// <summary>SteamRelayNetworkStatus_t (272 bytes): availability @0, ping measurement @4, network config @8, any relay @12, debug text @16.</summary>
    internal static byte[] RelayStatus()
    {
        var r = new byte[272]; BitConverter.GetBytes(Current).CopyTo(r, 0); BitConverter.GetBytes(Current).CopyTo(r, 8); BitConverter.GetBytes(Current).CopyTo(r, 12);
        var m = System.Text.Encoding.UTF8.GetBytes("Secure SDR"); Array.Copy(m, 0, r, 16, m.Length);
        return r;
    }

    /// <summary>Per side (client, game server): the status was announced. Polling calls announce it once; a changed registration or setting posts it again (PostStatus).</summary>
    internal static readonly bool[] Announced = new bool[2];

    /// <summary>Posts the status once per side, whatever number of times the game asks.</summary>
    internal static void AnnounceStatus(bool gs)
    {
        lock (Announced) { if (Announced[gs ? 1 : 0]) return; Announced[gs ? 1 : 0] = true; }
        PostStatus(gs);
    }

    /// <summary>Posts both status callbacks on the queue of one side (the caller's), and calls the global status function pointers the game registered, on the game thread.</summary>
    public static void PostStatus(bool gs, bool pointers = true)
    {
        lock (Announced) Announced[gs ? 1 : 0] = true;
        var a = AuthStatus(); var r = RelayStatus();
        Hub.Post(AuthStatusId, a, gs); Hub.Post(RelayStatusId, r, gs);
        if (!pointers) return;
        SteamNetworkingUtils.Deliver(SteamNetworkingUtils.AuthStatusFn, a);
        SteamNetworkingUtils.Deliver(SteamNetworkingUtils.RelayStatusFn, r);
    }
}

