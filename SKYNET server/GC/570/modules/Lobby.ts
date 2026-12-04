import {
    DotaLobbyMatchPlayer,
    DotaLobbyMatchSnapshot,
    DotaLobbyService,
    DotaTeam,
    DotaPlayerRecentMatchInfo,
    GcContextBase,
    HandlerContext,
    RawMessageContext,
    gc
} from "../framework/gc";
import {
    CLobbyTeamDetails,
    CMsgApplyTeamToPracticeLobby,
    CMsgClientWelcome,
    CMsgConnectedPlayers,
    CMsgDOTAPlayerFailedToConnect,
    CMsgDOTADestroyLobbyRequest,
    CMsgDOTADestroyLobbyResponse,
    CMsgDOTADestroyLobbyResponse_Result,
    CMsgDOTAPopup,
    CMsgDOTAPopup_PopupID,
    CMsgFriendPracticeLobbyListRequest,
    CMsgFriendPracticeLobbyListResponse,
    CMsgGCToClientMatchSignedOut,
    CMsgGCToServerRealtimeStatsStartStop,
    CMsgGameMatchSignOut,
    CMsgGameMatchSignoutResponse,
    CMsgGameServerInfo,
    CMsgGenericResult,
    CMsgInviteToLobby,
    CMsgInvitationCreated,
    CMsgLANServerAvailable,
    CMsgLobbyInviteResponse,
    CMsgLobbyList,
    CMsgLobbyListResponse,
    CMsgPracticeLobbyKick,
    CMsgPracticeLobbyKickFromTeam,
    CMsgPracticeLobbyCreate,
    CMsgPracticeLobbyJoin,
    CMsgPracticeLobbyJoinResponse,
    CMsgPracticeLobbyLaunch,
    CMsgPracticeLobbyList,
    CMsgPracticeLobbyListResponse,
    CMsgPracticeLobbyListResponseEntry,
    CMsgPracticeLobbySetCoach,
    CMsgPracticeLobbySetDetails,
    CMsgPracticeLobbySetTeamSlot,
    CMsgPlayerRecentMatchInfo,
    CMsgRecentAccomplishments,
    CMsgSOCacheSubscribed,
    CMsgSOCacheSubscribed_SubscribedType,
    CMsgSOCacheUnsubscribed,
    CMsgSOMultipleObjects,
    CMsgSOMultipleObjects_SingleObject,
    CMsgSOSingleObject,
    CMsgServerToGCRequestBatchPlayerResources,
    CMsgServerToGCRequestBatchPlayerResourcesResponse,
    CMsgServerToGCRequestBatchPlayerResourcesResponse_Result,
    CMsgServerToGCRequestPlayerRecentAccomplishments,
    CMsgServerToGCRequestPlayerRecentAccomplishmentsResponse,
    CSODOTALobby,
    CSODOTALobbyInvite,
    CSODOTALobbyMember,
    CSODOTAServerLobby,
    CSODOTAServerStaticLobby,
    CSODOTAStaticLobby,
    DOTABehaviorLevelt,
    DOTABotDifficulty,
    DOTACommLevelt,
    DOTALobbyVisibility,
    DOTASelectionPriorityRules,
    LobbyDotaPauseSetting,
    LobbyDotaTVDelay,
    Msg,
    Proto,
    ProtoDescriptor,
    Routes
} from "../generated/dota";
import { buildEconSoCacheSubscribedForInventory, buildGameOwnerSoCacheSubscribedForInventory } from "./InventorySos";
import { normalizeConduct } from "./shared/conduct";
import {
    DOTA_GC_SOCACHE_FILE_VERSION,
    DOTA_SO_LOBBY,
    DOTA_SO_SERVER_LOBBY,
    DOTA_SO_SERVER_STATIC_LOBBY,
    DOTA_SO_SERVICE_GAME,
    DOTA_SO_STATIC_LOBBY,
    DOTA_SO_LOBBY_INVITE_CANONICAL,
    DOTA_SO_WORKING_LOBBY_INVITE_CACHE,
    SO_OWNER_INVITE,
    SO_OWNER_LOBBY_GROUP
} from "./shared/soIds";
import { requireSession } from "./shared/sessions";

const LOBBY_OBJECT_TYPE_ID = DOTA_SO_LOBBY;
// Empty bucket inside the lobby cache bundle (captured from a real client).
const LOBBY_BUNDLE_BUCKET_TYPE_ID = DOTA_SO_WORKING_LOBBY_INVITE_CACHE;
// Pending lobby invite SO: client.dll CProtoBufSharedObject<CSODOTALobbyInvite, 2011>.
const LOBBY_INVITE_SO_TYPE_ID = DOTA_SO_LOBBY_INVITE_CANONICAL;
const LOBBY_STATIC_OBJECT_TYPE_ID = DOTA_SO_STATIC_LOBBY;
const LOBBY_SERVER_OBJECT_TYPE_ID = DOTA_SO_SERVER_LOBBY;
const LOBBY_SERVER_STATIC_OBJECT_TYPE_ID = DOTA_SO_SERVER_STATIC_LOBBY;
const LOBBY_OWNER_TYPE = SO_OWNER_LOBBY_GROUP;
const LOBBY_INVITE_OWNER_TYPE = SO_OWNER_INVITE;
const LOBBY_SERVICE_ID = DOTA_SO_SERVICE_GAME;
const WELCOME_VERSION = DOTA_GC_SOCACHE_FILE_VERSION;

const TEAM_GOOD = 0;
const TEAM_BAD = 1;
const TEAM_SPECTATOR = 3;
const TEAM_POOL = 4;
const TEAM_NONE = 5;

const LOBBY_UI = 0;
const LOBBY_SERVER_SETUP = 1;
const LOBBY_RUN = 2;
const GAME_INIT = 0;
const GAME_HERO_SELECTION = 2;

const CONNECTED_REASON_GAME_STATE = 2;
const CONNECTED_REASON_PLAYER_HERO = 5;
const LEAVER_NONE = 0;
const LEAVER_DISCONNECTED = 1;

const JOIN_SUCCESS = 0;
const JOIN_ALREADY_IN_GAME = 1;
const JOIN_INVALID_LOBBY = 2;
const JOIN_BAD_PASSWORD = 3;
const JOIN_FULL = 9;

const MAX_MEMBERS = 20;
const LOBBY_TIMEOUT_SECONDS = 3600;
// A dedicated server needs to load the map and complete the GC handshake
// (4007/4508) before the lobby can leave SERVER_SETUP. Keep this above the
// supervisor startup timeout (120s) so the lobby is never destroyed while the
// server is still booting.
const SERVER_SETUP_TIMEOUT_SECONDS = 180;
const DEFAULT_PORT = 27015;
const DEFAULT_GAME_MODE = 1;
const DEFAULT_LOBBY_NAME = "Room 1";
const DEFAULT_SERVER_REGION = 0;
const DEFAULT_CM_PICK = 0;
// Lobby extra message 8821 is the selection-priority rule payload Dota expects
// in the initial lobby SO cache. Omitting it leaves current clients with a
// visibly incomplete lobby setup even though the protobuf decodes.
const LOBBY_EXTRA_MESSAGE_ID = 8821;
const LOBBY_EXTRA_MESSAGE_CONTENTS = new Uint8Array([8, 0]);
const DEFAULT_SERVER_STATIC_BANNED_HERO_IDS = [75, 0, 0, 0];
// The generated Msg map does not expose legacy popup 7102, but the proto does.
// Lobby kick uses it exactly like the old GC before unsubscribing the target.
const DOTA_POPUP_MESSAGE_ID = 7102;
const SUCCESS = 1;
const FAILURE = 0;

interface LobbyState {
    lobbyId: bigint;
    leaderSteamId: bigint;
    leaderAccountId: number;
    version: bigint;
    createdAt: number;
    updatedAt: number;
    state: number;
    gameState: number;
    gameMode: number;
    gameName: string;
    serverRegion: number;
    cmPick: number;
    lan: boolean;
    allowCheats: boolean;
    fillWithBots: boolean;
    allowSpectating: boolean;
    passKey: string;
    leagueId: number;
    seriesType: number;
    radiantSeriesWins: number;
    direSeriesWins: number;
    allchat: boolean;
    dotaTvDelay: number;
    customGameMode: string;
    customMapName: string;
    customDifficulty: number;
    customGameId: bigint;
    customMinPlayers: number;
    customMaxPlayers: number;
    customGameCrc: bigint;
    customGameTimestamp: number;
    customGamePenalties: boolean;
    visibility: number;
    pauseSetting: number;
    selectionPriorityRules: number;
    botDifficultyRadiant: number;
    botDifficultyDire: number;
    botRadiant: bigint;
    botDire: bigint;
    numSpectators: number;
    teamDetails: CLobbyTeamDetails[];
    requestedHeroIds: number[];
    requestedHeroTeams: number[];
    serverSteamId: bigint;
    serverPort: number;
    serverPublicIp: string;
    serverPrivateIp: string;
    connect: string;
    matchId: bigint;
    gameStartTime: number;
    realtimeStatsStartStopSent: boolean;
    playerItemsServerSteamId: bigint;
    members: LobbyMemberState[];
}

interface LobbyMemberState {
    steamId: bigint;
    accountId: number;
    personaName: string;
    team: number;
    slot: number;
    coachTeam: number;
    heroId: number;
    leaverStatus: number;
    connectedOnce: boolean;
    lastSeen: number;
}

interface LobbyInviteState {
    inviteId: bigint;
    lobbyId: bigint;
    targetSteamId: bigint;
    senderSteamId: bigint;
    senderName: string;
    createdAt: number;
}

interface LobbyStore {
    lobbies: Map<bigint, LobbyState>;
    bySteam: Map<bigint, bigint>;
    byServer: Map<bigint, bigint>;
    invites: Map<bigint, LobbyInviteState>;
    nextId: bigint;
    nextMatchId: bigint;
}

const store: LobbyStore = {
    lobbies: new Map<bigint, LobbyState>(),
    bySteam: new Map<bigint, bigint>(),
    byServer: new Map<bigint, bigint>(),
    invites: new Map<bigint, LobbyInviteState>(),
    nextId: 0n,
    nextMatchId: 0n
};

export function registerLobby(): Lobby {
    const lobby = new Lobby();
    lobby.register();
    return lobby;
}

export function emitCurrentLobby(ctx: GcContextBase): void {
    const lobby = currentLobby(ctx.steamId);
    if (lobby !== null) {
        subscribeToLobby(ctx, ctx.steamId, lobby);
    }

    emitCurrentLobbyInvites(ctx);
}

export function queueCurrentLobbyServer(
    ctx: GcContextBase,
    messageType: number,
    payload: Uint8Array
): boolean {
    const lobby = currentLobby(ctx.steamId);
    if (lobby === null || lobby.serverSteamId === 0n) {
        return false;
    }

    return ctx.services.lobby.queueMessage(lobby.serverSteamId, messageType, payload, true);
}

export class Lobby {
    register(): void {
        gc.on(Routes.PracticeLobbyCreate, (ctx) => this.createLobby(ctx));
        gc.onMessage(Msg.GCAbandonCurrentGame, (ctx) => this.abandonCurrentGame(ctx));
        gc.onMessage(Msg.GCPracticeLobbyLeave, (ctx) => this.leaveLobby(ctx));
        gc.on(Routes.PracticeLobbyJoin, (ctx) => this.joinLobby(ctx));
        gc.onMessage(Msg.GCInviteToLobby, (ctx) => this.inviteToLobby(ctx));
        gc.onMessage(Msg.GCLobbyInviteResponse, (ctx) => this.lobbyInviteResponse(ctx));
        gc.on(Routes.PracticeLobbyList, (ctx) => this.practiceLobbyList(ctx));
        gc.on(Routes.FriendPracticeLobbyList, (ctx) => this.friendPracticeLobbyList(ctx));
        gc.onMessage(Msg.GCLobbyList, (ctx) => this.lobbyList(ctx));
        gc.on(Routes.PracticeLobbySetDetails, (ctx) => this.setDetails(ctx));
        gc.on(Routes.PracticeLobbySetTeamSlot, (ctx) => this.setTeamSlot(ctx));
        gc.on(Routes.PracticeLobbySetCoach, (ctx) => this.setCoach(ctx));
        gc.on(Routes.ApplyTeamToPracticeLobby, (ctx) => this.applyTeam(ctx));
        gc.onMessage(Msg.GCPracticeLobbyKick, (ctx) => this.kickLobbyMember(ctx));
        gc.onMessage(Msg.GCPracticeLobbyKickFromTeam, (ctx) => this.kickLobbyMemberFromTeam(ctx));
        gc.onMessage(Msg.GCBalancedShuffleLobby, (ctx) => this.balancedShuffleLobby(ctx));
        gc.onMessage(Msg.GCFlipLobbyTeams, (ctx) => this.flipLobbyTeams(ctx));
        gc.onMessage(Msg.GCClearPracticeLobbyTeam, (ctx) => this.clearPracticeLobbyTeam(ctx));
        gc.onMessage(Msg.DestroyLobbyRequest, (ctx) => this.destroyLobbyRequest(ctx));
        gc.onMessage(Msg.ClientToGCRequestSteamDatagramTicket, (ctx) => this.steamDatagramTicket(ctx));
        gc.on(Routes.PracticeLobbyLaunch, (ctx) => this.launchLobby(ctx));
        gc.onMessage(Msg.GCGameServerHello, (ctx) => this.gameServerHello(ctx));
        gc.onMessage(Msg.GCGameServerInfo, (ctx) => this.gameServerInfo(ctx));
        gc.onMessage(Msg.GCLANServerAvailable, (ctx) => this.lanServerAvailable(ctx));
        gc.onMessage(Msg.GCServerAvailable, (ctx) => this.serverAvailable(ctx));
        gc.onMessage(Msg.GCConnectedPlayers, (ctx) => this.connectedPlayers(ctx));
        gc.onMessage(Msg.GCPlayerFailedToConnect, (ctx) => this.playerFailedToConnect(ctx));
        gc.onMessage(Msg.GCGameMatchSignOut, (ctx) => this.signOut(ctx));
        gc.onMessage(Msg.GCGameBotMatchSignOut, (ctx) => this.signOut(ctx));
        gc.on(Routes.RequestBatchPlayerResources, (ctx) => this.requestBatchPlayerResources(ctx));
        gc.on(Routes.ServerRequestPlayerRecentAccomplishments, (ctx) => this.recentAccomplishments(ctx));
        gc.onMessage(Msg.ServerToGCLobbyInitialized, (ctx) => this.lobbyInitialized(ctx));
    }

    private createLobby(ctx: HandlerContext<CMsgPracticeLobbyCreate, CMsgGenericResult>): boolean {
        leaveCurrent(ctx, 0n);
        const lobby = createLobbyState(ctx);
        applyCreateRequest(lobby, ctx.request);
        dropForeignTeams(ctx, lobby, []);
        const member = ensureMember(lobby, ctx.steamId, ctx.accountId, ctx.personaName, ctx.clock.now(), ctx);
        member.team = TEAM_GOOD;
        member.slot = 1;
        member.coachTeam = TEAM_NONE;
        refreshLobby(lobby, ctx.clock.now());

        subscribeToLobby(ctx, ctx.steamId, lobby);
        publishLobby(ctx.services.lobby, lobby);
        ctx.reply({ eresult: SUCCESS });
        return true;
    }

    private abandonCurrentGame(ctx: RawMessageContext): boolean {
        if (currentLobby(ctx.steamId) === null && !requireSession(ctx)) {
            return true;
        }

        leaveCurrent(ctx, 0n);
        return true;
    }

    private leaveLobby(ctx: RawMessageContext): boolean {
        if (currentLobby(ctx.steamId) === null) {
            if (!requireSession(ctx)) {
                return true;
            }

            leavePublishedLobbyState(ctx);
        } else {
            leaveCurrent(ctx, 0n);
        }

        return true;
    }

    private joinLobby(ctx: HandlerContext<CMsgPracticeLobbyJoin, CMsgPracticeLobbyJoinResponse>): boolean {
        const lobbyId = ctx.request.lobbyId ?? 0n;
        const passKey = ctx.request.passKey ?? "";
        const lobby = store.lobbies.get(lobbyId) ?? null;
        let result = JOIN_INVALID_LOBBY;

        if (lobby === null) {
            result = JOIN_INVALID_LOBBY;
        } else if (lobby.state !== LOBBY_UI) {
            result = JOIN_ALREADY_IN_GAME;
        } else if (lobby.passKey !== "" && lobby.passKey !== passKey) {
            result = JOIN_BAD_PASSWORD;
        } else if (lobby.members.length >= MAX_MEMBERS && findMember(lobby, ctx.steamId) === null) {
            result = JOIN_FULL;
        } else {
            leaveCurrent(ctx, lobby.lobbyId);
            const member = ensureMember(lobby, ctx.steamId, ctx.accountId, ctx.personaName, ctx.clock.now(), ctx);
            if (member.steamId !== lobby.leaderSteamId) {
                member.team = TEAM_POOL;
                member.slot = 0;
                member.coachTeam = TEAM_NONE;
            }

            refreshLobby(lobby, ctx.clock.now());
            subscribeToLobby(ctx, ctx.steamId, lobby);
            ctx.reply({ result: JOIN_SUCCESS });
            // The joiner receives the full lobby in SOCacheSubscribed and the
            // join result; existing members receive the lobby mutation as
            // SOCacheUpdated so the host view changes without re-subscribing.
            broadcastLobby(ctx, lobby, ctx.steamId, false);
            publishLobby(ctx.services.lobby, lobby);
            return true;
        }

        ctx.reply({ result });
        return true;
    }

    private inviteToLobby(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgInviteToLobby) as CMsgInviteToLobby;
        const lobby = currentLobby(ctx.steamId);
        const targetSteamId = request.steamId ?? 0n;
        let userOffline = true;

        if (lobby !== null && targetSteamId !== 0n) {
            const invite = createInvite(lobby, ctx, targetSteamId);
            sendInvite(ctx, invite);
            userOffline = false;
        }

        ctx.reply<CMsgInvitationCreated>(Msg.GCInvitationCreated, Proto.CMsgInvitationCreated, {
            groupId: lobby?.lobbyId ?? 0n,
            steamId: targetSteamId,
            userOffline
        });
        return true;
    }

    private lobbyInviteResponse(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgLobbyInviteResponse) as CMsgLobbyInviteResponse;
        const lobbyId = request.lobbyId ?? 0n;
        const accepted = request.accept ?? false;
        const invite = takeInvite(lobbyId, ctx.steamId);
        if (invite !== null) {
            sendTo(ctx, ctx.steamId, Msg.SOCacheUnsubscribed, buildInviteUnsubscribed(invite.lobbyId));
        }

        if (!accepted || lobbyId === 0n) {
            return true;
        }

        const lobby = store.lobbies.get(lobbyId) ?? null;
        if (lobby === null) {
            return true;
        }

        joinLobbyState(ctx, lobby, "", true);
        return true;
    }

    private practiceLobbyList(ctx: HandlerContext<CMsgPracticeLobbyList, CMsgPracticeLobbyListResponse>): boolean {
        ctx.reply({
            lobbies: listLobbies(ctx.services.lobby, ctx.request.region ?? 0, ctx.request.gameMode ?? 0, ctx.steamId)
        });
        return true;
    }

    private friendPracticeLobbyList(
        ctx: HandlerContext<CMsgFriendPracticeLobbyListRequest, CMsgFriendPracticeLobbyListResponse>
    ): boolean {
        ctx.reply({ lobbies: listLobbies(ctx.services.lobby, 0, 0, ctx.steamId) });
        return true;
    }

    private lobbyList(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgLobbyList) as CMsgLobbyList;
        ctx.reply<CMsgLobbyListResponse>(Msg.GCLobbyListResponse, Proto.CMsgLobbyListResponse, {
            lobbies: listLobbies(ctx.services.lobby, request.serverRegion ?? 0, request.gameMode ?? 0, ctx.steamId)
        });
        return true;
    }

    private setDetails(ctx: HandlerContext<CMsgPracticeLobbySetDetails, CMsgGenericResult>): boolean {
        const lobby = currentLobby(ctx.steamId);
        if (lobby === null) {
            ctx.reply({ eresult: FAILURE });
            return true;
        }

        const teamsBefore = normalizeLobbyTeamDetails(lobby.teamDetails);
        applyDetails(lobby, ctx.request);
        dropForeignTeams(ctx, lobby, teamsBefore);
        refreshLobby(lobby, ctx.clock.now());
        broadcastLobby(ctx, lobby, 0n, false);
        publishLobby(ctx.services.lobby, lobby);
        ctx.reply({ eresult: SUCCESS });
        return true;
    }

    private setTeamSlot(ctx: HandlerContext<CMsgPracticeLobbySetTeamSlot, CMsgGenericResult>): boolean {
        const lobby = currentLobby(ctx.steamId);
        const member = lobby === null ? null : findMember(lobby, ctx.steamId);
        if (lobby === null || member === null) {
            ctx.reply({ eresult: FAILURE });
            return true;
        }

        const nextTeam = ctx.request.team ?? member.team;
        const nextSlot = ctx.request.slot ?? member.slot;
        if (nextTeam !== TEAM_POOL && slotOccupied(lobby, ctx.steamId, nextTeam, nextSlot)) {
            ctx.reply({ eresult: FAILURE });
            return true;
        }

        const previousTeam = member.team;
        member.team = nextTeam;
        member.slot = nextTeam === TEAM_POOL ? 0 : nextSlot;
        member.coachTeam = TEAM_NONE;
        if (previousTeam !== nextTeam) {
            releaseTeamOfSide(ctx, lobby, member, previousTeam);
        }
        member.lastSeen = ctx.clock.now();
        refreshLobby(lobby, ctx.clock.now());
        // The client sent this as a job and keeps it waiting for the reply. Answer it first: the lobby update that
        // follows rewrites the objects the waiting job still points at, and when the job resumed after that the
        // game called a destroyed object (pure virtual call) and closed.
        ctx.reply({ eresult: SUCCESS });
        broadcastLobby(ctx, lobby, 0n, false);
        publishLobby(ctx.services.lobby, lobby);
        return true;
    }

    private setCoach(ctx: HandlerContext<CMsgPracticeLobbySetCoach, CMsgGenericResult>): boolean {
        const lobby = currentLobby(ctx.steamId);
        const member = lobby === null ? null : findMember(lobby, ctx.steamId);
        if (lobby === null || member === null) {
            ctx.reply({ eresult: FAILURE });
            return true;
        }

        const coachTeam = ctx.request.team ?? TEAM_NONE;
        const previousTeam = member.team;
        if (previousTeam !== TEAM_POOL && previousTeam !== TEAM_SPECTATOR) {
            releaseTeamOfSide(ctx, lobby, member, previousTeam);
        }
        if (coachTeam === TEAM_NONE) {
            member.coachTeam = TEAM_NONE;
            member.team = TEAM_POOL;
            member.slot = 0;
        } else {
            member.coachTeam = coachTeam;
            member.team = TEAM_SPECTATOR;
            member.slot = 1;
        }

        member.lastSeen = ctx.clock.now();
        refreshLobby(lobby, ctx.clock.now());
        broadcastLobby(ctx, lobby, 0n, false);
        publishLobby(ctx.services.lobby, lobby);
        ctx.reply({ eresult: SUCCESS });
        return true;
    }

    private applyTeam(ctx: HandlerContext<CMsgApplyTeamToPracticeLobby, CMsgGenericResult>): boolean {
        const lobby = currentLobby(ctx.steamId);
        if (lobby !== null) {
            applyTeamToLobby(ctx, lobby);
            refreshLobby(lobby, ctx.clock.now());
            broadcastLobby(ctx, lobby, 0n, true);
            publishLobby(ctx.services.lobby, lobby);
        }

        ctx.reply({ eresult: SUCCESS });
        return true;
    }

    private kickLobbyMember(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgPracticeLobbyKick) as CMsgPracticeLobbyKick;
        kickMemberByAccountId(ctx, request.accountId ?? 0);
        return true;
    }

    private kickLobbyMemberFromTeam(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgPracticeLobbyKickFromTeam) as CMsgPracticeLobbyKickFromTeam;
        kickMemberByAccountId(ctx, request.accountId ?? 0);
        return true;
    }

    private balancedShuffleLobby(ctx: RawMessageContext): boolean {
        const lobby = currentLobby(ctx.steamId);
        if (lobby === null) {
            return true;
        }

        shuffleLobbyTeams(lobby);
        refreshLobby(lobby, ctx.clock.now());
        broadcastLobby(ctx, lobby, 0n, false);
        publishLobby(ctx.services.lobby, lobby);
        return true;
    }

    private flipLobbyTeams(ctx: RawMessageContext): boolean {
        const lobby = currentLobby(ctx.steamId);
        if (lobby === null) {
            return true;
        }

        flipLobbyTeams(lobby);
        refreshLobby(lobby, ctx.clock.now());
        broadcastLobby(ctx, lobby, 0n, false);
        publishLobby(ctx.services.lobby, lobby);
        return true;
    }

    private clearPracticeLobbyTeam(ctx: RawMessageContext): boolean {
        const lobby = currentLobby(ctx.steamId);
        const member = lobby === null ? null : findMember(lobby, ctx.steamId);
        if (lobby === null || member === null) {
            return true;
        }

        clearTeamDetailForMember(lobby, member);
        refreshLobby(lobby, ctx.clock.now());
        broadcastLobby(ctx, lobby, 0n, false);
        publishLobby(ctx.services.lobby, lobby);
        return true;
    }

    private destroyLobbyRequest(ctx: RawMessageContext): boolean {
        ctx.decode(Proto.CMsgDOTADestroyLobbyRequest) as CMsgDOTADestroyLobbyRequest;
        const lobby = currentLobby(ctx.steamId);
        ctx.reply<CMsgDOTADestroyLobbyResponse>(Msg.DestroyLobbyResponse, Proto.CMsgDOTADestroyLobbyResponse, {
            result:
                lobby === null
                    ? CMsgDOTADestroyLobbyResponse_Result.ErrorUnknown
                    : CMsgDOTADestroyLobbyResponse_Result.Success
        });

        if (lobby !== null) {
            destroyLobby(lobby, ctx, "destroy-request");
        }

        return true;
    }

    private steamDatagramTicket(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgClientToGCRequestSteamDatagramTicket);
        const serverSteamId = request.serverSteamId ?? 0n;
        const lobby = serverSteamId === 0n ? null : serverLobby(serverSteamId);
        ctx.logger.info(
            "Lobby: SteamDatagramTicket request server=" +
                serverSteamId +
                " found=" +
                (lobby === null ? "false" : "true")
        );
        // Legacy GC acknowledged the request through logging only. Current
        // clients also have an explicit response proto, so send an empty ticket
        // response to close the request without claiming SDR auth we do not own.
        ctx.reply(
            Msg.ClientToGCRequestSteamDatagramTicketResponse,
            Proto.CMsgClientToGCRequestSteamDatagramTicketResponse,
            {
                serializedTicket: new Uint8Array(0),
                message: lobby === null ? "server_not_found" : "ok"
            }
        );
        return true;
    }

    private launchLobby(ctx: HandlerContext<CMsgPracticeLobbyLaunch, CMsgGenericResult>): boolean {
        const lobby = currentLobby(ctx.steamId);
        if (lobby === null) {
            ctx.reply({ eresult: FAILURE });
            return true;
        }

        prepareLobbyForLaunch(ctx, lobby);
        markTeamsIncomplete(lobby);
        lobby.state = LOBBY_SERVER_SETUP;
        lobby.connect = "";
        lobby.gameStartTime = 0;
        lobby.gameState = GAME_INIT;
        lobby.realtimeStatsStartStopSent = false;
        // The region is the authoritative transport selector: 0 is the
        // owner's local/listen server, non-zero is a supervised dedicated server.
        lobby.lan = lobby.serverRegion === 0;
        refreshLobby(lobby, ctx.clock.now());
        broadcastLobby(ctx, lobby, 0n, false);
        publishLobby(ctx.services.lobby, lobby);

        let launchResult = SUCCESS;
        let launchError = "";
        if (lobby.serverRegion !== 0) {
            const map = lobby.customMapName === "" ? "dota" : lobby.customMapName;
            const result = ctx.services.lobby.startDedicatedServer(lobby.lobbyId, map);
            if (result !== null && result.started) {
                lobby.serverPort = result.port;
                ctx.logger.info(
                    "dedicated started lobby=" + lobby.lobbyId + " port=" + result.port + " state=" + result.state
                );
            } else {
                // Keep the selected region and lan=false: a failed dedicated start
                // must surface as a generic launch error, not silently turn the
                // lobby into a local game.
                lobby.state = LOBBY_UI;
                launchResult = FAILURE;
                launchError = "Unable to start the game server. Please try again later.";
                ctx.logger.info("dedicated start failed lobby=" + lobby.lobbyId + " error=" + (result?.error ?? ""));
            }

            refreshLobby(lobby, ctx.clock.now());
            broadcastLobby(ctx, lobby, 0n, false);
            publishLobby(ctx.services.lobby, lobby);
        }

        ctx.reply(launchError === "" ? { eresult: launchResult } : { eresult: launchResult, debugMessage: launchError });
        return true;
    }

    private gameServerHello(ctx: RawMessageContext): boolean {
        ctx.reply<CMsgClientWelcome>(Msg.GCGameServerWelcome, Proto.CMsgClientWelcome, {
            version: ctx.services.build.clientVersion(),
            gcSocacheFileVersion: WELCOME_VERSION
        });
        return true;
    }

    private gameServerInfo(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgGameServerInfo) as CMsgGameServerInfo;
        const lobby = serverLobby(ctx.steamId) ?? waitingLobby();
        if (lobby !== null) {
            updateServerInfo(lobby, ctx, request);
            attachServer(ctx, lobby, false);
        } else {
            // A local game (the client process is its own server) has no GC lobby: nothing is registered
            // and equip changes go to the owner client only (it reads them from its own SO cache).
            ctx.logger.info("server info steam=" + ctx.steamId + " without a lobby: no server registered");
        }

        return true;
    }

    private lanServerAvailable(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgLANServerAvailable) as CMsgLANServerAvailable;
        const lobby = store.lobbies.get(request.lobbyId ?? 0n) ?? null;
        if (lobby !== null) {
            attachServer(ctx, lobby, false);
        }

        return true;
    }

    private serverAvailable(ctx: RawMessageContext): boolean {
        const lobby = serverLobby(ctx.steamId) ?? waitingLobby();
        if (lobby !== null) {
            attachServer(ctx, lobby, true);
        }

        return true;
    }

    private lobbyInitialized(ctx: RawMessageContext): boolean {
        const lobby = serverLobby(ctx.steamId) ?? waitingLobby();
        if (lobby !== null) {
            attachServer(ctx, lobby, true);
        }

        return true;
    }

    private connectedPlayers(ctx: RawMessageContext): boolean {
        const lobby = serverLobby(ctx.steamId);
        if (lobby === null) {
            return true;
        }

        const request = ctx.decode(Proto.CMsgConnectedPlayers) as CMsgConnectedPlayers;
        const sendReason = request.sendReason ?? 0;
        const nextGameState = request.gameState ?? GAME_INIT;
        if (sendReason === CONNECTED_REASON_GAME_STATE || nextGameState !== GAME_INIT) {
            lobby.gameState = nextGameState;
        }

        if (sendReason === CONNECTED_REASON_GAME_STATE || sendReason === CONNECTED_REASON_PLAYER_HERO) {
            applyConnectedPlayers(lobby, request, ctx.clock.now());
        }

        if (lobby.gameState === GAME_HERO_SELECTION) {
            startRealtimeStats(ctx, lobby);
        }

        refreshLobby(lobby, ctx.clock.now());
        broadcastLobby(ctx, lobby, 0n, true);
        publishLobby(ctx.services.lobby, lobby);
        return true;
    }

    private playerFailedToConnect(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgDOTAPlayerFailedToConnect) as CMsgDOTAPlayerFailedToConnect;
        const lobby = serverLobby(ctx.steamId);
        if (lobby !== null) {
            const failedSteamId = firstSteamId(request.failedLoaders ?? request.abandonedLoaders ?? []);
            const member = findMember(lobby, failedSteamId);
            if (member !== null) {
                member.leaverStatus = LEAVER_DISCONNECTED;
            }

            lobby.state = LOBBY_UI;
            refreshLobby(lobby, ctx.clock.now());
            broadcastLobby(ctx, lobby, 0n, true);
            publishLobby(ctx.services.lobby, lobby);
        }

        return true;
    }

    private signOut(ctx: RawMessageContext): boolean {
        const request = ctx.decode(Proto.CMsgGameMatchSignOut) as CMsgGameMatchSignOut;
        const lobby = serverLobby(ctx.steamId);
        const matchId = lobby === null ? (request.matchId ?? 0n) : ensureMatchId(lobby);
        const recipients = lobby === null ? [] : lobby.members.map((member) => member.steamId);

        if (lobby !== null) {
            refreshLobby(lobby, ctx.clock.now());
            broadcastLobby(ctx, lobby, 0n, true);
            publishLobby(ctx.services.lobby, lobby);
        }

        ctx.reply<CMsgGameMatchSignoutResponse>(Msg.GCGameMatchSignOutResponse, Proto.CMsgGameMatchSignoutResponse, {
            matchId
        });

        const signedOut: CMsgGCToClientMatchSignedOut = { matchId };
        for (let i = 0; i < recipients.length; i++) {
            sendTo(ctx, recipients[i], Msg.GCToClientMatchSignedOut, signedOut);
        }

        return true;
    }

    private requestBatchPlayerResources(
        ctx: HandlerContext<
            CMsgServerToGCRequestBatchPlayerResources,
            CMsgServerToGCRequestBatchPlayerResourcesResponse
        >
    ): boolean {
        const accountIds = ctx.request.accountIds ?? [];
        const results: CMsgServerToGCRequestBatchPlayerResourcesResponse_Result[] = [];
        for (let i = 0; i < accountIds.length; i++) {
            const profile = ctx.services.profiles.get(accountIds[i]);
            const conduct = normalizeConduct(profile.conduct);
            results.push({
                accountId: accountIds[i],
                rank: profile.rankTier,
                rankCalibrated: profile.rankTier > 0,
                lowPriority: false,
                isNewPlayer: profile.lifetimeGames < 10,
                isGuidePlayer: false,
                // The dedicated server gates pausing and similar privileges on
                // these tier indices (not the raw score). Always publish the
                // top tier; the 0-10000 score fields keep carrying the value
                // the client displays. Sending the raw score here instead of a
                // tier made the client show "11".
                behaviorLevel: DOTABehaviorLevelt.DotaBehaviorLevelCoaching,
                commLevel: DOTACommLevelt.DotaCommLevelAlliedAbility,
                wins: profile.globalStats.gamesWon,
                losses: profile.globalStats.gamesLost,
                commScore: conduct.rawBehaviorScore,
                behaviorScore: conduct.rawBehaviorScore,
                rankUncertainty: 0
            });
        }

        ctx.reply({ results });
        return true;
    }

    private recentAccomplishments(
        ctx: HandlerContext<
            CMsgServerToGCRequestPlayerRecentAccomplishments,
            CMsgServerToGCRequestPlayerRecentAccomplishmentsResponse
        >
    ): boolean {
        const accountId = ctx.request.accountId ?? ctx.accountId;
        const heroId = ctx.request.heroId ?? 0;
        const player = ctx.services.stats.getRecentAccomplishments(accountId);
        const hero = ctx.services.stats.getHeroRecentAccomplishments(accountId, heroId);
        const accomplishments: CMsgRecentAccomplishments = {
            playerAccomplishments: {
                recentOutcomes: {
                    outcomes: player.recentOutcomes.outcomes,
                    matchCount: player.recentOutcomes.matchCount
                },
                totalRecord: { wins: player.totalRecord.wins, losses: player.totalRecord.losses },
                predictionStreak: player.predictionStreak,
                plusPredictionStreak: player.plusPredictionStreak,
                recentCommends: {
                    commends: player.recentCommends.commends,
                    matchCount: player.recentCommends.matchCount
                },
                firstMatchTimestamp: player.firstMatchTimestamp,
                lastMatch: mapRecentMatch(player.lastMatch),
                recentMvps: {
                    outcomes: player.recentMvps.outcomes,
                    matchCount: player.recentMvps.matchCount
                }
            },
            heroAccomplishments: {
                recentOutcomes: {
                    outcomes: hero.recentOutcomes.outcomes,
                    matchCount: hero.recentOutcomes.matchCount
                },
                totalRecord: { wins: hero.totalRecord.wins, losses: hero.totalRecord.losses },
                lastMatch: mapRecentMatch(hero.lastMatch)
            }
        };

        ctx.reply({
            result: SUCCESS,
            playerAccomplishments: accomplishments
        });
        return true;
    }

    tick(): void {
        const ctx = gc.createRawContext(0);
        const nowSeconds = Math.floor(Date.now() / 1000);
        const expired: LobbyState[] = [];
        const abandoned: LobbyState[] = [];
        const departed: Array<{ lobby: LobbyState; member: LobbyMemberState }> = [];
        store.lobbies.forEach((lobby) => {
            const timeout = lobby.state === LOBBY_SERVER_SETUP ? SERVER_SETUP_TIMEOUT_SECONDS : LOBBY_TIMEOUT_SECONDS;
            if (nowSeconds - lobby.updatedAt > timeout) {
                expired.push(lobby);
                return;
            }

            // The GC never sees a client disconnect, so a lobby whose game went away
            // (closed, crashed, or lost the server) would otherwise stay in the public
            // list until the hour-long timeout. Only the lobby screen is covered: a
            // running match is kept alive by its dedicated server.
            if (lobby.state !== LOBBY_UI) {
                return;
            }

            if (!ctx.services.party.userOnline(lobby.leaderSteamId)) {
                abandoned.push(lobby);
                return;
            }

            for (let i = 0; i < lobby.members.length; i++) {
                const member = lobby.members[i];
                if (member.steamId !== lobby.leaderSteamId && !ctx.services.party.userOnline(member.steamId)) {
                    departed.push({ lobby, member });
                }
            }
        });

        for (let i = 0; i < expired.length; i++) {
            destroyLobby(expired[i], undefined, "timeout");
        }

        for (let i = 0; i < abandoned.length; i++) {
            destroyLobby(abandoned[i], ctx, "host offline");
        }

        for (let i = 0; i < departed.length; i++) {
            const { lobby, member } = departed[i];
            if (store.lobbies.get(lobby.lobbyId) !== lobby) {
                continue;
            }

            removeLobbyMember(ctx, lobby, member, false);
            refreshLobby(lobby, ctx.clock.now());
            broadcastLobby(ctx, lobby, member.steamId, false);
            publishLobby(ctx.services.lobby, lobby);
        }
    }
}

function createLobbyState(ctx: HandlerContext<CMsgPracticeLobbyCreate, CMsgGenericResult>): LobbyState {
    const now = ctx.clock.now();
    const lobbyId = nextId(now);
    const lobby: LobbyState = {
        lobbyId,
        leaderSteamId: ctx.steamId,
        leaderAccountId: ctx.accountId,
        version: nextId(now),
        createdAt: now,
        updatedAt: now,
        state: LOBBY_UI,
        gameState: GAME_INIT,
        gameMode: DEFAULT_GAME_MODE,
        gameName: DEFAULT_LOBBY_NAME,
        serverRegion: DEFAULT_SERVER_REGION,
        cmPick: DEFAULT_CM_PICK,
        lan: DEFAULT_SERVER_REGION === 0,
        allowCheats: false,
        fillWithBots: false,
        allowSpectating: false,
        passKey: "",
        leagueId: 0,
        seriesType: 0,
        radiantSeriesWins: 0,
        direSeriesWins: 0,
        allchat: false,
        dotaTvDelay: LobbyDotaTVDelay.LobbyDotaTV120,
        customGameMode: "",
        customMapName: "",
        customDifficulty: 0,
        customGameId: 0n,
        customMinPlayers: 0,
        customMaxPlayers: 0,
        customGameCrc: 0n,
        customGameTimestamp: 0,
        customGamePenalties: false,
        visibility: DOTALobbyVisibility.Public,
        pauseSetting: LobbyDotaPauseSetting.Unlimited,
        selectionPriorityRules: DOTASelectionPriorityRules.KDOTASelectionPriorityRulesManual,
        botDifficultyRadiant: DOTABotDifficulty.BotDifficultyUnfair,
        botDifficultyDire: DOTABotDifficulty.BotDifficultyUnfair,
        botRadiant: 0n,
        botDire: 0n,
        numSpectators: 0,
        teamDetails: [],
        requestedHeroIds: [],
        requestedHeroTeams: [],
        serverSteamId: 0n,
        serverPort: DEFAULT_PORT,
        serverPublicIp: "",
        serverPrivateIp: "",
        connect: "",
        matchId: 0n,
        gameStartTime: 0,
        realtimeStatsStartStopSent: false,
        playerItemsServerSteamId: 0n,
        members: []
    };

    store.lobbies.set(lobby.lobbyId, lobby);
    ensureMember(lobby, ctx.steamId, ctx.accountId, ctx.personaName, now, ctx);
    return lobby;
}

function applyCreateRequest(lobby: LobbyState, request: CMsgPracticeLobbyCreate): void {
    lobby.passKey = request.passKey ?? lobby.passKey;
    const details = request.lobbyDetails;
    if (details != null) {
        applyDetails(lobby, details);
    } else {
        // Always guarantee 2 team_details entries even when the create
        // request carries no lobby_details, matching the legacy GC.
        lobby.teamDetails = normalizeLobbyTeamDetails(lobby.teamDetails);
    }

    normalizeLobbyLocation(lobby);
}

// A lobby only keeps a team the account that set the details belongs to: a member removed from a team still has it in the client's menus, and the
// client sends it with the lobby details. A team that was already in the lobby stays as it was.
function dropForeignTeams(ctx: GcContextBase, lobby: LobbyState, before: CLobbyTeamDetails[]): void {
    const own = ctx.services.teams.getForAccount(ctx.accountId).map((team) => team.teamId);
    lobby.teamDetails = normalizeLobbyTeamDetails(lobby.teamDetails);
    ctx.logger.info("Lobby: team details of account " + ctx.accountId + " = " + lobby.teamDetails.map((d) => d.teamId ?? 0).join(",") + ", own teams = " + own.join(","));
    for (let i = 0; i < lobby.teamDetails.length; i++) {
        const teamId = lobby.teamDetails[i].teamId ?? 0;
        if (teamId !== 0 && own.indexOf(teamId) < 0) {
            const previous = before[i];
            lobby.teamDetails[i] = previous !== undefined && previous.teamId === teamId ? previous : emptyLobbyTeamDetail();
        }
    }
}

// When a member leaves a side, the team set on that side goes with the member: it is cleared unless another member still on that side belongs to it.
function releaseTeamOfSide(ctx: GcContextBase, lobby: LobbyState, member: LobbyMemberState, side: number): void {
    const index = side === TEAM_GOOD ? 0 : side === TEAM_BAD ? 1 : -1;
    if (index < 0) {
        return;
    }

    lobby.teamDetails = normalizeLobbyTeamDetails(lobby.teamDetails);
    const teamId = lobby.teamDetails[index].teamId ?? 0;
    if (teamId === 0) {
        return;
    }

    const belongs = (accountId: number): boolean =>
        ctx.services.teams.getForAccount(accountId).some((team) => team.teamId === teamId);
    if (!belongs(member.accountId)) {
        return;
    }

    for (let i = 0; i < lobby.members.length; i++) {
        const other = lobby.members[i];
        if (other.steamId !== member.steamId && other.team === side && belongs(other.accountId)) {
            return;
        }
    }

    lobby.teamDetails[index] = emptyLobbyTeamDetail();
}

function applyDetails(lobby: LobbyState, details: CMsgPracticeLobbySetDetails): void {
    lobby.gameName = details.gameName ?? lobby.gameName;
    // Dota's client indexes team_details[0]/[1] directly for team banners;
    // the legacy GC always guarantees exactly 2 entries after applying
    // details (padding with empty/incomplete ones), never an empty array.
    lobby.teamDetails = normalizeLobbyTeamDetails(details.teamDetails ?? lobby.teamDetails);
    lobby.serverRegion = details.serverRegion ?? lobby.serverRegion;
    lobby.gameMode = details.gameMode ?? lobby.gameMode;
    lobby.cmPick = details.cmPick ?? lobby.cmPick;
    lobby.allowCheats = details.allowCheats ?? lobby.allowCheats;
    lobby.fillWithBots = details.fillWithBots ?? lobby.fillWithBots;
    lobby.allowSpectating = details.allowSpectating ?? lobby.allowSpectating;
    lobby.passKey = details.passKey ?? lobby.passKey;
    lobby.leagueId = details.leagueid ?? lobby.leagueId;
    lobby.seriesType = details.seriesType ?? lobby.seriesType;
    lobby.radiantSeriesWins = details.radiantSeriesWins ?? lobby.radiantSeriesWins;
    lobby.direSeriesWins = details.direSeriesWins ?? lobby.direSeriesWins;
    lobby.allchat = details.allchat ?? lobby.allchat;
    lobby.dotaTvDelay = details.dotaTvDelay ?? lobby.dotaTvDelay;
    lobby.lan = details.lan ?? lobby.lan;
    lobby.customGameMode = details.customGameMode ?? lobby.customGameMode;
    lobby.customMapName = details.customMapName ?? lobby.customMapName;
    lobby.customDifficulty = details.customDifficulty ?? lobby.customDifficulty;
    lobby.customGameId = details.customGameId ?? lobby.customGameId;
    lobby.customMinPlayers = details.customMinPlayers ?? lobby.customMinPlayers;
    lobby.customMaxPlayers = details.customMaxPlayers ?? lobby.customMaxPlayers;
    lobby.customGameCrc = details.customGameCrc ?? lobby.customGameCrc;
    lobby.customGameTimestamp = details.customGameTimestamp ?? lobby.customGameTimestamp;
    lobby.customGamePenalties = details.customGamePenalties ?? lobby.customGamePenalties;
    lobby.visibility = details.visibility ?? lobby.visibility;
    lobby.pauseSetting = details.pauseSetting ?? lobby.pauseSetting;
    lobby.selectionPriorityRules = details.selectionPriorityRules ?? lobby.selectionPriorityRules;
    lobby.botDifficultyRadiant = details.botDifficultyRadiant ?? lobby.botDifficultyRadiant;
    lobby.botDifficultyDire = details.botDifficultyDire ?? lobby.botDifficultyDire;
    lobby.botRadiant = details.botRadiant ?? lobby.botRadiant;
    lobby.botDire = details.botDire ?? lobby.botDire;
    lobby.requestedHeroIds = details.requestedHeroIds ?? lobby.requestedHeroIds;
    lobby.requestedHeroTeams = details.requestedHeroTeams ?? lobby.requestedHeroTeams;
    normalizeLobbyLocation(lobby);
}

function normalizeLobbyLocation(lobby: LobbyState): void {
    // Dota can send stale lan=true while carrying the persisted region.
    // Keep the region as source of truth so the lobby header and launch route agree.
    lobby.lan = lobby.serverRegion === 0;
}

function applyTeamToLobby(
    ctx: HandlerContext<CMsgApplyTeamToPracticeLobby, CMsgGenericResult>,
    lobby: LobbyState
): void {
    const member = findMember(lobby, ctx.steamId);
    const teamIndex = member === null ? -1 : member.team === TEAM_GOOD ? 0 : member.team === TEAM_BAD ? 1 : -1;
    if (teamIndex < 0) {
        return;
    }

    const requestedTeamId = ctx.request.teamId ?? 0;
    // Only a team the account belongs to can be applied: a removed member keeps the team in the client's menus until it refreshes.
    const selectedTeam =
        requestedTeamId === 0
            ? firstAccountTeam(ctx, ctx.accountId)
            : (ctx.services.teams.getForAccount(ctx.accountId).find((team) => team.teamId === requestedTeamId) ?? null);
    if (selectedTeam === null) {
        return;
    }

    lobby.teamDetails = normalizeLobbyTeamDetails(lobby.teamDetails);
    const oppositeIndex = teamIndex === 0 ? 1 : 0;
    if (lobby.teamDetails[oppositeIndex].teamId === selectedTeam.teamId) {
        lobby.teamDetails[oppositeIndex] = emptyLobbyTeamDetail();
    }

    lobby.teamDetails[teamIndex] = lobbyTeamDetail(selectedTeam);
}

function firstAccountTeam(
    ctx: HandlerContext<CMsgApplyTeamToPracticeLobby, CMsgGenericResult>,
    accountId: number
): DotaTeam | null {
    const teams = ctx.services.teams.getForAccount(accountId);
    return teams.length === 0 ? null : teams[0];
}

function lobbyTeamDetail(team: DotaTeam): CLobbyTeamDetails {
    return {
        teamName: team.name,
        teamTag: team.tag,
        teamId: team.teamId,
        teamLogo: team.logo,
        teamBaseLogo: team.baseLogo,
        teamBannerLogo: team.bannerLogo,
        teamComplete: true,
        teamLogoUrl: team.logoUrl,
        teamAbbreviation: team.abbreviation
    };
}

function markTeamsIncomplete(lobby: LobbyState): void {
    lobby.teamDetails = normalizeLobbyTeamDetails(lobby.teamDetails);
    for (let i = 0; i < lobby.teamDetails.length; i++) {
        lobby.teamDetails[i] = {
            ...lobby.teamDetails[i],
            teamComplete: false
        };
    }
}

function normalizeLobbyTeamDetails(details: CLobbyTeamDetails[]): CLobbyTeamDetails[] {
    const normalized = [emptyLobbyTeamDetail(), emptyLobbyTeamDetail()];
    for (let i = 0; i < details.length && i < normalized.length; i++) {
        normalized[i] = details[i];
    }

    return normalized;
}

function emptyLobbyTeamDetail(): CLobbyTeamDetails {
    return {
        teamName: "",
        teamTag: "",
        teamId: 0,
        teamLogo: 0n,
        teamBaseLogo: 0n,
        teamBannerLogo: 0n,
        teamComplete: false,
        teamLogoUrl: "",
        teamAbbreviation: ""
    };
}

function joinLobbyState(ctx: RawMessageContext, lobby: LobbyState, passKey: string, bypassPassword: boolean): boolean {
    if (lobby.state !== LOBBY_UI || (!bypassPassword && lobby.passKey !== "" && lobby.passKey !== passKey)) {
        return false;
    }
    if (lobby.members.length >= MAX_MEMBERS && findMember(lobby, ctx.steamId) === null) {
        return false;
    }

    leaveCurrent(ctx, lobby.lobbyId);
    const member = ensureMember(lobby, ctx.steamId, ctx.accountId, ctx.personaName, ctx.clock.now(), ctx);
    if (member.steamId !== lobby.leaderSteamId) {
        member.team = TEAM_POOL;
        member.slot = 0;
        member.coachTeam = TEAM_NONE;
    }

    refreshLobby(lobby, ctx.clock.now());
    subscribeToLobby(ctx, ctx.steamId, lobby);
    broadcastLobby(ctx, lobby, ctx.steamId, false);
    publishLobby(ctx.services.lobby, lobby);
    return true;
}

function currentLobby(steamId: bigint): LobbyState | null {
    const lobbyId = store.bySteam.get(steamId);
    return lobbyId === undefined ? null : (store.lobbies.get(lobbyId) ?? null);
}

export function isSteamIdInLobby(steamId: bigint): boolean {
    return currentLobby(steamId) !== null;
}

function serverLobby(steamId: bigint): LobbyState | null {
    const lobbyId = store.byServer.get(steamId);
    return lobbyId === undefined ? null : (store.lobbies.get(lobbyId) ?? null);
}

function waitingLobby(): LobbyState | null {
    let selected: LobbyState | null = null;
    store.lobbies.forEach((lobby) => {
        if (lobby.state === LOBBY_SERVER_SETUP && (selected === null || lobby.version > selected.version)) {
            selected = lobby;
        }
    });

    return selected;
}

function ensureMember(
    lobby: LobbyState,
    steamId: bigint,
    accountId: number,
    personaName: string,
    now: number,
    _ctx: GcContextBase
): LobbyMemberState {
    const existing = findMember(lobby, steamId);
    if (existing !== null) {
        existing.personaName = personaName === "" ? existing.personaName : personaName;
        existing.lastSeen = now;
        store.bySteam.set(steamId, lobby.lobbyId);
        return existing;
    }

    const member: LobbyMemberState = {
        steamId,
        accountId,
        personaName: personaName === "" ? "User" + accountId : personaName,
        team: steamId === lobby.leaderSteamId ? TEAM_GOOD : TEAM_POOL,
        slot: steamId === lobby.leaderSteamId ? 1 : 0,
        coachTeam: TEAM_NONE,
        heroId: 0,
        leaverStatus: LEAVER_DISCONNECTED,
        connectedOnce: false,
        lastSeen: now
    };
    lobby.members.push(member);
    store.bySteam.set(steamId, lobby.lobbyId);
    return member;
}

function findMember(lobby: LobbyState, steamId: bigint): LobbyMemberState | null {
    for (let i = 0; i < lobby.members.length; i++) {
        if (lobby.members[i].steamId === steamId) {
            return lobby.members[i];
        }
    }

    return null;
}

function slotOccupied(lobby: LobbyState, steamId: bigint, team: number, slot: number): boolean {
    for (let i = 0; i < lobby.members.length; i++) {
        const member = lobby.members[i];
        if (member.steamId !== steamId && member.team === team && member.slot === slot) {
            return true;
        }
    }

    return false;
}

function kickMemberByAccountId(ctx: RawMessageContext, accountId: number): void {
    const lobby = currentLobby(ctx.steamId);
    if (lobby === null || accountId === 0) {
        return;
    }

    const member = findMemberByAccountId(lobby, accountId);
    if (member === null) {
        return;
    }

    removeLobbyMember(ctx, lobby, member, true);
    refreshLobby(lobby, ctx.clock.now());
    broadcastLobby(ctx, lobby, member.steamId, false);
    publishLobby(ctx.services.lobby, lobby);
}

function findMemberByAccountId(lobby: LobbyState, accountId: number): LobbyMemberState | null {
    for (let i = 0; i < lobby.members.length; i++) {
        if (lobby.members[i].accountId === accountId) {
            return lobby.members[i];
        }
    }

    return null;
}

function removeLobbyMember(ctx: GcContextBase, lobby: LobbyState, member: LobbyMemberState, kicked: boolean): void {
    lobby.members = lobby.members.filter((candidate) => candidate.steamId !== member.steamId);
    store.bySteam.delete(member.steamId);

    if (kicked) {
        sendTo(ctx, member.steamId, DOTA_POPUP_MESSAGE_ID, {
            id: CMsgDOTAPopup_PopupID.KickedFromLobby,
            customText: lobby.gameName
        } as CMsgDOTAPopup);
    }

    sendTo(ctx, member.steamId, Msg.SOCacheUnsubscribed, buildLobbySoCacheUnsubscribed(lobby));
}

function shuffleLobbyTeams(lobby: LobbyState): void {
    const candidates = lobby.members.filter(
        (member) => member.coachTeam === TEAM_NONE && (member.team === TEAM_GOOD || member.team === TEAM_BAD)
    );
    const ordered = candidates.slice().sort((left, right) => {
        if (left.slot !== right.slot) {
            return left.slot - right.slot;
        }

        return left.accountId - right.accountId;
    });

    for (let i = 0; i < ordered.length; i++) {
        ordered[i].team = i % 2 === 0 ? TEAM_GOOD : TEAM_BAD;
        ordered[i].slot = Math.floor(i / 2) + 1;
    }

    clearTeamDetail(lobby, TEAM_GOOD);
    clearTeamDetail(lobby, TEAM_BAD);
}

function flipLobbyTeams(lobby: LobbyState): void {
    for (let i = 0; i < lobby.members.length; i++) {
        const member = lobby.members[i];
        if (member.team === TEAM_GOOD) {
            member.team = TEAM_BAD;
        } else if (member.team === TEAM_BAD) {
            member.team = TEAM_GOOD;
        }
    }

    lobby.teamDetails = normalizeLobbyTeamDetails(lobby.teamDetails);
    const radiant = { ...lobby.teamDetails[0] };
    lobby.teamDetails[0] = { ...lobby.teamDetails[1] };
    lobby.teamDetails[1] = radiant;
}

function clearTeamDetailForMember(lobby: LobbyState, member: LobbyMemberState): void {
    clearTeamDetail(lobby, member.team);
}

function clearTeamDetail(lobby: LobbyState, team: number): void {
    lobby.teamDetails = normalizeLobbyTeamDetails(lobby.teamDetails);
    if (team === TEAM_GOOD) {
        lobby.teamDetails[0] = emptyLobbyTeamDetail();
    } else if (team === TEAM_BAD) {
        lobby.teamDetails[1] = emptyLobbyTeamDetail();
    }
}

function leaveCurrent(ctx: GcContextBase, keepLobbyId: bigint): void {
    const lobby = currentLobby(ctx.steamId);
    if (lobby === null || lobby.lobbyId === keepLobbyId) {
        return;
    }

    const destroy = lobby.leaderSteamId === ctx.steamId || lobby.members.length <= 1;
    if (destroy) {
        destroyLobby(lobby, ctx, "leave");
        return;
    }

    const member = findMember(lobby, ctx.steamId);
    if (member !== null) {
        removeLobbyMember(ctx, lobby, member, false);
    }
    refreshLobby(lobby, ctx.clock.now());
    broadcastLobby(ctx, lobby, ctx.steamId, false);
    publishLobby(ctx.services.lobby, lobby);
}

function leavePublishedLobbyState(ctx: GcContextBase): void {
    const snapshots = ctx.services.lobby.listSnapshots();
    for (let i = 0; i < snapshots.length; i++) {
        const snapshot = snapshots[i];
        if (snapshot.state !== LOBBY_UI || !snapshot.players.some((player) => player.steamId === ctx.steamId)) {
            continue;
        }

        ctx.send(
            Msg.SOCacheUnsubscribed,
            Proto.CMsgSOCacheUnsubscribed,
            buildLobbySoCacheUnsubscribedForId(snapshot.lobbyId)
        );
        ctx.services.lobby.removeSnapshot(snapshot.lobbyId);
    }
}

function destroyLobby(lobby: LobbyState, ctx: GcContextBase | undefined, reason: string): void {
    const unsubscribe = ctx === undefined ? null : buildLobbySoCacheUnsubscribed(lobby);
    for (let i = 0; i < lobby.members.length; i++) {
        store.bySteam.delete(lobby.members[i].steamId);
        if (ctx !== undefined && unsubscribe !== null) {
            sendTo(ctx, lobby.members[i].steamId, Msg.SOCacheUnsubscribed, unsubscribe);
        }
    }

    if (lobby.serverSteamId !== 0n) {
        store.byServer.delete(lobby.serverSteamId);
        if (ctx !== undefined && unsubscribe !== null) {
            sendTo(ctx, lobby.serverSteamId, Msg.SOCacheUnsubscribed, unsubscribe);
            ctx.services.lobby.releaseDedicatedServer(lobby.lobbyId, reason);
        }
    }

    store.lobbies.delete(lobby.lobbyId);
    // An invitation to a lobby that no longer exists is a ghost: players would keep receiving it at every GC hello.
    const staleInvites = Array.from(store.invites.values()).filter((invite) => invite.lobbyId === lobby.lobbyId);
    for (let i = 0; i < staleInvites.length; i++) {
        store.invites.delete(staleInvites[i].inviteId);
    }

    if (ctx !== undefined) {
        ctx.services.lobby.removeSnapshot(lobby.lobbyId);
    }
}

function refreshLobby(lobby: LobbyState, now: number): void {
    lobby.version = nextId(now);
    lobby.updatedAt = now;
}

function attachServer(ctx: RawMessageContext, lobby: LobbyState, markRun: boolean): void {
    const previousServerSteamId = lobby.serverSteamId;
    lobby.serverSteamId = ctx.steamId;
    if (previousServerSteamId !== 0n && previousServerSteamId !== ctx.steamId) {
        lobby.playerItemsServerSteamId = 0n;
    }

    store.byServer.set(ctx.steamId, lobby.lobbyId);
    if (lobby.serverPort === 0) {
        lobby.serverPort = DEFAULT_PORT;
    }

    if (markRun) {
        ensureMatchId(lobby);
        lobby.state = LOBBY_RUN;
        lobby.lan = lobby.serverRegion === 0;
        lobby.connect = buildConnectString(ctx.services.lobby, lobby);
        lobby.gameStartTime = lobby.gameStartTime === 0 ? ctx.clock.now() : lobby.gameStartTime;
        for (let i = 0; i < lobby.members.length; i++) {
            lobby.members[i].leaverStatus = LEAVER_NONE;
        }
        startRealtimeStats(ctx, lobby);
    } else if (lobby.state !== LOBBY_RUN) {
        // Dedicated flow is two-stage: 4508/GameServerInfo installs the
        // SERVER_SETUP cache, then 4506/7034 promotes the same server to RUN.
        lobby.state = LOBBY_SERVER_SETUP;
    }

    refreshLobby(lobby, ctx.clock.now());
    if (lobby.playerItemsServerSteamId !== lobby.serverSteamId) {
        // Player cosmetics reach the game server as two owner-scoped SO cache
        // subscriptions: service 0 announces the player owner and service 1
        // carries the equipped CSOEconItem objects. Hero items and global
        // loadout effects are both normal econ items; their equippedState
        // (class/slot) tells Dota where to render them. Dedicated servers get
        // this during GameServerInfo before RUN; listen/local servers may first
        // become addressable on LANServerAvailable/ServerAvailable, so send it
        // once to the first SteamID that actually owns the match.
        sendLobbyPlayerItemsToServer(ctx, lobby);
        lobby.playerItemsServerSteamId = lobby.serverSteamId;
    }
    // The dedicated server must receive the full SO cache subscribe BEFORE any
    // incremental update for the same owner - a client-side SO cache can't
    // meaningfully apply an update to an object it hasn't subscribed to yet.
    // The legacy (known-working) GC implementation always subscribed the server
    // first; this used to broadcast the update first instead, which is the
    // likely cause of dedicated servers rejecting remote client connections
    // with NETWORK_DISCONNECT_REJECT_NOLOBBY despite the lobby/GC assignment
    // otherwise working. The server already gets the complete state via the
    // subscribe below, so it doesn't need the separate broadcast too.
    sendTo(ctx, lobby.serverSteamId, Msg.SOCacheSubscribed, buildLobbySoCacheSubscribed(ctx, lobby, false));
    broadcastLobby(ctx, lobby, 0n, false);
    publishLobby(ctx.services.lobby, lobby);
}

function updateServerInfo(lobby: LobbyState, ctx: RawMessageContext, request: CMsgGameServerInfo): void {
    lobby.serverPort = request.serverPort ?? lobby.serverPort;
    lobby.serverPublicIp = ipFromUint32(request.serverPublicIpAddr ?? 0);
    lobby.serverPrivateIp = ipFromUint32(request.serverPrivateIpAddr ?? 0);
    ctx.logger.info(
        "server info steam=" +
            ctx.steamId +
            " lobby=" +
            lobby.lobbyId +
            " port=" +
            lobby.serverPort +
            " public=" +
            lobby.serverPublicIp +
            " private=" +
            lobby.serverPrivateIp
    );
}

function buildConnectString(services: DotaLobbyService, lobby: LobbyState): string {
    const fallback = lobby.serverPrivateIp === "" ? "127.0.0.1" : lobby.serverPrivateIp;
    // The advertised endpoint is resolved by the server runtime from the central
    // Server:AdvertisedIp setting; the GC only passes the game-reported values.
    // Local (region 0) games are hosted by a player's own client, so the endpoint
    // must be that host's address, never the SKYNET server's. Dedicated games run
    // on the SKYNET host and keep the server-side resolution.
    const ips = services
        .resolveGameServerConnectIps(lobby.serverPublicIp, lobby.serverPrivateIp, fallback, lobby.lan)
        .split(" ");
    const endpoints: string[] = [];
    for (let i = 0; i < ips.length; i++) {
        const ip = ips[i].trim();
        if (ip !== "") {
            endpoints.push(ip + ":" + lobby.serverPort);
        }
    }

    if (endpoints.length === 0) {
        endpoints.push(fallback + ":" + lobby.serverPort);
    }

    // The game reads "public private" (the original GC's GetConnect always sends both, and so does the real one,
    // seq114 of the capture), so with a single address, or two equal ones, the second entry repeats the first.
    // Removing the duplicate left the game with a connect string it does not use.
    if (endpoints.length === 1) {
        endpoints.push(endpoints[0]);
    }

    return endpoints.join(" ");
}

function startRealtimeStats(ctx: RawMessageContext, lobby: LobbyState): void {
    if (lobby.serverSteamId === 0n || lobby.realtimeStatsStartStopSent) {
        return;
    }

    const payload: CMsgGCToServerRealtimeStatsStartStop = { delayed: true };
    ctx.services.lobby.queueMessage(
        lobby.serverSteamId,
        Msg.GCToServerRealtimeStatsStartStop,
        ctx.encode(Proto.CMsgGCToServerRealtimeStatsStartStop, payload),
        true
    );
    lobby.realtimeStatsStartStopSent = true;
}

function sendLobbyPlayerItemsToServer(ctx: RawMessageContext, lobby: LobbyState): void {
    if (lobby.serverSteamId === 0n) {
        return;
    }

    // Dedicated/listen servers need every player's econ owner cache, not just
    // the lobby cache. Target this SOCacheSubscribed at the server SteamID so
    // the server owns each member's CSOEconItem list before RUN/hero spawn.
    // Without this step items can appear equipped in the client UI while the
    // in-game hero uses defaults because the server never saw equippedState.
    for (let i = 0; i < lobby.members.length; i++) {
        const member = lobby.members[i];
        const inventory = ctx.services.items.getInventory(member.steamId);
        const ownerSync = inventory.version === 0n ? 1n : inventory.version;
        sendTo(
            ctx,
            lobby.serverSteamId,
            Msg.SOCacheSubscribed,
            buildGameOwnerSoCacheSubscribedForInventory(inventory, ownerSync)
        );
        sendTo(
            ctx,
            lobby.serverSteamId,
            Msg.SOCacheSubscribed,
            buildEconSoCacheSubscribedForInventory(ctx, inventory, {
                onlyEquipped: true,
                econObjectsOnly: true,
                syncVersion: ownerSync
            })
        );
    }
}

function applyConnectedPlayers(lobby: LobbyState, request: CMsgConnectedPlayers, now: number): void {
    const connected = request.connectedPlayers ?? [];
    for (let i = 0; i < connected.length; i++) {
        const player = connected[i];
        const steamId = player.steamId ?? 0n;
        const member = findMember(lobby, steamId);
        if (member !== null) {
            member.heroId = player.heroId ?? member.heroId;
            member.leaverStatus = LEAVER_NONE;
            member.connectedOnce = true;
            member.lastSeen = now;
        }
    }

    const disconnected = request.disconnectedPlayers ?? [];
    for (let i = 0; i < disconnected.length; i++) {
        const player = disconnected[i];
        const member = findMember(lobby, player.steamId ?? 0n);
        if (member !== null) {
            member.leaverStatus = LEAVER_DISCONNECTED;
            member.lastSeen = now;
        }
    }
}

function prepareLobbyForLaunch(ctx: GcContextBase, lobby: LobbyState): void {
    if (lobby.allowSpectating) {
        let spectators = 0;
        for (let i = 0; i < lobby.members.length; i++) {
            const member = lobby.members[i];
            if (member.team === TEAM_POOL || member.team === TEAM_SPECTATOR) {
                member.team = TEAM_SPECTATOR;
                member.slot = 0;
                spectators += 1;
            }
        }

        lobby.numSpectators = spectators;
        return;
    }

    const removed: bigint[] = [];
    lobby.members = lobby.members.filter((member) => {
        const keep = member.team !== TEAM_POOL && member.team !== TEAM_SPECTATOR;
        if (!keep) {
            removed.push(member.steamId);
        }

        return keep;
    });

    for (let i = 0; i < removed.length; i++) {
        store.bySteam.delete(removed[i]);
        sendTo(ctx, removed[i], Msg.SOCacheUnsubscribed, buildLobbySoCacheUnsubscribed(lobby));
    }

    lobby.numSpectators = 0;
}

function ensureMatchId(lobby: LobbyState): bigint {
    if (lobby.matchId === 0n) {
        if (store.nextMatchId === 0n) {
            store.nextMatchId = BigInt(lobby.updatedAt) * 5n;
        }

        store.nextMatchId += 1n;
        lobby.matchId = store.nextMatchId;
    }

    return lobby.matchId;
}

function buildLobbySoCacheSubscribed(ctx: GcContextBase, lobby: LobbyState, remoteMember: boolean): CMsgSOCacheSubscribed {
    return {
        objects: [
            subscribedType(LOBBY_OBJECT_TYPE_ID, [ctx.encode(Proto.CSODOTALobby, buildLobbyObject(lobby, remoteMember))]),
            // Practice lobby caches include an empty bucket of type 2013 (matches the
            // capture). Pending lobby invites are a different SO type (2011), see
            // LOBBY_INVITE_SO_TYPE_ID.
            subscribedType(LOBBY_BUNDLE_BUCKET_TYPE_ID, [
                ctx.encode(Proto.CSODOTALobbyInvite, buildLobbyInviteObject())
            ]),
            subscribedType(LOBBY_STATIC_OBJECT_TYPE_ID, [
                ctx.encode(Proto.CSODOTAStaticLobby, buildStaticLobbyObject(lobby))
            ]),
            subscribedType(LOBBY_SERVER_OBJECT_TYPE_ID, [
                ctx.encode(Proto.CSODOTAServerLobby, buildServerLobbyObject(lobby))
            ]),
            subscribedType(LOBBY_SERVER_STATIC_OBJECT_TYPE_ID, [
                ctx.encode(Proto.CSODOTAServerStaticLobby, buildServerStaticLobbyObject(lobby))
            ])
        ],
        version: lobby.version,
        ownerSoid: { type: LOBBY_OWNER_TYPE, id: lobby.lobbyId }
    };
}

function buildLobbySoCacheUnsubscribed(lobby: LobbyState): CMsgSOCacheUnsubscribed {
    return buildLobbySoCacheUnsubscribedForId(lobby.lobbyId);
}

function buildLobbySoCacheUnsubscribedForId(lobbyId: bigint): CMsgSOCacheUnsubscribed {
    return {
        ownerSoid: { type: LOBBY_OWNER_TYPE, id: lobbyId }
    };
}

function buildLobbyMultipleObjects(
    ctx: GcContextBase,
    lobby: LobbyState,
    fullCache: boolean,
    remoteMember: boolean = false
): CMsgSOMultipleObjects {
    if (fullCache) {
        // A client subscribed to the lobby holds all five lobby objects, and they index each other by
        // member: the lobby (2004), the static lobby with the member names (2014), the server lobby (2015)
        // and the server static lobby (2016) must list the same members. The real GC resends the whole set
        // on every lobby update (captured from a real client: same order, no service id); updating only 2004
        // leaves the other objects one member short after a join and the game reads past them and crashes.
        return {
            objectsModified: [
                {
                    typeId: LOBBY_BUNDLE_BUCKET_TYPE_ID,
                    objectData: ctx.encode(Proto.CSODOTALobbyInvite, buildLobbyInviteObject())
                },
                {
                    typeId: LOBBY_SERVER_STATIC_OBJECT_TYPE_ID,
                    objectData: ctx.encode(Proto.CSODOTAServerStaticLobby, buildServerStaticLobbyObject(lobby))
                },
                {
                    typeId: LOBBY_OBJECT_TYPE_ID,
                    objectData: ctx.encode(Proto.CSODOTALobby, buildLobbyObject(lobby, remoteMember))
                },
                {
                    typeId: LOBBY_SERVER_OBJECT_TYPE_ID,
                    objectData: ctx.encode(Proto.CSODOTAServerLobby, buildServerLobbyObject(lobby))
                },
                {
                    typeId: LOBBY_STATIC_OBJECT_TYPE_ID,
                    objectData: ctx.encode(Proto.CSODOTAStaticLobby, buildStaticLobbyObject(lobby))
                }
            ],
            version: lobby.version,
            ownerSoid: { type: LOBBY_OWNER_TYPE, id: lobby.lobbyId }
        };
    }

    // The dedicated server is subscribed to the mutable lobby object only.
    const objectsModified: CMsgSOMultipleObjects_SingleObject[] = [
        {
            typeId: LOBBY_OBJECT_TYPE_ID,
            objectData: ctx.encode(Proto.CSODOTALobby, buildLobbyObject(lobby, remoteMember))
        }
    ];

    return {
        objectsModified,
        version: lobby.version,
        ownerSoid: { type: LOBBY_OWNER_TYPE, id: lobby.lobbyId },
        serviceId: LOBBY_SERVICE_ID
    };
}

// The real GC leaves a lobby field out while it has its default value (a practice lobby in the menu has no
// connect string, server, team details, pass key, custom game data, ...); only what is set goes on the wire.
// We used to send all of them explicitly (empty team details included) and a joined client crashes on the
// first lobby update that carries them.
function lobbyHasTeamDetails(details: CLobbyTeamDetails[]): boolean {
    return details.some(
        (detail) =>
            detail.teamName !== "" ||
            detail.teamTag !== "" ||
            detail.teamId !== 0 ||
            detail.teamLogo !== 0n ||
            detail.teamBaseLogo !== 0n ||
            detail.teamBannerLogo !== 0n ||
            detail.teamComplete ||
            detail.teamLogoUrl !== "" ||
            detail.teamAbbreviation !== ""
    );
}

// HOW A PLAYER WHO IS NOT THE HOST CONNECTS TO A LOCAL GAME (verified on two PCs, Dota 10982, LAN/ZeroTier)
//
// The host is a client that also runs the game server, so its lobby says "local": lan=true, server_region=0, and it
// connects to its own server by itself. Every OTHER member must see an ordinary remote server instead: lan=false and
// server_region=1. The original GC did exactly this (ServersHandler.Update serialises the lobby twice once the server
// is available and sends the second copy to everybody except the leader).
//
// With that, once the lobby reaches RUN the joiner's client logs
//     [Networking] Connect string '10.0.0.1:27015 10.0.0.1:27015' has multiple addresses. We are a player, so we will try direct connect
//     Remote Connect (10.0.0.1:27015)  ->  Opened Steam Net Connection ... UDP ...  ->  Connected to '10.0.0.1:27015'
// i.e. it connects by UDP straight to the host's address in `connect`. It needs BOTH halves: this per-recipient lan /
// region, and a `connect` of two entries "public private" (see buildConnectString).
//
// Without it (lan=true for everyone) the client ignores `connect` and does "Remote Connect ([G:1:<server id>])",
// a P2P connection by SteamID that times out after 10 s ("Timed out attempting to connect", reason 5003): the
// server does not relay the P2P signalling to a game-server identity. A lobby without server_id is no alternative
// either (the game then dials [I:0:0] / 0.0.0.0).
//
// The variant only applies in state RUN (that is when the original GC sends it) and only to members who are not the
// leader; the leader, the dedicated server and the lobby list keep lan / region as stored.
function isRemoteMember(lobby: LobbyState, steamId: bigint): boolean {
    return lobby.lan && lobby.state === LOBBY_RUN && steamId !== lobby.leaderSteamId;
}

function buildLobbyObject(lobby: LobbyState, remoteMember: boolean = false): CSODOTALobby {
    return {
        ...(lobby.connect !== "" ? { connect: lobby.connect } : {}),
        ...(lobby.serverSteamId !== 0n ? { serverId: lobby.serverSteamId } : {}),
        ...(lobbyHasTeamDetails(lobby.teamDetails) ? { teamDetails: lobby.teamDetails } : {}),
        ...(lobby.gameState !== 0 ? { gameState: lobby.gameState } : {}),
        ...(lobby.numSpectators !== 0 ? { numSpectators: lobby.numSpectators } : {}),
        ...(lobby.matchId !== 0n ? { matchId: lobby.matchId } : {}),
        ...(lobby.passKey !== "" ? { passKey: lobby.passKey } : {}),
        ...(lobby.customGameMode !== "" ? { customGameMode: lobby.customGameMode } : {}),
        ...(lobby.customMapName !== "" ? { customMapName: lobby.customMapName } : {}),
        ...(lobby.customDifficulty !== 0 ? { customDifficulty: lobby.customDifficulty } : {}),
        ...(lobby.customGameId !== 0n ? { customGameId: lobby.customGameId } : {}),
        ...(lobby.customMinPlayers !== 0 ? { customMinPlayers: lobby.customMinPlayers } : {}),
        ...(lobby.customMaxPlayers !== 0 ? { customMaxPlayers: lobby.customMaxPlayers } : {}),
        ...(lobby.customGameCrc !== 0n ? { customGameCrc: lobby.customGameCrc } : {}),
        ...(lobby.customGameTimestamp !== 0 ? { customGameTimestamp: lobby.customGameTimestamp } : {}),
        ...(lobby.customGamePenalties ? { customGamePenalties: lobby.customGamePenalties } : {}),
        ...(lobby.gameStartTime !== 0 ? { gameStartTime: lobby.gameStartTime } : {}),
        lobbyId: lobby.lobbyId,
        gameMode: lobby.gameMode,
        state: lobby.state,
        leaderId: lobby.leaderSteamId,
        lobbyType: 1,
        allowCheats: lobby.allowCheats,
        fillWithBots: lobby.fillWithBots,
        gameName: lobby.gameName,
        serverRegion: remoteMember ? 1 : lobby.serverRegion,
        cmPick: lobby.cmPick,
        allowSpectating: lobby.allowSpectating,
        leagueid: lobby.leagueId,
        penaltyLevelRadiant: 0,
        penaltyLevelDire: 0,
        seriesType: lobby.seriesType,
        radiantSeriesWins: lobby.radiantSeriesWins,
        direSeriesWins: lobby.direSeriesWins,
        allchat: lobby.allchat,
        dotaTvDelay: lobby.dotaTvDelay,
        lan: remoteMember ? false : lobby.lan,
        extraMessages: [{ id: LOBBY_EXTRA_MESSAGE_ID, contents: LOBBY_EXTRA_MESSAGE_CONTENTS }],
        visibility: lobby.visibility,
        previousMatchOverride: 0n,
        pauseSetting: lobby.pauseSetting,
        botDifficultyRadiant: lobby.botDifficultyRadiant,
        botDifficultyDire: lobby.botDifficultyDire,
        botRadiant: lobby.botRadiant,
        botDire: lobby.botDire,
        selectionPriorityRules: lobby.selectionPriorityRules,
        leagueNodeId: 0,
        leaguePhase: 0,
        withScenarioSave: false,
        allMembers: buildLobbyMembers(lobby),
        memberIndices: memberIndices(lobby.members.length),
        ...(lobby.requestedHeroIds.length > 0 ? { requestedHeroIds: lobby.requestedHeroIds } : {}),
        ...(lobby.requestedHeroTeams.length > 0 ? { requestedHeroTeams: lobby.requestedHeroTeams } : {}),
        lobbyCreationTime: lobby.createdAt
    };
}

function buildLobbyMembers(lobby: LobbyState): CSODOTALobbyMember[] {
    const members: CSODOTALobbyMember[] = [];
    for (let i = 0; i < lobby.members.length; i++) {
        const member = lobby.members[i];
        members.push({
            id: member.steamId,
            ...(member.heroId !== 0 ? { heroId: member.heroId } : {}),
            team: member.team,
            ...(member.slot !== 0 ? { slot: member.slot } : {}),
            leaverStatus: member.leaverStatus,
            coachTeam: member.coachTeam === TEAM_NONE ? undefined : member.coachTeam
        });
    }

    return members;
}

function buildStaticLobbyObject(lobby: LobbyState): CSODOTAStaticLobby {
    return {
        allMembers: lobby.members.map((member) => ({
            name: member.personaName
        })),
        isPlayerDraft: false
    };
}

function buildLobbyInviteObject(): CSODOTALobbyInvite {
    return {};
}

function buildServerLobbyObject(lobby: LobbyState): CSODOTAServerLobby {
    return {
        allMembers: lobby.members.map(() => ({}))
    };
}

function buildServerStaticLobbyObject(lobby: LobbyState): CSODOTAServerStaticLobby {
    return {
        allMembers: lobby.members.map((member) => ({
            steamId: member.steamId,
            wasMvpLastGame: false,
            isPlusSubscriber: true,
            favoriteTeamPacked: 0n,
            isSteamChina: false,
            bannedHeroIds: DEFAULT_SERVER_STATIC_BANNED_HERO_IDS
        })),
        postPatchStrategyTimeBuffer: 0
    };
}

function subscribedType(typeId: number, objectData: Uint8Array[]): CMsgSOCacheSubscribed_SubscribedType {
    return { typeId, objectData };
}

function memberIndices(count: number): number[] {
    const indices: number[] = [];
    for (let i = 0; i < count; i++) {
        indices.push(i);
    }

    return indices;
}

function broadcastLobby(ctx: GcContextBase, lobby: LobbyState, exceptSteamId: bigint, includeServer: boolean): void {
    // The dedicated server only holds the lobby object itself; every member holds the full set.
    const serverPayload = buildLobbyMultipleObjects(ctx, lobby, false);
    const memberPayload = buildLobbyMultipleObjects(ctx, lobby, true);
    const remotePayload = buildLobbyMultipleObjects(ctx, lobby, true, true);
    if (includeServer && lobby.serverSteamId !== 0n && lobby.serverSteamId !== exceptSteamId) {
        sendTo(ctx, lobby.serverSteamId, Msg.SOCacheUpdated, serverPayload);
    }

    for (let i = 0; i < lobby.members.length; i++) {
        const steamId = lobby.members[i].steamId;
        // Notify every subscribed member except the caller-designated one.
        // The leader is a lobby SO-cache subscriber too, so mutations the
        // leader triggers (rename, slot, apply-team) MUST reach the leader;
        // callers exclude only the acting client via exceptSteamId when the
        // acting client already received the state through subscribe/reply.
        if (steamId !== exceptSteamId) {
            sendTo(ctx, steamId, Msg.SOCacheUpdated, isRemoteMember(lobby, steamId) ? remotePayload : memberPayload);
        }
    }
}

function subscribeToLobby(ctx: GcContextBase, steamId: bigint, lobby: LobbyState): void {
    sendTo(ctx, steamId, Msg.SOCacheSubscribed, buildLobbySoCacheSubscribed(ctx, lobby, isRemoteMember(lobby, steamId)));
}

type LobbyOutboundMessage =
    | CMsgSOCacheSubscribed
    | CMsgSOCacheUnsubscribed
    | CMsgSOSingleObject
    | CMsgSOMultipleObjects
    | CMsgGCToClientMatchSignedOut
    | CMsgInvitationCreated
    | CMsgDOTAPopup
    | CMsgGenericResult;

function sendTo(ctx: GcContextBase, steamId: bigint, messageType: number, message: LobbyOutboundMessage): boolean {
    if (messageType === Msg.SOCacheSubscribed) {
        return sendTyped(ctx, steamId, messageType, Proto.CMsgSOCacheSubscribed, message as CMsgSOCacheSubscribed);
    }

    if (messageType === Msg.SOCacheUnsubscribed) {
        return sendTyped(ctx, steamId, messageType, Proto.CMsgSOCacheUnsubscribed, message as CMsgSOCacheUnsubscribed);
    }

    if (messageType === Msg.SOSingleObject) {
        return sendTyped(ctx, steamId, messageType, Proto.CMsgSOSingleObject, message as CMsgSOSingleObject);
    }

    if (messageType === Msg.SOCacheUpdated) {
        return sendTyped(ctx, steamId, messageType, Proto.CMsgSOMultipleObjects, message as CMsgSOMultipleObjects);
    }

    if (messageType === DOTA_POPUP_MESSAGE_ID) {
        return sendTyped(ctx, steamId, messageType, Proto.CMsgDOTAPopup, message as CMsgDOTAPopup);
    }

    if (messageType === Msg.GCToClientMatchSignedOut) {
        return sendTyped(
            ctx,
            steamId,
            messageType,
            Proto.CMsgGCToClientMatchSignedOut,
            message as CMsgGCToClientMatchSignedOut
        );
    }

    if (messageType === Msg.GCInvitationCreated) {
        return sendTyped(ctx, steamId, messageType, Proto.CMsgInvitationCreated, message as CMsgInvitationCreated);
    }

    return sendTyped(ctx, steamId, messageType, Proto.CMsgGenericResult, message as CMsgGenericResult);
}

function sendTyped<TMessage>(
    ctx: GcContextBase,
    steamId: bigint,
    messageType: number,
    proto: ProtoDescriptor<TMessage>,
    message: TMessage
): boolean {
    const payload = ctx.encode(proto, message);
    if (steamId === ctx.steamId || steamId === 0n) {
        ctx.send(messageType, proto, message);
        return true;
    }

    return ctx.services.lobby.queueMessage(steamId, messageType, payload, true);
}

function publishLobby(services: DotaLobbyService, lobby: LobbyState): void {
    services.publishSnapshot(buildMatchSnapshot(lobby));
}

function buildMatchSnapshot(lobby: LobbyState): DotaLobbyMatchSnapshot {
    const players: DotaLobbyMatchPlayer[] = [];
    for (let i = 0; i < lobby.members.length; i++) {
        const member = lobby.members[i];
        players.push({
            steamId: member.steamId,
            accountId: member.accountId,
            personaName: member.personaName,
            team: member.team,
            slot: member.slot,
            coachTeam: member.coachTeam,
            heroId: member.heroId
        });
    }

    return {
        lobbyId: lobby.lobbyId,
        matchId: lobby.matchId,
        serverSteamId: lobby.serverSteamId,
        connect: lobby.connect,
        state: lobby.state,
        gameState: lobby.gameState,
        gameStartTime: lobby.gameStartTime,
        dedicated: !lobby.lan,
        players
    };
}

function listLobbies(
    _service: DotaLobbyService,
    region: number,
    gameMode: number,
    _requesterSteamId: bigint
): CMsgPracticeLobbyListResponseEntry[] {
    return collectLobbies(region, gameMode, true);
}

function collectLobbies(region: number, gameMode: number, strictRegion: boolean): CMsgPracticeLobbyListResponseEntry[] {
    const result: CMsgPracticeLobbyListResponseEntry[] = [];
    const seen = new Set<bigint>();
    store.lobbies.forEach((lobby) => {
        if (lobby.state !== LOBBY_UI) {
            return;
        }

        if (strictRegion && region !== 0 && lobby.serverRegion !== region) {
            return;
        }

        if (gameMode !== 0 && lobby.gameMode !== gameMode) {
            return;
        }

        seen.add(lobby.lobbyId);
        // Lobby browse responses intentionally keep the same compact shape as
        // the legacy GC. Dota only needs these fields to render/join a public
        // practice lobby; extra entry metadata has caused inconsistent browse
        // behavior between clients.
        result.push({
            id: lobby.lobbyId,
            leaderAccountId: lobby.leaderAccountId,
            name: lobby.gameName,
            gameMode: lobby.gameMode,
            players: lobby.members.length,
            serverRegion: lobby.serverRegion,
            requiresPassKey: lobby.passKey !== "",
            leagueId: 0
        });
    });

    // Public lobby browse is memory-owned like the legacy GC. Persisted match
    // snapshots are for reconnect/running-game recovery; advertising them as
    // practice lobbies creates ghost entries that cannot be joined because no
    // live lobby object exists in the TS store.
    return result;
}

function createInvite(lobby: LobbyState, ctx: GcContextBase, targetSteamId: bigint): LobbyInviteState {
    const invite: LobbyInviteState = {
        inviteId: nextId(ctx.clock.now()),
        lobbyId: lobby.lobbyId,
        targetSteamId,
        senderSteamId: ctx.steamId,
        senderName: ctx.personaName,
        createdAt: ctx.clock.now()
    };
    store.invites.set(invite.inviteId, invite);
    return invite;
}

function sendInvite(ctx: GcContextBase, invite: LobbyInviteState): void {
    sendTo(ctx, invite.targetSteamId, Msg.SOCacheSubscribed, buildInviteSubscribed(ctx, invite));
}

function buildInviteSubscribed(ctx: GcContextBase, invite: LobbyInviteState): CMsgSOCacheSubscribed {
    return {
        objects: [
            {
                typeId: LOBBY_INVITE_SO_TYPE_ID,
                objectData: [ctx.encode(Proto.CSODOTALobbyInvite, buildInviteObject(invite))]
            }
        ],
        version: invite.inviteId,
        ownerSoid: { type: LOBBY_INVITE_OWNER_TYPE, id: invite.lobbyId }
    };
}

function buildInviteUnsubscribed(lobbyId: bigint): CMsgSOCacheUnsubscribed {
    return { ownerSoid: { type: LOBBY_INVITE_OWNER_TYPE, id: lobbyId } };
}

function buildInviteObject(invite: LobbyInviteState): CSODOTALobbyInvite {
    const lobby = store.lobbies.get(invite.lobbyId);
    return {
        groupId: invite.lobbyId,
        senderId: invite.senderSteamId,
        senderName: invite.senderName,
        inviteGid: invite.inviteId,
        customGameId: lobby?.customGameId ?? 0n,
        customGameCrc: lobby?.customGameCrc ?? 0n,
        customGameTimestamp: lobby?.customGameTimestamp ?? 0,
        members: lobby?.members.map((member) => ({ name: member.personaName, steamId: member.steamId })) ?? []
    };
}

function emitCurrentLobbyInvites(ctx: GcContextBase): void {
    const pending = Array.from(store.invites.values());
    for (let i = 0; i < pending.length; i++) {
        const invite = pending[i];
        if (invite.targetSteamId !== ctx.steamId) {
            continue;
        }

        if (!store.lobbies.has(invite.lobbyId)) {
            store.invites.delete(invite.inviteId);
            continue;
        }

        sendInvite(ctx, invite);
    }
}

function takeInvite(lobbyId: bigint, targetSteamId: bigint): LobbyInviteState | null {
    let selected: LobbyInviteState | null = null;
    const invites = Array.from(store.invites.values());
    for (let i = 0; i < invites.length; i++) {
        const invite = invites[i];
        if (invite.lobbyId === lobbyId && invite.targetSteamId === targetSteamId) {
            selected = invite;
        }
    }

    if (selected !== null) {
        store.invites.delete(selected.inviteId);
    }

    return selected;
}

function firstSteamId(values: bigint[]): bigint {
    return values.length === 0 ? 0n : values[0];
}

function mapRecentMatch(source: DotaPlayerRecentMatchInfo | null): CMsgPlayerRecentMatchInfo | undefined {
    if (source === null) {
        return undefined;
    }

    return {
        matchId: source.matchId,
        timestamp: source.timestamp,
        duration: source.duration,
        win: source.win,
        heroId: source.heroId,
        kills: source.kills,
        deaths: source.deaths,
        assists: source.assists
    };
}

function nextId(nowSeconds: number): bigint {
    store.nextId = (store.nextId % 16777215n) + 1n;
    return (BigInt(nowSeconds) << 24n) + store.nextId;
}

function ipFromUint32(value: number): string {
    if (value === 0) {
        return "";
    }

    // Steam/Dota IPv4 values are host-order uint32: the first octet is the
    // most significant byte (0x01020304 is 1.2.3.4).
    const a = (value >>> 24) & 255;
    const b = (value >>> 16) & 255;
    const c = (value >>> 8) & 255;
    const d = value & 255;
    return a + "." + b + "." + c + "." + d;
}
