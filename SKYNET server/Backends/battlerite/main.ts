// Battlerite backend module: login, the boot reads, the legal terms, profile, social, ranking and matchmaking answers
// of the game, aligned with a real capture, plus the lobby services and the chat (BOSH on chat2). Claims the API, realtime
// proxy and chat hosts (see backend.json); the static hosts stay on the real services.
import { backend, BackendRequest, BackendResponse, Handler, log, res } from "../framework/backend";
import * as chat from "./modules/chat";
import { CHAT_HOST } from "./modules/chatcore";
import { handleAccount, handleGameDataInfo, handleSteamInfo } from "./modules/account";
import { handleRefresh, handleSteamAuth, handleValidate, handleVersion } from "./modules/auth";
import * as boot from "./modules/boot";
import { secured } from "./modules/boot";
import { accessDenied, errorReply, methodNotAllowed, notFoundHtml } from "./modules/http";
import { MAX_BODY_BYTES } from "./modules/limits";
import * as lobbies from "./modules/lobbies";
import * as matchmaking from "./modules/matchmaking";
import * as profile from "./modules/profile";
import * as ranking from "./modules/ranking";
import * as rewards from "./modules/rewards";
import { rtmHandlers } from "./modules/rtm";
import * as social from "./modules/social";
import * as stat from "./modules/static";
import * as twitch from "./modules/twitch";
import { notSupported, UNSUPPORTED } from "./modules/unsupported";

const app = backend();

// Oversized bodies are refused before any route reads them.
app.use((req) => (req.body.length > MAX_BODY_BYTES ? errorReply(413, "request too large") : null));

const CLIENT_FILES = "client-files.battlerite.net";
const LANDING_PAGE = "landingpage.battlerite.net";
const STATIC_HOSTS = [CLIENT_FILES, LANDING_PAGE];
// The chat host answers its BOSH endpoint only; the API routes below belong to the API host.
const CHAT = CHAT_HOST;

function hostOf(req: BackendRequest): string {
    return String(req.host).toLowerCase();
}

// API paths that exist, with their methods: a known path with another method is a 405, OPTIONS lists the methods.
const apiMethods: Record<string, string[]> = {};

// HEAD answers like GET without a body.
function headOf(handler: Handler): Handler {
    return async (req: BackendRequest) => {
        const result = await handler(req);
        return result.kind === "respond"
            ? {
                  kind: "respond",
                  status: (result as BackendResponse).status,
                  headers: (result as BackendResponse).headers,
                  body: null
              }
            : result;
    };
}

// API routes belong to the API host: on a static host they are the CDN's AccessDenied.
function api(method: string, path: string, handler: Handler): void {
    if (apiMethods[path] === undefined) {
        apiMethods[path] = [];
    }
    apiMethods[path].push(method);
    const bound: Handler = (req: BackendRequest) =>
        STATIC_HOSTS.indexOf(hostOf(req)) >= 0 ? accessDenied() : hostOf(req) === CHAT ? notFoundHtml() : handler(req);
    app.route(method, path, bound);
    if (method === "GET") {
        app.route("HEAD", path, headOf(bound));
    }
}

// Static routes answer on their own host only; elsewhere the request falls to the catch-all (the API's 404 page).
function onHost(host: string, handler: Handler): Handler {
    return (req: BackendRequest) => (hostOf(req) === host ? handler(req) : unknownPath(req));
}

function allowOf(path: string): string {
    return apiMethods[path].indexOf("GET") >= 0 ? "HEAD, GET, OPTIONS" : apiMethods[path].join(", ") + ", OPTIONS";
}

function unknownPath(req: BackendRequest): BackendResponse {
    log.warn(`unhandled ${req.method} ${String(req.host).slice(0, 64)} len=${String(req.path).length}`);
    if (STATIC_HOSTS.indexOf(hostOf(req)) >= 0) {
        return accessDenied();
    }
    if (apiMethods[req.path] !== undefined) {
        return req.method.toUpperCase() === "OPTIONS"
            ? res.text(allowOf(req.path), 200, "text/plain")
            : methodNotAllowed();
    }
    return notFoundHtml();
}

api("GET", "/auth/current-game-version/v1", handleVersion);
api("POST", "/auth/steam-async/v1", handleSteamAuth);
api("POST", "/auth/refresh/v1", handleRefresh);
api("POST", "/auth/validate/v1", handleValidate);
api("POST", "/auth/steam-users/users/v1", boot.handleSteamUsers);

api("GET", "/account/v1", handleAccount);
api("GET", "/account/steam-info", handleSteamInfo);
api("GET", "/account/gamedata/info/v1", handleGameDataInfo);
api("GET", "/account/freerotation/v1", boot.handleFreeRotation);
api("POST", "/account/schedules", boot.handleSchedules);
api("POST", "/account/news/info/v1", boot.handleNewsInfo);
api("POST", "/account/stats/session/start", boot.handleSuccess);
api("POST", "/account/stats/ui/events", boot.handleSuccess);
api("POST", "/account/profile/public/v1", boot.handleProfiles);
api("POST", "/account/public/v1", boot.handlePublicInventories);

api("GET", "/matches/regions/v1", boot.handleRegions);
api("GET", "/matches/sessions/player/v1", boot.handleEmpty);
api("POST", "/matches/sessions/player/v1", boot.handleEmpty);
api("GET", "/match-lobby/public/get-all/v1", lobbies.handleLobbyList);
api("GET", "/match-lobby/public/get/v1", lobbies.handleLobbyGet);
api("POST", "/match-lobby/public/update/v1", lobbies.handleLobbyUpdate);
api("PUT", "/match-lobby/public/ping/v1", lobbies.handleLobbyPing);
api("DELETE", "/match-lobby/public/remove/v1", lobbies.handleLobbyRemove);
api("POST", "/matchmaking/leave/v1", boot.handleEmpty);
api("POST", "/matchmaking/queue/v1", matchmaking.handleQueue);
api("POST", "/account/matchmaking-ticket/v1", matchmaking.handleMatchmakingTicket);

api("GET", "/ranking/seasons/current", boot.handleSeasonCurrent);
api("GET", "/ranking/seasons/rewards", boot.handleSeasonRewards);
api("POST", "/ranking/teams/v2", ranking.handleTeamsOfUsers);

api("GET", "/quest/user/v1", boot.handleQuestState);
api("POST", "/quest/getsponsor/v1", boot.handleSponsor);
api("POST", "/quest/reward/claim/v3", boot.handleClaim);
api("POST", "/quest/reward/claim/ack/v3", boot.handleClaimAck);

api("POST", "/docs/get/v1", boot.handleDocs);
api("GET", "/twitch/all-streams", boot.handleStreams);
api("POST", "/twitch/streams", boot.handleStreams);
api("POST", "/twitch/users", twitch.handleTwitchUsers);
api("GET", "/twitch/users", twitch.handleTwitchUserData);
api("GET", "/twitch/goods", twitch.handleTwitchGoods);

api("POST", "/account/legalterms/agree/v1", profile.handleLegalAgree);
api("POST", "/account/legalterms/agree/v2", profile.handleLegalAgree);
api("POST", "/account/tos/agree/v1", profile.handleAgreeVersion);
api("POST", "/account/pp/agree/v1", profile.handleAgreeVersion);
api("POST", "/account/name/available/v1", profile.handleNameAvailable);
api("POST", "/account/name/change/v1", profile.handleNameChange);
api("GET", "/account/profile/id/v1", profile.handleProfileId);
api("POST", "/account/profile/title/v1", profile.handleSetTitle);
api("POST", "/account/profile/picture/v1", profile.handleSetPicture);
api("POST", "/account/profile/display-flags/v1", profile.handleSetDisplayFlags);
api("GET", "/account/profile/email-verification-state/v1", profile.handleEmailState);
api("POST", "/account/profile/newsletter-opt-in/v1", profile.handleNewsletter);
api("POST", "/auth/steam-users/v1", boot.handleUsersFromSteamIds);

api("POST", "/account/lootbox/open", rewards.handleLootboxOpen);
api("POST", "/account/rewards/get/v1", rewards.handleRewardsGet);
api("POST", "/account/questrewards/get/v1", rewards.handleQuestRewardsGet);
api("GET", "/account/match-reward/v1", rewards.handleMatchReward);
api("POST", "/account/steam-group-award", rewards.handleGroupAward);
api("POST", "/quest/setsponsor/v1", rewards.handleSetSponsor);
api("POST", "/quest/sponsor/discard/v1", rewards.handleDiscardSponsor);
api("POST", "/ranking/seasons/leaguerewards", rewards.handleLeagueRewards);
api("POST", "/storage/save/v1", rewards.handleStorageSave);
api("POST", "/storage/load/v1", rewards.handleStorageLoad);
api("POST", "/storage/delete/v1", rewards.handleStorageDelete);

api("POST", "/social/users", social.handleSocialUsers);
api("POST", "/social/follow", social.handleFollow);
api("POST", "/social/unfollow", social.handleUnfollow);
api("GET", "/social/followers", social.handleFollowers);
api("GET", "/social/following", social.handleFollowing);
api("POST", "/social/add-friend-event", social.handleFriendEvent);
api("POST", "/social/friends-status-event", social.handleFriendEvent);
api("GET", "/social/home_timeline", social.handleTimeline);
api("GET", "/social/new_timeline", social.handleTimeline);
api("GET", "/social/trending", social.handleTimeline);
api("GET", "/social/user_timeline", social.handleTimeline);

api("POST", "/ranking/teams/create", ranking.handleTeamCreate);
api("POST", "/ranking/team", ranking.handleTeam);
api("POST", "/ranking/teams/repair", ranking.handleTeamRepair);
api("POST", "/ranking/teams/avatar", ranking.handleTeamAvatar);
api("POST", "/ranking/teams/name", ranking.handleTeamName);
api("POST", "/ranking/teams-from-id/v2", ranking.handleTeamsFromIds);
api("POST", "/ranking/public-team-data/v1", ranking.handleTeamsFromIds);
api("POST", "/leaderboards/get/v1", ranking.handleLeaderboard);

// Everything else the game knows (purchases, other platforms, posting, uploads, reports, game-server sessions).
for (const [method, path] of UNSUPPORTED) {
    api(
        method,
        path,
        secured((): BackendResponse => notSupported())
    );
}

// Static hosts (the paths do not overlap the API ones).
app.get("/live/Regions.def.json", onHost(CLIENT_FILES, stat.handleRegionList));
app.get("/live/AccountVanity/Pictures/:file", onHost(CLIENT_FILES, stat.handleAvatar));
app.get("/steam/regions/steam/meta.json", onHost(LANDING_PAGE, stat.handleLandingMeta));
app.get("/steam/regions/steam/:version/:kind/:lang/entries.json", onHost(LANDING_PAGE, stat.handleLandingEntries));
app.get("/steam/images/:file", onHost(LANDING_PAGE, stat.handleLandingImage));

// Chat (BOSH) on its own host.
app.post("/http-bind", onHost(CHAT, chat.handleBind));

app.ws("/connect", rtmHandlers);

// Anything else on a claimed host: answered locally, never forwarded, with a log line so gaps are visible.
app.any("/*rest", unknownPath);

export async function handle(): Promise<boolean> {
    return await app.dispatch();
}

export async function handleWs(): Promise<boolean> {
    return await app.dispatchWs();
}
