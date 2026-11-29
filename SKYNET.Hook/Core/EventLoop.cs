namespace SKYNET.Hook;

/// <summary>Server event pump (api/events long poll): friend events refresh the model and post PersonaStateChange_t; gc_message events feed the GC queue.</summary>
internal static class EventLoop
{
    private static int _started;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        new Thread(Loop) { IsBackground = true, Name = "skynet-events" }.Start();
    }

    private static void Loop()
    {
        var cursor = "";
        var epoch = -1;
        while (true)
        {
            try
            {
                if (!Srv.HasSession && !Srv.EnsureSession(3000)) { Thread.Sleep(1000); continue; }
                // any relogin (here or in a worker that got a 401) changes the epoch: new session, new cursor (its first batch is a replay)
                var e0 = Srv.SessionEpoch;
                if (e0 != epoch) { epoch = e0; cursor = ""; }
                var initial = cursor.Length == 0;
                var env = Srv.Events(cursor, 1000);
                if (env == null) { Thread.Sleep(500); continue; }
                var c = J.S(env, "Cursor");
                if (c.Length > 0) cursor = c;
                var evs = J.L(env, "Events");
                if (initial && c.Length > 0) Social.Refresh(true);   // replay batch: social events are skipped, one snapshot is the truth
                var social = false;
                foreach (var e in evs)
                {
                    var t = J.S(e, "Type");
                    switch (t)
                    {
                        case "persona_state_changed": case "friend_added": case "friend_request_received": case "friend_request_sent":
                        case "friend_presence_changed": case "friend_removed":
                            if (!initial) social = true;
                            break;
                        case "lobby_created": case "lobby_updated": case "lobby_member_updated": case "lobby_joined": case "lobby_left": case "lobby_removed": case "lobby_game_created": case "lobby_chat":
                            if (!initial) Lobbies.OnEvent(t, e);
                            break;
                        case "lobby_invite": case "game_invite":
                            if (!initial) OverlayHost.OnInvite(t, e);   // LobbyInvite_t (503) is posted there, together with the toast
                            break;
                        case "p2p_packet":   // by the wire transport: sockets_* connections, messages, the old socket API (legacy_sockets_*), else the P2P packets
                            if (initial) break;
                            if (Net.IsFrame(e)) Net.OnFrame(e);
                            else if (SteamNetworkingMessages.IsFrame(e)) SteamNetworkingMessages.OnFrame(e);
                            else if (LegacySockets.IsFrame(e)) LegacySockets.OnFrame(e);
                            else SteamNetworking.OnEvent(e);
                            break;
                        case "gc_message":
                            if (initial || J.S(e, "PayloadBase64").Length == 0) break;
                            var tj = J.Get(e, "TargetJobId");
                            GcBridge.PushServerMessage((uint)J.U64(e, "MessageType"), Convert.FromBase64String(J.S(e, "PayloadBase64")), tj == null ? ulong.MaxValue : J.U64(e, "TargetJobId"), J.B(e, "Protobuf"));
                            break;
                    }
                }
                if (social) Social.Refresh(true);
            }
            catch (Exception ex) { Log.W("event loop: " + ex.Message); Thread.Sleep(500); }
        }
    }
}
