// Battlerite backend module (slice 1b): boot reads and login, aligned with a real capture. Disabled in backend.json
// until the x86 hook exists. Chat (BOSH on chat2) is not served here: see the README.
import { backend, BackendRequest, Handler, log } from "../framework/backend";
import { handleAccount, handleGameDataInfo, handleSteamInfo } from "./modules/account";
import { handleRefresh, handleSteamAuth, handleValidate, handleVersion } from "./modules/auth";
import * as boot from "./modules/boot";
import { accessDenied, errorReply, methodNotAllowed, notFoundHtml } from "./modules/http";
import { MAX_BODY_BYTES } from "./modules/limits";
import { rtmHandlers } from "./modules/rtm";
import * as stat from "./modules/static";

const app = backend();

// Oversized bodies are refused before any route reads them.
app.use((req) => (req.body.length > MAX_BODY_BYTES ? errorReply(413, "request too large") : null));

// API paths that exist: a known path with another method is a 405.
const apiPaths: Record<string, boolean> = {};

function api(method: string, path: string, handler: Handler): void {
    apiPaths[path] = true;
    app.route(method, path, handler);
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
api("GET", "/match-lobby/public/get-all/v1", boot.handleLobbies);
api("POST", "/matchmaking/leave/v1", boot.handleEmpty);

api("GET", "/ranking/seasons/current", boot.handleSeasonCurrent);
api("GET", "/ranking/seasons/rewards", boot.handleSeasonRewards);
api("POST", "/ranking/teams/v2", boot.handleTeams);

api("GET", "/quest/user/v1", boot.handleQuestState);
api("POST", "/quest/getsponsor/v1", boot.handleSponsor);
api("POST", "/quest/reward/claim/v3", boot.handleClaim);
api("POST", "/quest/reward/claim/ack/v3", boot.handleClaimAck);

api("POST", "/docs/get/v1", boot.handleDocs);
api("GET", "/twitch/all-streams", boot.handleStreams);

// Static hosts (the paths do not overlap the API ones).
app.get("/live/Regions.def.json", stat.handleRegionList);
app.get("/live/AccountVanity/Pictures/:file", stat.handleAvatar);
app.get("/steam/regions/steam/meta.json", stat.handleLandingMeta);
app.get("/steam/regions/steam/:version/:kind/:lang/entries.json", stat.handleLandingEntries);
app.get("/steam/images/:file", stat.handleLandingImage);

app.ws("/connect", rtmHandlers);

const STATIC_HOSTS = ["client-files.battlerite.net", "landingpage.battlerite.net"];

// Anything else on a claimed host: answered locally, never forwarded, with a log line so gaps are visible.
app.any("/*rest", (req: BackendRequest) => {
    log.warn(`unhandled ${req.method} ${String(req.host).slice(0, 64)} len=${String(req.path).length}`);
    if (STATIC_HOSTS.indexOf(String(req.host).toLowerCase()) >= 0) {
        return accessDenied();
    }
    return apiPaths[req.path] === true ? methodNotAllowed() : notFoundHtml();
});

export async function handle(): Promise<boolean> {
    return await app.dispatch();
}

export async function handleWs(): Promise<boolean> {
    return await app.dispatchWs();
}
