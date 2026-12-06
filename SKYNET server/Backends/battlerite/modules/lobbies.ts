// Public custom lobbies: the host of a public lobby posts its state (update), keeps it alive (ping), removes it, and every
// client lists them (get-all). Rows live in lobbies/<lobbyId> with the owner (the account that created it) and an expiry;
// lobbyOf/<userId> points at the account's one lobby. A lobby that is not refreshed within lobbySeconds disappears.
import { store, time } from "../../framework/backend";
import { secured } from "./boot";
import { readConfig } from "./config";
import { errorReply, noCacheHeaders, ok } from "./http";
import {
    MAX_LOBBY_ID_CHARS,
    MAX_LOBBY_OBSERVERS,
    MAX_LOBBY_PLAYERS,
    MAX_LOBBY_TEXT_CHARS,
    MAX_SAFE_ID
} from "./limits";
import { bodyObject, pick, safeId } from "./wire";
import { res } from "../../framework/backend";

const LOBBY_ID = /^[A-Za-z0-9_.:-]+$/;
const MAX_INT = 2147483647;

interface StoreRow {
    id: string;
    value: unknown;
}

interface LobbyRow {
    id: string;
    owner: number;
    version: number;
    expires: number;
    lobby: unknown;
}

// Reads an integer field in [min, max]; absent or invalid is `fallback`.
function intField(source: Record<string, unknown>, name: string, min: number, max: number, fallback: number): number {
    const value = pick(source, name);
    if (typeof value === "number") {
        const n = value as number;
        if (Math.floor(n) === n && n >= min && n <= max) {
            return n;
        }
    }
    return fallback;
}

function boolField(source: Record<string, unknown>, name: string): boolean {
    return pick(source, name) === true;
}

function textField(source: Record<string, unknown>, name: string, max: number): string {
    const value = pick(source, name);
    if (typeof value !== "string") {
        return "";
    }
    // Control characters never reach other players' screens.
    const text = (value as string).substring(0, max);
    let out = "";
    for (let i = 0; i < text.length; i++) {
        if (text.charCodeAt(i) >= 32) {
            out += text.charAt(i);
        }
    }
    return out;
}

function objectField(source: Record<string, unknown>, name: string): Record<string, unknown> {
    const value = pick(source, name);
    return value != null && typeof value === "object" && !Array.isArray(value)
        ? (value as Record<string, unknown>)
        : {};
}

// A user id as the client sends it: a JSON number or its decimal text; null when it is neither.
function userIdOf(value: unknown): number | null {
    if (typeof value === "string" && /^[0-9]{1,16}$/.test(value as string)) {
        const n = Number(value);
        return n >= 1 && n <= MAX_SAFE_ID ? n : null;
    }
    return safeId(value);
}

function rowsOf(source: Record<string, unknown>, name: string, max: number): Record<string, unknown>[] {
    const value = pick(source, name);
    const out: Record<string, unknown>[] = [];
    if (Array.isArray(value)) {
        for (const item of value as unknown[]) {
            if (item != null && typeof item === "object" && !Array.isArray(item) && out.length < max) {
                out.push(item as Record<string, unknown>);
            }
        }
    }
    return out;
}

// The stored lobby: only the known fields, each bounded.
function cleanLobby(id: string, version: number, raw: Record<string, unknown>): unknown {
    const s = objectField(raw, "settings");
    const session = objectField(raw, "session");
    const players: unknown[] = [];
    for (const p of rowsOf(raw, "players", MAX_LOBBY_PLAYERS)) {
        const userId = userIdOf(pick(p, "userId"));
        if (userId != null) {
            players.push({
                userId: userId,
                team: intField(p, "team", 0, 16, 0),
                slot: intField(p, "slot", 0, 64, 0),
                isBot: boolField(p, "isBot")
            });
        }
    }
    const observers: unknown[] = [];
    for (const o of rowsOf(raw, "observers", MAX_LOBBY_OBSERVERS)) {
        const userId = userIdOf(pick(o, "userId"));
        if (userId != null) {
            observers.push({ userId: userId, slot: intField(o, "slot", 0, 64, 0) });
        }
    }
    const modifier = pick(s, "cooldownModifier");
    return {
        version: version,
        id: id,
        settings: {
            name: textField(s, "name", MAX_LOBBY_TEXT_CHARS),
            gameType: intField(s, "gameType", 0, MAX_INT, 0),
            teamSize: intField(s, "teamSize", 0, 16, 0),
            teamCount: intField(s, "teamCount", 0, 16, 0),
            maxObservers: intField(s, "maxObservers", 0, 64, 0),
            map: intField(s, "map", -MAX_INT, MAX_INT, 0),
            region: textField(s, "region", MAX_LOBBY_TEXT_CHARS),
            roundTime: intField(s, "roundTime", 0, 3600, 0),
            allowDuplicateChampions: boolField(s, "allowDuplicateChampions"),
            overloadEnabled: boolField(s, "overloadEnabled"),
            armoryEnabled: boolField(s, "armoryEnabled"),
            soulOrbEnabled: boolField(s, "soulOrbEnabled"),
            suddenDeathEnabled: boolField(s, "suddenDeathEnabled"),
            cooldownModifier:
                typeof modifier === "number" && (modifier as number) >= 0 && (modifier as number) <= 10
                    ? (modifier as number)
                    : 1,
            winScore: intField(s, "winScore", 0, 100, 0)
        },
        session: {
            teamOneScore: intField(session, "teamOneScore", 0, 1000, 0),
            teamTwoScore: intField(session, "teamTwoScore", 0, 1000, 0)
        },
        players: players,
        observers: observers,
        isInMatch: boolField(raw, "isInMatch")
    };
}

function validId(value: unknown): string | null {
    if (typeof value !== "string") {
        return null;
    }
    const id = value as string;
    return id.length >= 1 && id.length <= MAX_LOBBY_ID_CHARS && LOBBY_ID.test(id) ? id : null;
}

function loadRow(id: string): LobbyRow | null {
    return store.get("lobbies", id);
}

function dropRow(row: LobbyRow): void {
    store.delete("lobbies", row.id);
    const mine: { id: string } | null = store.get("lobbyOf", String(row.owner));
    if (mine != null && mine.id === row.id) {
        store.delete("lobbyOf", String(row.owner));
    }
}

// The live rows; expired ones are removed on the way (so the table never outgrows what is polled).
function liveRows(now: number, limit: number): LobbyRow[] {
    const live: LobbyRow[] = [];
    const stored: StoreRow[] = store.list("lobbies", "", limit);
    for (const entry of stored) {
        const row = entry.value as LobbyRow;
        if (row.expires > now) {
            live.push(row);
        } else {
            dropRow(row);
        }
    }
    return live;
}

// The error body of an unknown lobby: code 1, which is what the game reads as "send the lobby again".
function unknownLobby() {
    return res.text(JSON.stringify({ code: 1, message: "lobby not found" }), 404, "application/json", noCacheHeaders());
}

export const handleLobbyUpdate = secured((req, session) => {
    const body = bodyObject(req);
    const raw = body == null ? undefined : pick(body, "lobbyData");
    if (raw == null || typeof raw !== "object" || Array.isArray(raw)) {
        return errorReply(400, "invalid request");
    }
    const data = raw as Record<string, unknown>;
    const id = validId(pick(data, "id"));
    if (id == null) {
        return errorReply(400, "invalid lobby id");
    }
    const version = intField(data, "version", 0, MAX_INT, 0);
    const config = readConfig();
    const now = time.nowMs();
    const existing = loadRow(id);
    if (existing != null && existing.expires > now && existing.owner !== session.userId) {
        return errorReply(403, "not the owner of this lobby");
    }
    // An older version of a lobby the account already published changes nothing (a late or repeated request).
    if (existing != null && existing.owner === session.userId && existing.expires > now && version < existing.version) {
        return ok({ success: true });
    }
    const live = liveRows(now, config.maxLobbies + 1);
    const mine: { id: string } | null = store.get("lobbyOf", String(session.userId));
    if (existing == null || existing.expires <= now) {
        // A new lobby: the account's earlier one is replaced (one public lobby per account), and the table has a cap.
        const others = live.filter((r) => r.owner !== session.userId);
        if (others.length >= config.maxLobbies) {
            return errorReply(503, "lobby limit reached");
        }
    }
    if (mine != null && mine.id !== id) {
        const old = loadRow(mine.id);
        if (old != null && old.owner === session.userId) {
            dropRow(old);
        }
    }
    const row: LobbyRow = {
        id: id,
        owner: session.userId,
        version: version,
        expires: now + config.lobbySeconds * 1000,
        lobby: cleanLobby(id, version, data)
    };
    store.put("lobbies", id, row);
    store.put("lobbyOf", String(session.userId), { id: id });
    return ok({ success: true });
});

export const handleLobbyPing = secured((req, session) => {
    const id = validId(req.queryParam("lobbyId"));
    if (id == null) {
        return errorReply(400, "invalid lobby id");
    }
    const now = time.nowMs();
    const row = loadRow(id);
    if (row == null || row.expires <= now) {
        return unknownLobby();
    }
    if (row.owner !== session.userId) {
        return errorReply(403, "not the owner of this lobby");
    }
    row.expires = now + readConfig().lobbySeconds * 1000;
    store.put("lobbies", id, row);
    return ok({ success: true });
});

export const handleLobbyRemove = secured((req, session) => {
    const id = validId(req.queryParam("lobbyId"));
    if (id == null) {
        return errorReply(400, "invalid lobby id");
    }
    const row = loadRow(id);
    if (row != null) {
        if (row.owner !== session.userId) {
            return errorReply(403, "not the owner of this lobby");
        }
        dropRow(row);
    }
    // Removing a lobby that is already gone is not an error.
    return ok({});
});

export const handleLobbyGet = secured((req) => {
    const id = validId(req.queryParam("lobbyId"));
    if (id == null) {
        return errorReply(400, "invalid lobby id");
    }
    const row = loadRow(id);
    return row == null || row.expires <= time.nowMs()
        ? ok({ success: false })
        : ok({ success: true, lobby: row.lobby });
});

export const handleLobbyList = secured(() => {
    const live = liveRows(time.nowMs(), readConfig().maxLobbies + 1);
    return ok({ lobbies: live.map((r) => r.lobby) });
});
