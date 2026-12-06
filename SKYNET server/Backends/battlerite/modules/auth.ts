// auth/* routes: version, Steam login, refresh, validate. Request bodies are read leniently (unknown fields are
// ignored, names match case-insensitively); the answers are exact.
import { BackendRequest, BackendResponse, enc, res, time } from "../../framework/backend";
import { accountForGuest, failuresLeft, recordFailure, touchAccount } from "./accounts";
import { readConfig } from "./config";
import { addressOf, identityOf } from "./identity";
import { MAX_KEY_BYTES, MAX_KEY_CHARS, MIN_KEY_BYTES } from "./limits";
import { issueSession, refreshSession, secondsLeft, sessionFor } from "./sessions";
import { bodyObject, errorReply, pick, safeId, toWireRefresh, toWireSession, toWireVersion } from "./wire";

export function handleVersion(): BackendResponse {
    return res.json(toWireVersion(readConfig()));
}

// The key is the base64 text of the encrypted app ticket. Until the ticket decoder exists only its shape is checked.
function keyShapeOk(key: unknown): boolean {
    if (typeof key !== "string") {
        return false;
    }
    const text = key as string;
    if (text.length < 1 || text.length > MAX_KEY_CHARS) {
        return false;
    }
    const bytes = enc.fromBase64(text);
    return bytes != null && bytes.length >= MIN_KEY_BYTES && bytes.length <= MAX_KEY_BYTES;
}

export function handleSteamAuth(req: BackendRequest): BackendResponse {
    const config = readConfig();
    const ip = addressOf(req);
    if (!failuresLeft(ip, config)) {
        return errorReply(429, 2, "too many failed logins, try again later");
    }
    const body = bodyObject(req);
    if (body == null || !keyShapeOk(pick(body, "key"))) {
        recordFailure(ip);
        return errorReply(400, 1, "invalid request", "key");
    }
    const identity = identityOf(req);
    if (identity == null) {
        recordFailure(ip);
        return errorReply(400, 6, "no identity");
    }
    const now = time.nowMs();
    const resolved = accountForGuest(identity, config, now);
    if (resolved.refusal != null) {
        return errorReply(resolved.refusal[0], resolved.refusal[1], resolved.refusal[2]);
    }
    touchAccount(resolved.userId, now);
    const issued = issueSession(resolved.userId, config, now);
    return res.json(toWireSession(issued.sessionId, issued.refreshToken, config.sessionSeconds, resolved.userId));
}

export function handleRefresh(req: BackendRequest): BackendResponse {
    const config = readConfig();
    const ip = addressOf(req);
    if (!failuresLeft(ip, config)) {
        return errorReply(429, 2, "too many failed logins, try again later");
    }
    const body = bodyObject(req);
    const token = body == null ? undefined : pick(body, "refreshToken");
    const userId = body == null ? null : safeId(pick(body, "userId"));
    if (body == null || typeof token !== "string" || userId == null) {
        recordFailure(ip);
        return errorReply(400, 1, "invalid request");
    }
    const refreshed = refreshSession(userId, token as string, config, time.nowMs());
    if (refreshed == null) {
        recordFailure(ip);
        return errorReply(401, 7, "invalid refresh token");
    }
    return res.json(toWireRefresh(refreshed.refreshToken, config.sessionSeconds, userId));
}

export function handleValidate(req: BackendRequest): BackendResponse {
    const config = readConfig();
    const ip = addressOf(req);
    if (!failuresLeft(ip, config)) {
        return errorReply(429, 2, "too many failed logins, try again later");
    }
    const body = bodyObject(req);
    const secret = body == null ? undefined : pick(body, "sessionID");
    if (body == null || typeof secret !== "string") {
        recordFailure(ip);
        return errorReply(400, 1, "invalid request");
    }
    const now = time.nowMs();
    const session = sessionFor(secret as string, now);
    if (session == null) {
        recordFailure(ip);
        return errorReply(401, 8, "invalid session");
    }
    // The refresh token is a secret that is never stored, so a validation cannot return it.
    return res.json(toWireSession(secret as string, "", secondsLeft(session.h, now), session.userId));
}
