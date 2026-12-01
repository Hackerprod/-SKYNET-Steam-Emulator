// Federated login: answers the authorize call with tokens plus a session secret encrypted to the client's key,
// and remembers who owns which access token.
import { BackendRequest, BackendResponse, crypto, enc, json, jwt, res, store, time } from "../../framework/backend";
import { backendError, leBytesToDecimal } from "./util";

const ACCESS_TTL_SEC = 86400;
const REFRESH_TTL_SEC = 2592000;
// With a 512-bit client key and OAEP-SHA1 the secret may be 22 bytes at most.
const SECRET_LENGTH = 22;
// Older tokens of a player stay valid (a second game window); only the oldest ones are forgotten.
const MAX_SESSIONS_PER_USER = 4;

export interface UserRow {
    id: string;
    steamId: string;
    deviceId: string;
    inDate: string;
    uid: number;
    logins: number;
    lastLogin: string;
    sessions: string[];
}

interface SessionRow {
    userId: string;
    key: string;
    exp: number;
    // The client_app_id header of the authorize call; "" when it had none.
    appId: string;
}

// The player identity of an authorize body: the SteamID64 inside the Steam ticket (8 bytes little endian at offset 12),
// else an id derived from the device. Returns [user id, steam id or ""].
export function playerIdentity(ticketHex: string, deviceId: string): string[] {
    const ticket = enc.fromHex(ticketHex);
    if (ticket != null && ticket.length >= 20) {
        const steamId = leBytesToDecimal(ticket.slice(12, 20));
        if (steamId !== "0") {
            return [steamId, steamId];
        }
    }
    const derived = enc.hex(crypto.sha256(enc.utf8(deviceId))).substring(0, 16);
    return [`device-${derived}`, ""];
}

function serverSigningKey(): Uint8Array {
    const row = store.get("server", "jwtKey");
    if (row != null) {
        const known = enc.fromBase64(row.key);
        if (known != null) {
            return known;
        }
    }
    const fresh = crypto.randomBytes(32);
    store.put("server", "jwtKey", { key: enc.base64(fresh) });
    return fresh;
}

function sessionIdOf(accessToken: string): string {
    return enc.hex(crypto.sha256(enc.utf8(accessToken))).substring(0, 32);
}

// The user behind the access_token header of a request, null when the token is not one this module issued.
export function sessionUser(req: BackendRequest): string | null {
    const token = req.header("access_token");
    if (token == null) {
        return null;
    }
    const row: SessionRow | null = store.get("sessions", sessionIdOf(token));
    return row == null ? null : row.userId;
}

// The session secret behind an access token (what a request signature would be keyed with), null when unknown.
export function sessionSecret(accessToken: string): string | null {
    const row: SessionRow | null = store.get("sessions", sessionIdOf(accessToken));
    return row == null ? null : row.key;
}

// True when the token is one this module issued (signature, expiry and a remembered session) for the given client app.
// A session that was issued without a client app id accepts any.
export function accessTokenValid(accessToken: string, clientAppId: string): boolean {
    if (jwt.verifyHs256(accessToken, serverSigningKey()) == null) {
        return false;
    }
    const row: SessionRow | null = store.get("sessions", sessionIdOf(accessToken));
    if (row == null) {
        return false;
    }
    const known = row.appId == null ? "" : row.appId;
    return known.length === 0 || known === clientAppId;
}

export function handleAuthorize(req: BackendRequest): BackendResponse {
    const body = req.json();
    if (!json.isObject(body)) {
        return backendError(400, "BadRequest", "invalid body");
    }
    const publicKey = json.asString(body.publicKey);
    if (publicKey.length === 0) {
        return backendError(400, "BadRequest", "publicKey is required");
    }
    const deviceId = json.asString(req.header("device_unique_id"), json.asString(body.device, "unknown"));
    const who = playerIdentity(json.asString(body.access_token), deviceId);
    const userId = who[0];

    const secret = crypto.randomId(SECRET_LENGTH);
    const encrypted = crypto.rsaEncrypt(publicKey, enc.utf8(secret), "oaep");
    if (encrypted == null) {
        return backendError(400, "BadRequest", "publicKey is not a usable RSA public key");
    }

    const nowMs = time.nowMs();
    const nowSec = time.nowSec();
    const signingKey = serverSigningKey();
    const accessToken = jwt.signHs256({ key: secret, iat: nowSec, exp: nowSec + ACCESS_TTL_SEC }, signingKey);
    const refreshToken = jwt.signHs256({ key: secret, iat: nowSec, exp: nowSec + REFRESH_TTL_SEC }, signingKey);

    const known: UserRow | null = store.get("users", userId);
    const user: UserRow =
        known == null
            ? {
                  id: userId,
                  steamId: who[1],
                  deviceId: deviceId,
                  inDate: time.iso(nowMs),
                  uid: nowMs,
                  logins: 0,
                  lastLogin: "",
                  sessions: []
              }
            : known;
    const sessionId = sessionIdOf(accessToken);
    store.put("sessions", sessionId, {
        userId: userId,
        key: secret,
        exp: nowSec + ACCESS_TTL_SEC,
        appId: json.asString(req.header("client_app_id"))
    });
    user.sessions.push(sessionId);
    while (user.sessions.length > MAX_SESSIONS_PER_USER) {
        const oldest = user.sessions.shift();
        if (oldest != null) {
            store.delete("sessions", oldest);
        }
    }
    user.logins = user.logins + 1;
    user.lastLogin = time.iso(nowMs);
    store.put("users", userId, user);

    return res.text(
        json.stringify({
            accessToken: accessToken,
            refreshToken: refreshToken,
            encryptedSecretKey: enc.base64(encrypted),
            gamerNickname: null,
            gamerInDate: user.inDate,
            uid: user.uid
        }),
        200,
        "application/json; charset=utf-8",
        [["Access-Control-Allow-Origin", "*"]]
    );
}
