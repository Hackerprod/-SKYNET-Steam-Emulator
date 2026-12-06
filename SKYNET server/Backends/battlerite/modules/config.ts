// Operator settings: fixtures/config.json of the deployed module, validated, with defaults. Nothing else is read.
import { fixtures, time } from "../../framework/backend";
import { LOOTBOX_ID_MAX, LOOTBOX_ID_MIN, MAX_CHEST_AMOUNT, MAX_CHEST_ROWS, MAX_STARTER_AMOUNT } from "./limits";
import { ChestReward, ChestStack, Config } from "./types";

function defaults(): Config {
    return {
        bloodgateVersion: 411,
        gameplayVersion: 410,
        maxAccounts: 1000,
        maxGuests: 64,
        guestIdleDays: 30,
        newGuestsPer5Min: 5,
        failedLoginsPer5Min: 20,
        sessionSeconds: 900,
        refreshSeconds: 604800,
        ticketMaxAgeSeconds: 600,
        ticketReplayCheck: true,
        defaultTitle: 504,
        defaultPicture: 30000,
        defaultDisplayFlags: 1,
        country: "US",
        currency: "USD",
        shopVersion: 1,
        announcement: "",
        legalTermsAcceptedByDefault: true,
        lootboxRewardType: 0,
        lootboxRewardAmount: 0,
        starterVersion: 1,
        starterChests: [{ type: 400002, amount: 3 }],
        chestRewards: [
            { type: 901, amount: 100, weight: 60, currency: 100 },
            { type: 902, amount: 250, weight: 25, currency: 100 },
            { type: 903, amount: 500, weight: 10, currency: 100 },
            { type: 904, amount: 1000, weight: 5, currency: 100 }
        ],
        maxLobbies: 256,
        lobbySeconds: 90,
        chatSessionSeconds: 90,
        maxChatSessions: 256,
        maxChatRooms: 256
    };
}

function whole(raw: Record<string, unknown>, key: string, fallback: number, min: number, max: number): number {
    const value = raw[key];
    if (typeof value === "number") {
        const n = value as number;
        if (Math.floor(n) === n && n >= min && n <= max) {
            return n;
        }
    }
    return fallback;
}

function text(raw: Record<string, unknown>, key: string, fallback: string, maxChars: number): string {
    const value = raw[key];
    if (typeof value === "string") {
        const t = value as string;
        if (t.length <= maxChars) {
            return t;
        }
    }
    return fallback;
}

function flag(raw: Record<string, unknown>, key: string, fallback: boolean): boolean {
    const value = raw[key];
    return typeof value === "boolean" ? (value as boolean) : fallback;
}

// Rows of an operator list: null (use the default) when it is not an array or is longer than the cap.
function rows(value: unknown): unknown[] | null {
    return Array.isArray(value) && (value as unknown[]).length <= MAX_CHEST_ROWS ? (value as unknown[]) : null;
}

function int(value: unknown, min: number, max: number): number | null {
    if (typeof value !== "number") {
        return null;
    }
    const n = value as number;
    return Math.floor(n) === n && n >= min && n <= max ? n : null;
}

function starterList(value: unknown, fallback: ChestStack[]): ChestStack[] {
    const list = rows(value);
    if (list == null) {
        return fallback;
    }
    const out: ChestStack[] = [];
    for (const row of list) {
        if (row == null || typeof row !== "object") {
            return fallback;
        }
        const r = row as Record<string, unknown>;
        const type = int(r["type"], LOOTBOX_ID_MIN + 1, LOOTBOX_ID_MAX - 1);
        const amount = int(r["amount"], 1, MAX_STARTER_AMOUNT);
        if (type == null || amount == null) {
            return fallback;
        }
        out.push({ type: type, amount: amount });
    }
    return out;
}

// A reward row shows a stackable of the currency drops (900 to 999), a currency (100 to 106) or an item (500000 to 799999);
// `currency`, when set, is the currency that is paid instead. Never a system stackable or another chest.
export function rewardTypeOk(type: number): boolean {
    return (type >= 100 && type <= 106) || (type >= 900 && type < 1000) || (type >= 500000 && type < 800000);
}

function rewardList(value: unknown, fallback: ChestReward[]): ChestReward[] {
    const list = rows(value);
    if (list == null) {
        return fallback;
    }
    const out: ChestReward[] = [];
    for (const row of list) {
        if (row == null || typeof row !== "object") {
            return fallback;
        }
        const r = row as Record<string, unknown>;
        const type = int(r["type"], 1, 2147483647);
        const amount = int(r["amount"], 1, MAX_CHEST_AMOUNT);
        const weight = int(r["weight"], 1, 1000);
        const currency = r["currency"] === undefined ? 0 : int(r["currency"], 0, 106);
        if (type == null || amount == null || weight == null || currency == null || !rewardTypeOk(type)) {
            return fallback;
        }
        if (currency !== 0 && (currency < 100 || currency > 106)) {
            return fallback;
        }
        out.push({ type: type, amount: amount, weight: weight, currency: currency });
    }
    return out;
}

// Test seam: a configuration set by a test replaces the fixture file.
let injected: Config | null = null;

export function setConfigOverride(next: Config | null): void {
    injected = next;
}

// The parsed fixture is kept for a few seconds: a chat poll reads the configuration on every request.
const CACHE_MS = 5000;
let cached: Config | null = null;
let cachedAt = 0;

export function defaultConfig(): Config {
    return defaults();
}

export function readConfig(): Config {
    if (injected != null) {
        return injected;
    }
    const now = time.nowMs();
    if (cached != null && now - cachedAt < CACHE_MS && now >= cachedAt) {
        return cached;
    }
    const fresh = readFixture();
    cached = fresh;
    cachedAt = now;
    return fresh;
}

function readFixture(): Config {
    const out = defaults();
    if (!fixtures.exists("config.json")) {
        return out;
    }
    const parsed: unknown = fixtures.json("config.json");
    if (parsed == null || typeof parsed !== "object" || Array.isArray(parsed)) {
        return out;
    }
    const raw = parsed as Record<string, unknown>;
    out.bloodgateVersion = whole(raw, "bloodgateVersion", out.bloodgateVersion, 0, 100000);
    out.gameplayVersion = whole(raw, "gameplayVersion", out.gameplayVersion, 0, 100000);
    out.maxAccounts = whole(raw, "maxAccounts", out.maxAccounts, 1, 100000);
    out.maxGuests = whole(raw, "maxGuests", out.maxGuests, 1, 10000);
    out.guestIdleDays = whole(raw, "guestIdleDays", out.guestIdleDays, 1, 3650);
    out.newGuestsPer5Min = whole(raw, "newGuestsPer5Min", out.newGuestsPer5Min, 1, 1000);
    out.failedLoginsPer5Min = whole(raw, "failedLoginsPer5Min", out.failedLoginsPer5Min, 1, 10000);
    out.sessionSeconds = whole(raw, "sessionSeconds", out.sessionSeconds, 30, 86400);
    out.refreshSeconds = whole(raw, "refreshSeconds", out.refreshSeconds, 60, 31536000);
    // At most 1800 s: the replay record holds 4096 tickets, so a longer window would forget tickets under a busy login rate.
    out.ticketMaxAgeSeconds = whole(raw, "ticketMaxAgeSeconds", out.ticketMaxAgeSeconds, 30, 1800);
    out.ticketReplayCheck = flag(raw, "ticketReplayCheck", out.ticketReplayCheck);
    out.defaultTitle = whole(raw, "defaultTitle", out.defaultTitle, 0, 2147483647);
    out.defaultPicture = whole(raw, "defaultPicture", out.defaultPicture, 0, 2147483647);
    out.defaultDisplayFlags = whole(raw, "defaultDisplayFlags", out.defaultDisplayFlags, 0, 2147483647);
    out.country = text(raw, "country", out.country, 8);
    out.currency = text(raw, "currency", out.currency, 8);
    out.shopVersion = whole(raw, "shopVersion", out.shopVersion, 0, 2147483647);
    out.announcement = text(raw, "announcement", out.announcement, 256);
    out.legalTermsAcceptedByDefault = flag(raw, "legalTermsAcceptedByDefault", out.legalTermsAcceptedByDefault);
    out.lootboxRewardType = whole(raw, "lootboxRewardType", out.lootboxRewardType, 0, 2147483647);
    // The reward is never a system stackable or another box: no reward chain.
    if (out.lootboxRewardType > 0 && (out.lootboxRewardType < 1000 || out.lootboxRewardType >= LOOTBOX_ID_MIN)) {
        out.lootboxRewardType = 0;
    }
    out.lootboxRewardAmount = whole(raw, "lootboxRewardAmount", out.lootboxRewardAmount, 0, 1000);
    out.starterVersion = whole(raw, "starterVersion", out.starterVersion, 0, 1000000);
    out.starterChests = starterList(raw["starterChests"], out.starterChests);
    out.chestRewards = rewardList(raw["chestRewards"], out.chestRewards);
    out.maxLobbies = whole(raw, "maxLobbies", out.maxLobbies, 1, 10000);
    out.lobbySeconds = whole(raw, "lobbySeconds", out.lobbySeconds, 40, 3600);
    out.chatSessionSeconds = whole(raw, "chatSessionSeconds", out.chatSessionSeconds, 30, 3600);
    out.maxChatSessions = whole(raw, "maxChatSessions", out.maxChatSessions, 1, 10000);
    out.maxChatRooms = whole(raw, "maxChatRooms", out.maxChatRooms, 1, 10000);
    return out;
}
