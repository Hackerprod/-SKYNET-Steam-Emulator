using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamGameServer overrides for the dedicated server, answering like steam_api\Steamworks\Implementation\SteamGameServer.cs
/// and talking to the same api/gameservers/* endpoints. State changes are sent from one worker thread (never on the game's thread).
/// </summary>
internal static class Gs
{
    private static readonly object L = new object();
    private static string _product = "", _desc = "", _modDir = "", _name = "", _map = "", _specName = "", _tags = "", _data = "", _region = "", _version = "";
    private static bool _dedicated, _password, _logged, _anonymous = true;
    private static int _max, _bots, _port, _query;
    private static uint _specPort, _ip, _flags;
    private static uint _appId => Srv.C.AppId;
    private static ulong _steamId;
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
                return _steamId;
            }
        }
    }

    private static void Enqueue(string what, Action a)
    {
        Work.Enqueue(() => { try { a(); } catch (Exception ex) { Log.W("GS " + what + ": " + ex.Message); } });
        if (Interlocked.Exchange(ref _started, 1) == 0) new Thread(Loop) { IsBackground = true, Name = "spike-gs" }.Start();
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
                ["GameTags"] = _tags, ["GameData"] = _data, ["Region"] = _region,
            };
        }
    }

    private static void ApplyResult(object? o)
    {
        if (o == null) return;
        var id = J.U64(o, "SteamId"); var ip = (uint)J.U64(o, "PublicIP");
        lock (L) { if (id != 0) _steamId = id; if (ip != 0) _ip = ip; }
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
        "HandleIncomingPacket", "GetNextOutgoingPacket", "EnableHeartbeats", "SetHeartbeatInterval", "ForceHeartbeat", "GetPublicIP",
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
            case "ClearAllKeyValues": return 0;
            case "SetKeyValue": return 0;
            case "SetAdvertiseServerActive": return 0;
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
            case "RequestUserGroupStatus": return 0;
            case "HandleIncomingPacket": return 0;
            case "GetNextOutgoingPacket": return 0;
            case "EnableHeartbeats": case "SetHeartbeatInterval": case "ForceHeartbeat": return 0;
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
        Hooks.StartSessionPublic();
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

    private static long ConnectAndAuthenticate(long[] r)
    {
        var ipClient = (uint)r[1]; var blobPtr = (IntPtr)r[2]; var size = (uint)r[3]; var outId = (IntPtr)r[4];
        var blob = blobPtr == IntPtr.Zero || size == 0 ? new byte[0] : Auth.Bytes(blobPtr, (int)size);
        var id = Auth.SteamIdFromTicket(blob);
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

    /// <summary>SteamGameServer_Init / SteamInternal_GameServer_Init_V2: remember the address and register the server.</summary>
    public static void Init(uint ip, ushort gamePort, ushort queryPort, string version)
    {
        lock (L) { _ip = ip; _port = gamePort; _query = queryPort; _version = version; }
        Hooks.StartSessionPublic();
        Enqueue("register", () =>
        {
            if (!Srv.EnsureSession(6000)) return;
            var t = Srv.Send("POST", "api/gameservers/register", new Dictionary<string, object> { ["Server"] = Dto(), ["Anonymous"] = false }, 8000, out var st);
            Log.W("GS POST api/gameservers/register status=" + st);
            ApplyResult(t == null ? null : J.Parse(t));
        });
    }
}

/// <summary>Auth tickets, same bytes and callbacks as steam_api\Managers\TicketManager.cs (24-byte local ticket: 20, token, steamid, date).</summary>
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

    public static long GetTicket(IntPtr buf, int max, IntPtr pcb, bool gs)
    {
        uint h;
        lock (L) { _current++; if (_current == 0) _current++; h = _current; }
        var me = gs ? Gs.SteamId : Srv.SelfId;
        if (buf == IntPtr.Zero || max < 24) { if (pcb != IntPtr.Zero) Marshal.WriteInt32(pcb, 0); return 0; }
        var b = new byte[24];
        BitConverter.GetBytes(20u).CopyTo(b, 0);
        BitConverter.GetBytes(((ulong)h << 32) | (uint)Environment.TickCount).CopyTo(b, 4);
        BitConverter.GetBytes(me).CopyTo(b, 12);
        BitConverter.GetBytes((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()).CopyTo(b, 20);
        Marshal.Copy(b, 0, buf, 24);
        if (pcb != IntPtr.Zero) Marshal.WriteInt32(pcb, 24);
        var cb = new byte[8]; BitConverter.GetBytes(h).CopyTo(cb, 0);           // GetAuthSessionTicketResponse_t { handle, k_EResultOK }
        BitConverter.GetBytes(1).CopyTo(cb, 4);
        Hub.Post(163, cb, gs);
        var req = new Dictionary<string, object> { ["AppId"] = Srv.C.AppId, ["SteamId"] = me, ["GameServer"] = gs, ["TicketBufferSize"] = max };
        ThreadPool.QueueUserWorkItem(q0 => Srv.Send("POST", "api/auth/tickets/session", req, 5000, out _));
        Log.W("GetAuthSessionTicket gs=" + gs + " handle=" + h + " id=" + me);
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
/// ISteamNetworkingSocketsSerialized (default INSECURE LAN mode of steam_api\Steamworks\Implementation\SteamNetworkingSocketsSerialized.cs):
/// GetCertAsync succeeds with an empty certificate, and the network status callbacks report "Current".
/// </summary>
internal static class NetSerialized
{
    // SteamNetworkingSocketsCert_t: eResult@0, cbCert@4, cert[512]@8, caKeyID@0x208, cbSig@0x210, sig[128]@0x214, cbPriv@0x294, priv[128]@0x298; 0x318 bytes. id = 1200+96
    private const int CertId = 1296, AuthStatusId = 1222, RelayStatusId = 1281, Current = 100;

    public static long GetCertAsync()
    {
        var call = Hub.NewCall();
        // patch the native SDR CA on this (game) thread, like EnsureSecureCertMemoryPatched
        var patched = false;
        try { patched = SKYNET.Managers.SdrCertPatcher.TryPatchNow(); } catch (Exception ex) { Log.W("SdrCertPatcher: " + ex.Message); }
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
        PostStatus();
        Log.W("GetCertAsync call " + call + " completed result=" + BitConverter.ToInt32(cert, 0));
    }

    public static void PostStatus()
    {
        var a = new byte[260]; BitConverter.GetBytes(Current).CopyTo(a, 0);
        var m = System.Text.Encoding.UTF8.GetBytes("Secure SDR"); Array.Copy(m, 0, a, 4, m.Length);
        var r = new byte[272]; BitConverter.GetBytes(Current).CopyTo(r, 0); BitConverter.GetBytes(Current).CopyTo(r, 8); BitConverter.GetBytes(Current).CopyTo(r, 12);
        Array.Copy(m, 0, r, 16, m.Length);
        foreach (var gs in new[] { false, true }) { Hub.Post(AuthStatusId, a, gs); Hub.Post(RelayStatusId, r, gs); }
    }
}


/// <summary>ISteamHTTP: only what the game's networking library needs (the SDR config fetch is answered from our own config; any other URL gets 200 "{}", like SteamHTTP.cs).</summary>
internal static class Http
{
    private sealed class Req { public string Url = ""; public ulong Ctx; public byte[] Body = new byte[0]; }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Req> Reqs = new System.Collections.Concurrent.ConcurrentDictionary<uint, Req>();
    private static int _h = 100;
    private const int CompletedId = 2101;   // HTTPRequestCompleted_t

    public static readonly HashSet<string> Handled = new HashSet<string>
    {
        "CreateHTTPRequest", "SendHTTPRequest", "GetHTTPResponseBodySize", "GetHTTPResponseBodyData", "ReleaseHTTPRequest", "SetHTTPRequestContextValue",
        "SetHTTPRequestNetworkActivityTimeout", "SetHTTPRequestHeaderValue", "SetHTTPRequestGetOrPostParameter", "SetHTTPRequestUserAgentInfo",
        "SetHTTPRequestRequiresVerifiedCertificate", "SetHTTPRequestAbsoluteTimeoutMS", "SetHTTPRequestCookieContainer", "SetHTTPRequestRawPostBody",
        "PrioritizeHTTPRequest", "DeferHTTPRequest", "GetHTTPResponseHeaderSize", "GetHTTPResponseHeaderValue", "GetHTTPRequestWasTimedOut",
        "GetHTTPDownloadProgressPct",
    };

    public static long Call(string m, long[] r)
    {
        switch (m)
        {
            case "CreateHTTPRequest":
            {
                var h = (uint)Interlocked.Increment(ref _h);
                Reqs[h] = new Req { Url = N.ReadStr(r[2]) };
                Log.W("HTTP create " + h + " " + Reqs[h].Url);
                return h;
            }
            case "SetHTTPRequestContextValue": { if (Reqs.TryGetValue((uint)r[1], out var q)) q.Ctx = (ulong)r[2]; return 1; }
            case "SendHTTPRequest": return Send((uint)r[1], (IntPtr)r[2]);
            case "GetHTTPResponseBodySize":
            {
                if (!Reqs.TryGetValue((uint)r[1], out var q) || r[2] == 0) return 0;
                Marshal.WriteInt32((IntPtr)r[2], q.Body.Length); return 1;
            }
            case "GetHTTPResponseBodyData":
            {
                if (!Reqs.TryGetValue((uint)r[1], out var q) || r[2] == 0 || (uint)r[3] < q.Body.Length) return 0;
                Marshal.Copy(q.Body, 0, (IntPtr)r[2], q.Body.Length); return 1;
            }
            case "ReleaseHTTPRequest": Reqs.TryRemove((uint)r[1], out _); return 1;
            case "GetHTTPRequestWasTimedOut": if (r[2] != 0) Marshal.WriteByte((IntPtr)r[2], 0); return 1;
            case "GetHTTPDownloadProgressPct": if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], BitConverter.ToInt32(BitConverter.GetBytes(100f), 0)); return 1;
            case "GetHTTPResponseHeaderSize": case "GetHTTPResponseHeaderValue": return 0;
            default: return 1;   // the Set* calls
        }
    }

    private static long Send(uint h, IntPtr pCall)
    {
        if (!Reqs.TryGetValue(h, out var q)) return 0;
        string body;
        if (q.Url.IndexOf("ISteamApps/GetSDRConfig", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            try { body = SdrConfig.Json; } catch (Exception ex) { Log.W("SDR config build failed: " + ex.Message); body = "{}"; }
        }
        else body = "{}";
        q.Body = System.Text.Encoding.UTF8.GetBytes(body);
        var call = Hub.NewCall();
        if (pCall != IntPtr.Zero) Marshal.WriteInt64(pCall, (long)call);
        var d = new byte[32];                                   // HTTPRequestCompleted_t (pack 8): hRequest@0, ctx@8, success@16, status@20, bodySize@24
        BitConverter.GetBytes(h).CopyTo(d, 0); BitConverter.GetBytes(q.Ctx).CopyTo(d, 8); d[16] = 1;
        BitConverter.GetBytes(200).CopyTo(d, 20); BitConverter.GetBytes((uint)q.Body.Length).CopyTo(d, 24);
        Log.W("HTTP send " + h + " url=" + q.Url + " body=" + q.Body.Length + " call=" + call);
        ThreadPool.QueueUserWorkItem(q0 => { Thread.Sleep(250); Hub.CompleteCall(call, CompletedId, d); });
        return 1;
    }
}
