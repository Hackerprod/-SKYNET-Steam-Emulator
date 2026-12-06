// Accounts and their store layout (collection / id):
//   accounts/<userId>  steamIndex/<identity>  inventory/<userId>  sess/<userId>  tok/<h>
//   meta/counters  meta/guestIndex  meta/guestRate  meta/fails
// Multi-document writes put the source-of-truth document last (steamIndex for "who is this identity"), so a crash leaves
// only harmless orphans.
import { log, store, time } from "../../framework/backend";
import { purgeLobby, purgeSocial } from "./cleanup";
import { isGuestIdentity } from "./identity";
import { grantLegal, grantStarter } from "./inventory";
import { FAIL_WINDOW_MS, FIRST_USER_ID, GUEST_WINDOW_MS, MAX_TRACKED_ADDRESSES } from "./limits";
import {
    AccountDoc,
    AddressWindow,
    Config,
    CountersDoc,
    FailsDoc,
    GuestEntry,
    GuestIndexDoc,
    InventoryDoc,
    SessionDoc,
    WindowDoc
} from "./types";

interface StoreRow {
    id: string;
}

const DAY_MS = 24 * 60 * 60 * 1000;

export function loadCounters(): CountersDoc {
    const doc: CountersDoc | null = store.get("meta", "counters");
    if (doc == null) {
        return { nextUserId: FIRST_USER_ID, accounts: 0, guests: 0 };
    }
    return doc;
}

export function loadAccount(userId: number): AccountDoc | null {
    return store.get("accounts", String(userId));
}

export function loadInventory(userId: number): InventoryDoc | null {
    return store.get("inventory", String(userId));
}

function loadGuestIndex(): GuestIndexDoc {
    const doc: GuestIndexDoc | null = store.get("meta", "guestIndex");
    return doc == null ? { entries: [] } : doc;
}

// Removes every row of an account. Rows that make the account reachable go first, the account document last.
export function purgeAccount(userId: number): void {
    const account = loadAccount(userId);
    const id = String(userId);
    if (account != null) {
        store.delete("steamIndex", account.identity);
        store.delete("names", account.name.toLowerCase());
    }
    const sess: SessionDoc | null = store.get("sess", id);
    if (sess != null) {
        for (const token of sess.tokens) {
            store.delete("tok", token.h);
        }
    }
    store.delete("sess", id);
    purgeSocial(userId);
    purgeLobby(userId);
    store.delete("inventory", id);
    store.delete("quests", id);
    const storage: StoreRow[] = store.list("storage", id + "/", 1000);
    for (const row of storage) {
        store.delete("storage", row.id);
    }
    const suffix = "/" + id;
    const queued: StoreRow[] = store.list("queue", "", 1000);
    for (const row of queued) {
        if (row.id.endsWith(suffix)) {
            store.delete("queue", row.id);
        }
    }
    const index = loadGuestIndex();
    index.entries = index.entries.filter((e: GuestEntry) => e.userId !== userId);
    store.put("meta", "guestIndex", index);
    if (account != null) {
        const counters = loadCounters();
        counters.accounts = Math.max(0, counters.accounts - 1);
        if (isGuestIdentity(account.identity)) {
            counters.guests = Math.max(0, counters.guests - 1);
        }
        store.put("meta", "counters", counters);
        store.delete("accounts", id);
    }
}

// Lazy windowed counter: true when one more event fits in the window (and records it).
function takeFromWindow(doc: WindowDoc, now: number, windowMs: number, limit: number): boolean {
    if (now - doc.windowStart >= windowMs) {
        doc.windowStart = now;
        doc.count = 0;
    }
    if (doc.count >= limit) {
        return false;
    }
    doc.count++;
    return true;
}

export interface Resolved {
    userId: number;
    // null when the account could be resolved or created; otherwise [HTTP status, message]
    refusal: [number, string] | null;
}

function refused(status: number, message: string): Resolved {
    return { userId: 0, refusal: [status, message] };
}

// The account of an identity ("steam:<SteamID64>" or "guest:<address>"), created on first use. A Steam identity is proven
// by its ticket, so only maxAccounts limits it; the guest limits below apply to guests only.
export function accountForIdentity(identity: string, config: Config, now: number): Resolved {
    if (isGuestIdentity(identity)) {
        return accountForGuest(identity, config, now);
    }
    const known: { userId: number } | null = store.get("steamIndex", identity);
    if (known != null && loadAccount(known.userId) != null) {
        return { userId: known.userId, refusal: null };
    }
    const counters = loadCounters();
    if (counters.accounts >= config.maxAccounts) {
        return refused(503, "account limit reached");
    }
    const userId = counters.nextUserId;
    counters.nextUserId = userId + 1;
    counters.accounts++;
    store.put("meta", "counters", counters);
    const inventory: InventoryDoc = { userId: userId, version: 1, stackables: [], quests: [], ops: [] };
    if (config.legalTermsAcceptedByDefault) {
        grantLegal(inventory);
    }
    grantStarter(inventory, config);
    store.put("inventory", String(userId), inventory);
    const account: AccountDoc = {
        userId: userId,
        name: "Player" + String(userId),
        title: config.defaultTitle,
        picture: config.defaultPicture,
        displayFlags: config.defaultDisplayFlags,
        identity: identity,
        createdAt: now,
        lastSeen: now,
        banned: false
    };
    store.put("accounts", String(userId), account);
    store.put("steamIndex", identity, { userId: userId });
    log.info(`steam account ${userId} created`);
    return { userId: userId, refusal: null };
}

// The account of a guest identity, created on first use. Creation is limited by maxAccounts, maxGuests (an idle guest
// is evicted to make room) and newGuestsPer5Min.
export function accountForGuest(identity: string, config: Config, now: number): Resolved {
    const known: { userId: number } | null = store.get("steamIndex", identity);
    if (known != null && loadAccount(known.userId) != null) {
        return { userId: known.userId, refusal: null };
    }
    const rate: WindowDoc = store.get("meta", "guestRate") ?? { windowStart: now, count: 0 };
    if (!takeFromWindow(rate, now, GUEST_WINDOW_MS, config.newGuestsPer5Min)) {
        return refused(429, "too many new accounts, try again later");
    }
    let index = loadGuestIndex();
    if (index.entries.length >= config.maxGuests) {
        let oldest: GuestEntry | null = null;
        for (const entry of index.entries) {
            if (
                now - entry.lastSeen > config.guestIdleDays * DAY_MS &&
                (oldest == null || entry.lastSeen < oldest.lastSeen)
            ) {
                oldest = entry;
            }
        }
        if (oldest == null) {
            return refused(503, "guest account limit reached");
        }
        log.warn(`evicting idle guest account ${oldest.userId}`);
        purgeAccount(oldest.userId);
        index = loadGuestIndex();
    }
    const counters = loadCounters();
    if (counters.accounts >= config.maxAccounts) {
        return refused(503, "account limit reached");
    }
    const userId = counters.nextUserId;
    counters.nextUserId = userId + 1;
    counters.accounts++;
    counters.guests++;
    store.put("meta", "counters", counters);
    const inventory: InventoryDoc = { userId: userId, version: 1, stackables: [], quests: [], ops: [] };
    if (config.legalTermsAcceptedByDefault) {
        grantLegal(inventory);
    }
    grantStarter(inventory, config);
    store.put("inventory", String(userId), inventory);
    const account: AccountDoc = {
        userId: userId,
        name: "Guest" + String(userId),
        title: config.defaultTitle,
        picture: config.defaultPicture,
        displayFlags: config.defaultDisplayFlags,
        identity: identity,
        createdAt: now,
        lastSeen: now,
        banned: false
    };
    store.put("accounts", String(userId), account);
    index.entries.push({ userId: userId, lastSeen: now });
    store.put("meta", "guestIndex", index);
    store.put("meta", "guestRate", rate);
    store.put("steamIndex", identity, { userId: userId });
    log.warn(`guest account ${userId} created`);
    return { userId: userId, refusal: null };
}

// Records a login of an existing or new account (last seen, guest idle tracking).
export function touchAccount(userId: number, now: number): void {
    const account = loadAccount(userId);
    if (account == null) {
        return;
    }
    account.lastSeen = now;
    store.put("accounts", String(userId), account);
    const index = loadGuestIndex();
    for (const entry of index.entries) {
        if (entry.userId === userId) {
            entry.lastSeen = now;
            store.put("meta", "guestIndex", index);
            return;
        }
    }
}

// Failed-login cap per client address: one bounded document, lazy windows.
export function failuresLeft(ip: string, config: Config): boolean {
    const doc: FailsDoc = store.get("meta", "fails") ?? { addresses: [] };
    const now = time.nowMs();
    for (const entry of doc.addresses) {
        if (entry.ip === ip) {
            return now - entry.windowStart >= FAIL_WINDOW_MS || entry.count < config.failedLoginsPer5Min;
        }
    }
    return true;
}

export function recordFailure(ip: string): void {
    const doc: FailsDoc = store.get("meta", "fails") ?? { addresses: [] };
    const now = time.nowMs();
    const live: AddressWindow[] = doc.addresses.filter((e: AddressWindow) => now - e.windowStart < FAIL_WINDOW_MS);
    let found = false;
    for (const entry of live) {
        if (entry.ip === ip) {
            entry.count++;
            found = true;
        }
    }
    if (!found) {
        live.push({ ip: ip, windowStart: now, count: 1 });
    }
    while (live.length > MAX_TRACKED_ADDRESSES) {
        live.shift();
    }
    store.put("meta", "fails", { addresses: live });
}
