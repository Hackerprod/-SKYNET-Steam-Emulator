// Battlerite backend module (slice 1b): boot reads and login, aligned with a real capture. Disabled in backend.json
// until the x86 hook exists. Chat (BOSH on chat2) is not served here: see the README.
import { backend, BackendRequest, BackendResponse, Handler, log, res } from "../framework/backend";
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

const CLIENT_FILES = "client-files.battlerite.net";
const LANDING_PAGE = "landingpage.battlerite.net";
const STATIC_HOSTS = [CLIENT_FILES, LANDING_PAGE];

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
        STATIC_HOSTS.indexOf(hostOf(req)) >= 0 ? accessDenied() : handler(req);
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
app.get("/live/Regions.def.json", onHost(CLIENT_FILES, stat.handleRegionList));
app.get("/live/AccountVanity/Pictures/:file", onHost(CLIENT_FILES, stat.handleAvatar));
app.get("/steam/regions/steam/meta.json", onHost(LANDING_PAGE, stat.handleLandingMeta));
app.get("/steam/regions/steam/:version/:kind/:lang/entries.json", onHost(LANDING_PAGE, stat.handleLandingEntries));
app.get("/steam/images/:file", onHost(LANDING_PAGE, stat.handleLandingImage));

app.ws("/connect", rtmHandlers);

// Anything else on a claimed host: answered locally, never forwarded, with a log line so gaps are visible.
app.any("/*rest", unknownPath);

export async function handle(): Promise<boolean> {
    return await app.dispatch();
}

export async function handleWs(): Promise<boolean> {
    return await app.dispatchWs();
}
