// Who is logging in. Production identity is the Steam account proven by the encrypted app ticket ("steam:<SteamID64>"),
// used when the manifest sets encryptedAppTickets. Without it the TEMPORARY guest rule applies: one account per client
// address, reused across launches. The resolver is one function so tests can inject their own.
import { BackendRequest, crypto, enc, steam, store, time } from "../../framework/backend";
import { readConfig } from "./config";
import { APP_ID, MAX_SEEN_TICKETS, TICKET_FUTURE_SKEW_SECONDS } from "./limits";
import { SeenTicketsDoc } from "./types";

// Returns a stable identity string ("steam:<SteamID64>" or "guest:<address>") or null when the request has none.
// `key` is the base64 ticket text the game posted.
export type IdentityResolver = (req: BackendRequest, key: string) => string | null;

const ADDRESS_CHARS = /^[0-9A-Fa-f:.%]{1,64}$/;
const STEAM_ID_TEXT = /^[1-9][0-9]{0,19}$/;

export function guestIdentity(req: BackendRequest): string | null {
    const ip = req.clientIp;
    if (ip == null || !ADDRESS_CHARS.test(ip)) {
        return null;
    }
    return "guest:" + ip;
}

// Why a ticket was refused (logged without the ticket); null when it is good.
export type TicketRefusal = "invalid" | "stale" | "replayed";

export interface TicketCheck {
    identity: string | null;
    refusal: TicketRefusal | null;
}

// The ticket text is hashed for the replay window; the ticket itself is never stored or logged.
function seenBefore(hash: string, nowMs: number, windowMs: number): boolean {
    const doc: SeenTicketsDoc = store.get("meta", "ticketsSeen") ?? { entries: [] };
    const live = doc.entries.filter((e) => nowMs - e.at < windowMs);
    const replay = live.some((e) => e.h === hash);
    if (!replay) {
        live.push({ h: hash, at: nowMs });
        while (live.length > MAX_SEEN_TICKETS) {
            live.shift();
        }
    }
    store.put("meta", "ticketsSeen", { entries: live });
    return replay;
}

// The Steam identity of a posted ticket. The SteamID64 stays decimal text from the host to the identity string: it never
// goes through a number (ids above 2^53 would lose digits).
export function steamIdentity(key: string, nowMs: number): TicketCheck {
    const config = readConfig();
    const info = steam.decodeTicket(APP_ID, key);
    if (info == null || !STEAM_ID_TEXT.test(info.steamId)) {
        return { identity: null, refusal: "invalid" };
    }
    const ageMs = nowMs - info.issuedAt * 1000;
    if (ageMs > config.ticketMaxAgeSeconds * 1000 || ageMs < -TICKET_FUTURE_SKEW_SECONDS * 1000) {
        return { identity: null, refusal: "stale" };
    }
    if (config.ticketReplayCheck) {
        const hash = enc.hex(crypto.sha256(enc.utf8(key)));
        if (seenBefore(hash, nowMs, config.ticketMaxAgeSeconds * 1000)) {
            return { identity: null, refusal: "replayed" };
        }
    }
    return { identity: "steam:" + info.steamId, refusal: null };
}

// A resolver set by a test replaces the ticket logic and the guest rule.
let injected: IdentityResolver | null = null;

export function identityOf(req: BackendRequest, key: string): TicketCheck {
    if (injected != null) {
        return { identity: injected(req, key), refusal: null };
    }
    if (steam.ticketsEnabled()) {
        return steamIdentity(key, time.nowMs());
    }
    return { identity: guestIdentity(req), refusal: null };
}

// Test seam: an injected resolver (also how multi-user flows are tested offline).
export function setIdentityResolver(next: IdentityResolver | null): void {
    injected = next;
}

export function isGuestIdentity(identity: string): boolean {
    return identity.startsWith("guest:");
}

// The address a failed login is counted against.
export function addressOf(req: BackendRequest): string {
    const ip = req.clientIp;
    return ip != null && ADDRESS_CHARS.test(ip) ? ip : "unknown";
}
