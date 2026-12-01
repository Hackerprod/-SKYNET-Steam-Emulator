// Server-side function calls and the data upload endpoints of the game backend.
import { BackendRequest, BackendResponse, fixtures, json, log, res, store, time } from "../../framework/backend";
import { sessionUser } from "./auth";
import { backendError, epochToIsoSeconds, isoSecondsToEpoch, jsonQuote, randomInt31 } from "./util";

const NO_CONTENT_ETAG = 'W/"2-vyGp6PvFo4RvsFtPoIWeCReyIC8"';
const CLAIMABLE_KEY = '"claimableAt": "';
const NONCE_KEY = '"nonce": ';

// The result of a function call travels as a JSON document inside a JSON string.
function resultResponse(inner: string): BackendResponse {
    return res.text(`{"result":${jsonQuote(inner)}}`, 200, "application/json; charset=utf-8", [
        ["X-Powered-By", "Express"]
    ]);
}

// Gives the recorded document a fresh nonce (the number after the last "nonce" key).
function withFreshNonce(doc: string): string {
    const at = doc.lastIndexOf(NONCE_KEY);
    if (at < 0) {
        return doc;
    }
    let end = at + NONCE_KEY.length;
    while (end < doc.length && doc.charCodeAt(end) >= 48 && doc.charCodeAt(end) <= 57) {
        end = end + 1;
    }
    return `${doc.substring(0, at + NONCE_KEY.length)}${randomInt31()}${doc.substring(end)}`;
}

// Moves every claimableAt time so the first one is "now"; the spacing between them stays as recorded.
function withShiftedClaimTimes(doc: string): string {
    const parts = doc.split(CLAIMABLE_KEY);
    if (parts.length < 2) {
        return doc;
    }
    const delta = time.nowSec() - isoSecondsToEpoch(parts[1].substring(0, 20));
    const out: string[] = [parts[0]];
    for (let i = 1; i < parts.length; i++) {
        const part = parts[i];
        const shifted = epochToIsoSeconds(isoSecondsToEpoch(part.substring(0, 20)) + delta);
        out.push(`${shifted}${part.substring(20)}`);
    }
    return out.join(CLAIMABLE_KEY);
}

function remember(userId: string | null, functionName: string, action: string, body: unknown): void {
    const id = `${userId == null ? "anonymous" : userId}:${functionName}.${action}`;
    const row = store.get("functionCalls", id);
    store.put("functionCalls", id, {
        count: row == null ? 1 : row.count + 1,
        lastAt: time.isoNow(),
        lastBody: body
    });
}

export function handleBackendFunction(req: BackendRequest): BackendResponse {
    const body = req.jsonOrFail();
    const functionName = json.asString(json.get(body, "functionName"));
    const call = json.get(body, "functionBody.body");
    const action = json.asString(json.get(call, "action"));
    if (functionName === "inventoryV2" && action === "initV2") {
        remember(sessionUser(req), functionName, action, call);
        return resultResponse(withFreshNonce(fixtures.text("inventory-init.txt")));
    }
    if (functionName === "inventoryV2" && action === "processBoxV3") {
        remember(sessionUser(req), functionName, action, call);
        return resultResponse(withFreshNonce(withShiftedClaimTimes(fixtures.text("inventory-process-box.txt"))));
    }
    log.warn(`unknown backend function ${functionName} action '${action}'`);
    return backendError(404, "NotFound", "function not found");
}

// Keeps the latest upload per player and slot; always accepted.
export function handleDataSnap(req: BackendRequest): BackendResponse {
    const userId = sessionUser(req);
    const body = req.json();
    if (body != null) {
        store.put("snapshots", `${userId == null ? "anonymous" : userId}:${req.param("n")}`, {
            receivedAt: time.isoNow(),
            body: body
        });
    }
    return res.empty(204, [["Etag", NO_CONTENT_ETAG]]);
}
