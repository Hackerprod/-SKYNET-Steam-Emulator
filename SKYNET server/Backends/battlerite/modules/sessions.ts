// Bearer sessions and refresh tokens. Secrets are random, only their SHA-256 hex is stored, and nothing here logs one.
//   sess/<userId>  { tokens: [{h, exp}] (oldest first, at most 4), refresh: {h, exp} | null }
//   tok/<h>        { userId, exp }   lookup by presented bearer
// A bearer is valid only when its tok row exists, has not expired AND its hash is listed in sess/<userId>: a tok row
// written before a crash and never linked is an orphan and does not authenticate.
import { BackendRequest, crypto, enc, store } from "../../framework/backend";
import { MAX_SECRET_CHARS, MAX_TOKENS_PER_USER } from "./limits";
import { AccountDoc, Config, SessionDoc, TokenDoc, TokenEntry } from "./types";
import { loadAccount } from "./accounts";

// The bearer the game sends: exactly 32 hex characters.
const BEARER_SHAPE = /^[0-9A-Fa-f]{32}$/;

export function hashSecret(secret: string): string {
    return enc.hex(crypto.sha256(enc.utf8(secret)));
}

function newSecret(): string {
    return enc.hex(crypto.randomBytes(16)).toUpperCase();
}

function loadSess(userId: number): SessionDoc {
    const doc: SessionDoc | null = store.get("sess", String(userId));
    return doc == null ? { tokens: [], refresh: null } : doc;
}

export interface Issued {
    sessionId: string;
    refreshToken: string;
}

// New session and a new single-use refresh token for a user. The fifth live session drops the oldest one.
export function issueSession(userId: number, config: Config, now: number): Issued {
    const sessionId = newSecret();
    const refreshToken = newSecret();
    const h = hashSecret(sessionId);
    const exp = now + config.sessionSeconds * 1000;
    const sess = loadSess(userId);
    const dropped: string[] = [];
    // tok row first: until the sess document lists it, it authenticates nothing
    const tok: TokenDoc = { userId: userId, exp: exp };
    store.put("tok", h, tok);
    sess.tokens.push({ h: h, exp: exp });
    while (sess.tokens.length > MAX_TOKENS_PER_USER) {
        const gone = sess.tokens.shift();
        if (gone != null) {
            dropped.push(gone.h);
        }
    }
    sess.refresh = { h: hashSecret(refreshToken), exp: now + config.refreshSeconds * 1000 };
    store.put("sess", String(userId), sess);
    for (const old of dropped) {
        store.delete("tok", old);
    }
    return { sessionId: sessionId, refreshToken: refreshToken };
}

export interface Authed {
    userId: number;
    account: AccountDoc;
    // The hash of the presented bearer
    h: string;
}

// The bearer secret of a request: exactly one `Authorization: Bearer <32 hex>` header; null otherwise.
export function sessionSecretOf(req: BackendRequest): string | null {
    let found: string | null = null;
    for (const pair of req.headers()) {
        if (pair[0].toLowerCase() === "authorization") {
            if (found != null) {
                return null;
            }
            found = pair[1];
        }
    }
    if (found == null || !found.startsWith("Bearer ")) {
        return null;
    }
    const token = found.substring(7);
    return BEARER_SHAPE.test(token) ? token : null;
}

// Letters and digits only, bounded: no whitespace, no separators.
export function secretShape(secret: string): boolean {
    return secret.length >= 1 && secret.length <= MAX_SECRET_CHARS && /^[0-9A-Za-z]+$/.test(secret);
}

// Resolves a presented session secret to its account, or null.
export function sessionFor(secret: string, now: number): Authed | null {
    if (!secretShape(secret)) {
        return null;
    }
    const h = hashSecret(secret);
    const tok: TokenDoc | null = store.get("tok", h);
    if (tok == null) {
        return null;
    }
    if (tok.exp <= now) {
        store.delete("tok", h);
        return null;
    }
    const sess = loadSess(tok.userId);
    let listed = false;
    for (const entry of sess.tokens) {
        if (entry.h === h) {
            listed = true;
        }
    }
    if (!listed) {
        return null;
    }
    const account = loadAccount(tok.userId);
    if (account == null || account.banned) {
        return null;
    }
    return { userId: tok.userId, account: account, h: h };
}

export function authed(req: BackendRequest, now: number): Authed | null {
    const secret = sessionSecretOf(req);
    return secret == null ? null : sessionFor(secret, now);
}

export interface Refreshed {
    refreshToken: string;
}

// Single-use refresh: the presented token must match and not be expired; it is replaced by a new one and the LIVE
// sessions of the user are extended. Expired sessions are dropped, never revived: with no live session left the refresh
// is refused. null for a wrong, reused or expired token.
export function refreshSession(userId: number, refreshToken: string, config: Config, now: number): Refreshed | null {
    if (!secretShape(refreshToken)) {
        return null;
    }
    const sess = loadSess(userId);
    const current = sess.refresh;
    if (current == null || current.exp <= now || current.h !== hashSecret(refreshToken)) {
        return null;
    }
    if (loadAccount(userId) == null) {
        return null;
    }
    const live: TokenEntry[] = [];
    for (const t of sess.tokens) {
        const row: TokenDoc | null = store.get("tok", t.h);
        if (row != null && row.exp > now && t.exp > now) {
            live.push(t);
        } else {
            store.delete("tok", t.h);
        }
    }
    if (live.length === 0) {
        sess.tokens = [];
        store.put("sess", String(userId), sess);
        return null;
    }
    const next = newSecret();
    sess.refresh = { h: hashSecret(next), exp: now + config.refreshSeconds * 1000 };
    const exp = now + config.sessionSeconds * 1000;
    live.forEach((t: TokenEntry) => {
        t.exp = exp;
        const row: TokenDoc = { userId: userId, exp: exp };
        store.put("tok", t.h, row);
    });
    sess.tokens = live;
    store.put("sess", String(userId), sess);
    return { refreshToken: next };
}

// Seconds the session behind a hash has left (at least 1).
export function secondsLeft(h: string, now: number): number {
    const tok: TokenDoc | null = store.get("tok", h);
    if (tok == null) {
        return 0;
    }
    return Math.max(1, Math.floor((tok.exp - now) / 1000));
}
