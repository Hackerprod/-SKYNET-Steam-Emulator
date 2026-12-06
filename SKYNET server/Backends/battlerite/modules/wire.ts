// Request reading and wire documents. Every wire document is built by an explicit builder from the stored document, so
// internal fields (such as inventory operations) cannot reach the client.
import { BackendRequest } from "../../framework/backend";
import { MAX_BODY_BYTES, MAX_SAFE_ID } from "./limits";
import {
    AccountDoc,
    AccountProfileData,
    Config,
    GetAccountResponse,
    GetCurrentGameVersionResponse,
    GetGameDataInfoResponse,
    GetSteamInfoResponse,
    InventoryData,
    InventoryDoc,
    RefreshSessionResponse,
    SessionResponse
} from "./types";

// Property names are matched case-insensitively, like the game's JSON reader; the exact spelling wins.
export function pick(source: Record<string, unknown>, name: string): unknown {
    if (source[name] !== undefined) {
        return source[name];
    }
    const wanted = name.toLowerCase();
    for (const key of Object.keys(source)) {
        if (key.toLowerCase() === wanted) {
            return source[key];
        }
    }
    return undefined;
}

// The request body as an object: null when it is not JSON, not an object or over the cap. Unknown fields are ignored by
// the callers (they read only the fields they need).
export function bodyObject(req: BackendRequest): Record<string, unknown> | null {
    if (req.body.length > MAX_BODY_BYTES) {
        return null;
    }
    const text = req.text();
    if (text == null || text.length > MAX_BODY_BYTES) {
        return null;
    }
    const parsed: unknown = req.json();
    if (parsed == null || typeof parsed !== "object" || Array.isArray(parsed)) {
        return null;
    }
    return parsed as Record<string, unknown>;
}

// A whole number that fits a JSON number exactly (ids above 2^53 are refused).
export function safeId(value: unknown): number | null {
    if (typeof value !== "number") {
        return null;
    }
    const n = value as number;
    if (Math.floor(n) !== n || n < 1 || n > MAX_SAFE_ID) {
        return null;
    }
    return n;
}

export function profileOf(account: AccountDoc): AccountProfileData {
    return {
        userId: String(account.userId),
        name: account.name,
        title: account.title,
        picture: account.picture,
        displayFlags: account.displayFlags
    };
}

export function inventoryOf(doc: InventoryDoc): InventoryData {
    const stackables = doc.stackables.map((s) => ({ type: s.type, amount: s.amount }));
    return { userId: String(doc.userId), version: doc.version, stackables: stackables };
}

export function toWireAccount(account: AccountDoc, inventory: InventoryDoc): GetAccountResponse {
    return {
        profile: profileOf(account),
        inventory: inventoryOf(inventory),
        emailVerificationState: 3,
        stackableChanges: [],
        createTime: account.createdAt
    };
}

export function toWireSession(
    sessionId: string,
    refreshToken: string,
    timeUntilExpire: number,
    userId: number
): SessionResponse {
    return { sessionID: sessionId, refreshToken: refreshToken, timeUntilExpire: timeUntilExpire, userId: userId };
}

// The login answer is a stream: the queue position, then the session.
export function toWireLogin(session: SessionResponse): unknown[] {
    return [{ position: 0 }, session];
}

export function toWireRefresh(refreshToken: string, timeUntilExpire: number, userId: number): RefreshSessionResponse {
    return { refreshToken: refreshToken, timeUntilExpire: timeUntilExpire, userId: userId };
}

export function toWireVersion(config: Config): GetCurrentGameVersionResponse {
    return { currentBloodgateVersion: config.bloodgateVersion, currentGameplayVersion: config.gameplayVersion };
}

export function toWireSteamInfo(config: Config): GetSteamInfoResponse {
    return { currency: config.currency, country: config.country };
}

export function toWireGameDataInfo(config: Config): GetGameDataInfoResponse {
    return { shopVersion: config.shopVersion };
}
