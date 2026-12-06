// Request reading and wire responses. Every wire document is built by an explicit builder from the stored document, so
// internal fields (such as inventory operations) cannot reach the client.
import { BackendRequest, BackendResponse, res } from "../../framework/backend";
import { MAX_BODY_BYTES, MAX_SAFE_ID } from "./limits";
import {
    AccountDoc,
    AccountProfileData,
    BaseResponseFields,
    Config,
    GetAccountResponse,
    GetCurrentGameVersionResponse,
    GetGameDataInfoResponse,
    GetSteamInfoResponse,
    InventoryData,
    InventoryDoc,
    RefreshSessionResponse,
    SteamAuthResponse
} from "./types";

export function okBase(): BaseResponseFields {
    return { status: 0, code: 0, message: "", property: "" };
}

// Error answer: a BaseResponse-shaped body with the HTTP status repeated in `status`.
export function errorReply(status: number, code: number, message: string, property: string = ""): BackendResponse {
    const body: BaseResponseFields = { status: status, code: code, message: message, property: property };
    return res.json(body, status);
}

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
        userId: account.userId,
        name: account.name,
        title: account.title,
        picture: account.picture,
        displayFlags: account.displayFlags
    };
}

export function inventoryOf(doc: InventoryDoc): InventoryData {
    const stackables = doc.stackables.map((s) => ({ type: s.type, amount: s.amount }));
    const quests = doc.quests.map((q) => ({ id: q.id, progress: q.progress }));
    return { userId: doc.userId, version: doc.version, stackables: stackables, quests: quests };
}

export function toWireAccount(account: AccountDoc, inventory: InventoryDoc): GetAccountResponse {
    const base = okBase();
    return {
        status: base.status,
        code: base.code,
        message: base.message,
        property: base.property,
        profile: profileOf(account),
        inventory: inventoryOf(inventory),
        newQuests: [],
        emailVerificationState: 3,
        stackableChanges: [],
        createTime: account.createdAt,
        hasDoneAccountTransfer: false
    };
}

export function toWireSession(
    sessionId: string,
    refreshToken: string,
    timeUntilExpire: number,
    userId: number
): SteamAuthResponse {
    const base = okBase();
    return {
        status: base.status,
        code: base.code,
        message: base.message,
        property: base.property,
        sessionID: sessionId,
        refreshToken: refreshToken,
        timeUntilExpire: timeUntilExpire,
        userID: userId,
        position: 0
    };
}

export function toWireRefresh(refreshToken: string, timeUntilExpire: number, userId: number): RefreshSessionResponse {
    const base = okBase();
    return {
        status: base.status,
        code: base.code,
        message: base.message,
        property: base.property,
        refreshToken: refreshToken,
        timeUntilExpire: timeUntilExpire,
        userID: userId
    };
}

export function toWireVersion(config: Config): GetCurrentGameVersionResponse {
    const base = okBase();
    return {
        status: base.status,
        code: base.code,
        message: base.message,
        property: base.property,
        currentBloodgateVersion: config.bloodgateVersion,
        currentGameplayVersion: config.gameplayVersion,
        currentNexonVersion: null,
        skipVersionCheck: config.skipVersionCheck
    };
}

export function toWireSteamInfo(config: Config): GetSteamInfoResponse {
    const base = okBase();
    return {
        status: base.status,
        code: base.code,
        message: base.message,
        property: base.property,
        currency: config.currency,
        country: config.country
    };
}

export function toWireGameDataInfo(config: Config): GetGameDataInfoResponse {
    const base = okBase();
    return {
        status: base.status,
        code: base.code,
        message: base.message,
        property: base.property,
        shopVersion: config.shopVersion
    };
}
