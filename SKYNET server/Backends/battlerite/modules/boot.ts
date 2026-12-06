// The other endpoints of the real boot (after the login): lobby and shop data, schedules, seasons, quests, profiles.
// Every answer is SYNTHETIC minimal data in the structure the real service uses; no game data is shipped. Each handler
// needs a live bearer session (the real API answers 401 without one).
import { BackendRequest, BackendResponse, Handler, store, time } from "../../framework/backend";
import { loadAccount, loadInventory } from "./accounts";
import { readConfig } from "./config";
import { errorReply, ok, unauthorized } from "./http";
import { Authed, authed } from "./sessions";
import { bodyObject, pick, profileOf, safeId } from "./wire";

const MAX_LIST = 64;
const WEEK_SECONDS = 604800;
const DAY_SECONDS = 86400;

// Wraps a handler so it runs only for a live bearer session.
export function secured(handler: (req: BackendRequest, session: Authed) => BackendResponse): Handler {
    return (req: BackendRequest) => {
        const session = authed(req, time.nowMs());
        return session == null ? unauthorized() : handler(req, session);
    };
}

// Answers a fixed document; the request body is not read.
export function fixed(doc: unknown): Handler {
    return secured(() => ok(doc));
}

// The ids of a numeric list field (at most MAX_LIST, invalid entries skipped); null when the body is not an object.
function idList(req: BackendRequest, field: string): number[] | null {
    const body = bodyObject(req);
    if (body == null) {
        return null;
    }
    const raw = pick(body, field);
    const ids: number[] = [];
    if (Array.isArray(raw)) {
        for (const item of raw as unknown[]) {
            const id = safeId(item);
            if (id != null && ids.length < MAX_LIST) {
                ids.push(id);
            }
        }
    }
    return ids;
}

export const handleRegions = fixed({
    regions: [
        { name: "synthetic_a", pingHost: "127.0.0.1", sdrPOPID: 0 },
        { name: "synthetic_b", pingHost: "127.0.0.1", sdrPOPID: 0 }
    ]
});

export const handleFreeRotation = secured(() => {
    const first: number[] = [];
    const next: number[] = [];
    for (let i = 0; i < 12; i++) {
        first.push(9001 + i);
        next.push(9101 + i);
    }
    return ok({
        currentRotationStackables: first,
        secondsToNextRotation: WEEK_SECONDS - (time.nowSec() % WEEK_SECONDS),
        nextRotationStackables: next
    });
});

// Every requested schedule is answered with an id and no times (an unscheduled entry).
export const handleSchedules = secured((req) => {
    const body = bodyObject(req);
    if (body == null) {
        return errorReply(400, "invalid request");
    }
    const names = pick(body, "schedules");
    const out: { name: string; id: number }[] = [];
    if (Array.isArray(names)) {
        for (const name of names as unknown[]) {
            if (typeof name === "string" && (name as string).length <= 64 && out.length < MAX_LIST) {
                out.push({ name: name as string, id: out.length + 1 });
            }
        }
    }
    return ok({ schedules: out });
});

export const handleSeasonCurrent = fixed({
    seasonID: 1,
    secondsSinceStart: DAY_SECONDS,
    secondsToEnd: 365 * DAY_SECONDS
});
export const handleSeasonRewards = fixed({ seasonID: 0, itemsReceived: [] });

export const handleQuestState = fixed({ quests: [], pools: [], version: 1, secondsUntilQuestsChanges: DAY_SECONDS });

export const handleSuccess = fixed({ success: true });
export const handleEmpty = fixed({});
export const handleLobbies = fixed({ lobbies: [] });
export const handleStreams = fixed({ streams: [] });
export const handleSponsor = fixed({ success: true, sponsorHistory: [] });
export const handleClaimAck = fixed({ stackables: [] });

// No quest exists, so a claim completes nothing.
export const handleClaim = secured((_req, session) => {
    const inventory = loadInventory(session.userId);
    return ok({
        inventoryVersion: inventory == null ? 1 : inventory.version,
        stackables: [],
        completedQuests: [],
        failedQuests: []
    });
});

// Only the account itself and accounts of this server are known; unknown ids are left out.
export const handleSteamUsers = secured((req) => {
    const ids = idList(req, "users");
    if (ids == null) {
        return errorReply(400, "invalid request");
    }
    const users: { steamId: string; userId: string }[] = [];
    for (const id of ids) {
        const account = loadAccount(id);
        if (account != null) {
            const steam = account.identity.startsWith("steam:") ? account.identity.substring(6) : "0";
            users.push({ steamId: steam, userId: String(id) });
        }
    }
    return ok({ users: users });
});

// Steam ids to users of this server ("steam:<id>" identities); unknown ids are left out. A SteamID64 is above 2^53, so
// the ids are read from the body text as decimal strings, never through a JSON number.
export const handleUsersFromSteamIds = secured((req) => {
    const text = req.text();
    const list = text == null ? null : /"steamUsers"\s*:\s*\[([^\]]*)\]/i.exec(text);
    if (list == null) {
        return errorReply(400, "invalid request");
    }
    const users: { steamId: string; userId: string }[] = [];
    for (const part of list[1].split(",")) {
        const id = part.trim();
        if (/^[0-9]{1,20}$/.test(id) && users.length < MAX_LIST) {
            const known: { userId: number } | null = store.get("steamIndex", "steam:" + id);
            if (known != null) {
                users.push({ steamId: id, userId: String(known.userId) });
            }
        }
    }
    return ok({ users: users });
});

export const handleProfiles = secured((req) => {
    const ids = idList(req, "users");
    if (ids == null) {
        return errorReply(400, "invalid request");
    }
    const profiles: unknown[] = [];
    for (const id of ids) {
        const account = loadAccount(id);
        if (account != null) {
            profiles.push(profileOf(account));
        }
    }
    return ok({ profiles: profiles });
});

export const handlePublicInventories = secured((req) => {
    const ids = idList(req, "users");
    if (ids == null) {
        return errorReply(400, "invalid request");
    }
    const inventories: unknown[] = [];
    for (const id of ids) {
        const inventory = loadInventory(id);
        if (inventory != null) {
            inventories.push({
                userId: String(id),
                stackables: inventory.stackables.map((s) => ({ type: s.type, amount: s.amount }))
            });
        }
    }
    return ok({ inventories: inventories });
});

// The shop document is a JSON text inside the answer; documentType 1 is the shop.
export const handleDocs = secured((req) => {
    const body = bodyObject(req);
    if (body == null || pick(body, "documentType") !== 1) {
        return errorReply(400, "invalid request");
    }
    const shop = { Version: readConfig().shopVersion, Items: [], Currencies: [] };
    return ok({ data: JSON.stringify(shop), documentType: "SHOP" });
});

export const handleNewsInfo = secured((req) => {
    const body = bodyObject(req);
    const language = body == null ? undefined : pick(body, "language");
    const text =
        typeof language === "string" && /^[A-Za-z-]{1,8}$/.test(language as string) ? (language as string) : "EN";
    return ok({ region: "NA", language: text });
});
