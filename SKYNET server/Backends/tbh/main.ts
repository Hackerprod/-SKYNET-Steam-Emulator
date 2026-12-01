// Backend module for the game's online service: login, server functions, data upload, telemetry and the content host.
import { backend, log, res, time } from "../framework/backend";
import { handleAuthorize } from "./modules/auth";
import { handleContentFile, handleManifest } from "./modules/cdn";
import { handleBackendFunction, handleDataSnap } from "./modules/functions";
import { notificationHandlers } from "./modules/notification";
import { backendError } from "./modules/util";

const app = backend();

const GAME_VERSION_BODY = '{"version":"1.3.2","type":2}';
const NO_CONTENT_ETAG = 'W/"2-vyGp6PvFo4RvsFtPoIWeCReyIC8"';

// auth host
app.get("/game/setting/v1", () =>
    res.empty(204, [
        ["Access-Control-Allow-Origin", "*"],
        ["Etag", NO_CONTENT_ETAG]
    ])
);
app.post("/federation/single/v1.3/authorize", (req) => handleAuthorize(req));

// api host
app.get("/data/setting/version/s", () =>
    res.text(GAME_VERSION_BODY, 200, "application/json; charset=utf-8", [
        ["Etag", 'W/"1c-DJYS8eOLTn/0rjRBE7t9oSai82k"']
    ])
);
app.get("/data/time/v1", () => res.text(`{"utcTime":"${time.isoNow()}"}`, 200, "application/json"));
app.get("/object-storage/folders/snapshot/presigned", () => backendError(404, "NotFound", "not exist file"));
app.post("/backend-function/base/v1", (req) => handleBackendFunction(req));
app.post("/data/gameLog/v2/DataSnap/:n", (req) => handleDataSnap(req));

// telemetry host
app.put("/log/v1", () => res.text("OK", 200, "text/plain; charset=utf-8"));

// content host
app.get("/manifest.json", () => handleManifest());
app.get("/files/:dir/:name", (req) => handleContentFile(req));

// notification host: socket.io (engine.io v3) over a WebSocket
app.ws("/socket.io/", notificationHandlers());

// Anything else on a claimed host: the backend's own not-found body, and a log line so gaps are visible.
app.any("/*rest", (req) => {
    log.warn(`unhandled ${req.method} ${req.host}${req.path}`);
    return backendError(404, "NotFound", "not found");
});

export async function handle(): Promise<boolean> {
    return await app.dispatch();
}

export async function handleWs(): Promise<boolean> {
    return await app.dispatchWs();
}
