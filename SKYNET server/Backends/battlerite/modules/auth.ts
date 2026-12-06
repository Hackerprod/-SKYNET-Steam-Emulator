// auth/* routes: version, Steam login, refresh, validate. Request bodies are read leniently (unknown fields are
// ignored, names match case-insensitively); the answers are exact.
import { BackendRequest, BackendResponse, enc, log, time } from "../../framework/backend";
import { accountForIdentity, failuresLeft, recordFailure, touchAccount } from "./accounts";
import { clientVersionOf } from "./client";
import { readConfig } from "./config";
import { errorReply, ok, okStream, unauthorized } from "./http";
import { addressOf, identityOf } from "./identity";
import { MAX_KEY_BYTES, MAX_KEY_CHARS, MIN_KEY_BYTES } from "./limits";
import { syncSkynetName } from "./skynetname";
import { authed, issueSession, refreshSession, secondsLeft, sessionFor } from "./sessions";
import { bodyObject, pick, safeId, toWireLogin, toWireRefresh, toWireSession, toWireVersion } from "./wire";

// The real endpoint needs a bearer: the game asks for the version after the login.
export function handleVersion(req: BackendRequest): BackendResponse {
    if (authed(req, time.nowMs()) == null) {
        return unauthorized();
    }
    return ok(toWireVersion(readConfig()));
}

// The key is the base64 text of the encrypted app ticket. Here only its shape is checked; the identity step decodes it.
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
        return errorReply(429, "too many failed logins, try again later");
    }
    const body = bodyObject(req);
    if (body == null || !keyShapeOk(pick(body, "key"))) {
        recordFailure(ip);
        return errorReply(400, "invalid request");
    }
    const checked = identityOf(req, pick(body, "key") as string);
    if (checked.refusal != null) {
        // The ticket and the Steam id never reach the log. A ticket sent twice (a retry after a lost answer) is not a failed
        // login of the address; it gets its own answer.
        log.warn(`login refused: ticket ${checked.refusal}`);
        if (checked.refusal === "replayed") {
            return errorReply(401, "ticket already used");
        }
        recordFailure(ip);
        return errorReply(401, "invalid ticket");
    }
    const identity = checked.identity;
    if (identity == null) {
        recordFailure(ip);
        return errorReply(400, "no identity");
    }
    const now = time.nowMs();
    const resolved = accountForIdentity(identity, config, now);
    if (resolved.refusal != null) {
        return errorReply(resolved.refusal[0], resolved.refusal[1]);
    }
    const version = clientVersionOf(req);
    if (
        version != null &&
        (version.bloodgate !== config.bloodgateVersion || version.gameplay !== config.gameplayVersion)
    ) {
        log.warn(`client version ${version.bloodgate}/${version.gameplay} differs from the configured one`);
    }
    syncSkynetName(resolved.userId, identity);
    touchAccount(resolved.userId, now);
    const issued = issueSession(resolved.userId, config, now);
    return okStream(
        toWireLogin(toWireSession(issued.sessionId, issued.refreshToken, config.sessionSeconds, resolved.userId))
    );
}

export function handleRefresh(req: BackendRequest): BackendResponse {
    const config = readConfig();
    const ip = addressOf(req);
    if (!failuresLeft(ip, config)) {
        return errorReply(429, "too many failed logins, try again later");
    }
    const body = bodyObject(req);
    const token = body == null ? undefined : pick(body, "refreshToken");
    const userId = body == null ? null : safeId(pick(body, "userId"));
    if (body == null || typeof token !== "string" || userId == null) {
        recordFailure(ip);
        return errorReply(400, "invalid request");
    }
    const refreshed = refreshSession(userId, token as string, config, time.nowMs());
    if (refreshed == null) {
        recordFailure(ip);
        return errorReply(401, "invalid refresh token");
    }
    return ok(toWireRefresh(refreshed.refreshToken, config.sessionSeconds, userId));
}

export function handleValidate(req: BackendRequest): BackendResponse {
    const config = readConfig();
    const ip = addressOf(req);
    if (!failuresLeft(ip, config)) {
        return errorReply(429, "too many failed logins, try again later");
    }
    const body = bodyObject(req);
    const secret = body == null ? undefined : pick(body, "sessionID");
    if (body == null || typeof secret !== "string") {
        recordFailure(ip);
        return errorReply(400, "invalid request");
    }
    const now = time.nowMs();
    const session = sessionFor(secret as string, now);
    if (session == null) {
        recordFailure(ip);
        return errorReply(401, "invalid session");
    }
    // The refresh token is a secret that is never stored, so a validation cannot return it.
    return ok(toWireSession(secret as string, "", secondsLeft(session.h, now), session.userId));
}
