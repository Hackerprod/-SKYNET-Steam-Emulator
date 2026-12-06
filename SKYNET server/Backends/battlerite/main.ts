// Battlerite backend module (slice 1a): boot reads and login. Disabled in backend.json until the x86 hook exists.
import { backend, log, res } from "../framework/backend";
import { handleAccount, handleGameDataInfo, handleSteamInfo } from "./modules/account";
import { handleRefresh, handleSteamAuth, handleValidate, handleVersion } from "./modules/auth";
import { MAX_BODY_BYTES } from "./modules/limits";
import { rtmHandlers } from "./modules/rtm";
import { errorReply } from "./modules/wire";

const app = backend();

// Oversized bodies are refused before any route reads them.
app.use((req) => (req.body.length > MAX_BODY_BYTES ? errorReply(413, 1, "request too large") : null));

app.get("/auth/current-game-version/v1", handleVersion);
app.post("/auth/steam-async/v1", handleSteamAuth);
app.post("/auth/refresh/v1", handleRefresh);
app.post("/auth/validate/v1", handleValidate);

app.get("/account/v1", handleAccount);
app.get("/account/steam-info", handleSteamInfo);
app.get("/account/gamedata/info/v1", handleGameDataInfo);

app.ws("/connect", rtmHandlers);

// Anything else on a claimed host: answered locally, never forwarded, with a log line so gaps are visible.
app.any("/*rest", (req) => {
    log.warn(`unhandled ${req.method} ${String(req.host).slice(0, 64)} len=${String(req.path).length}`);
    return res.json({ status: 404, code: 0, message: "not found", property: "" }, 404);
});

export async function handle(): Promise<boolean> {
    return await app.dispatch();
}

export async function handleWs(): Promise<boolean> {
    return await app.dispatchWs();
}
