// Steam encrypted app ticket identity against the Battlerite module: valid, expired, stale, wrong key, wrong app, damaged,
// truncated, oversized and replayed tickets. Tickets are built by the harness from decimal SteamID64 text, so the ids
// (above 2^53) never pass through a script number.
import { crypto, enc, store } from "../../../framework/backend";
import { handle } from "../../../battlerite/main";
import { expectError, login, loginBody, parsedStream, send, useEntry } from "../lib/battlerite";
import { check, eq, must, summarize } from "../lib/check";

const STEAM = "/auth/steam-async/v1";
const APP = 504370;

// Runtime-built ids: no script number literal above 2^53 appears in this file.
const ID_A = ["76561198", "000000123"].join("");
const ID_B = ["76561198", "000000457"].join("");
const ID_C = ["1", "8446744073709551615"].join("");
const KEY = crypto.randomBytes(32);

function ticket(
    steamId: string,
    issuedAt: number,
    validUntil: number,
    key: Uint8Array = KEY,
    app: number = APP
): string {
    return beTestMakeTicket(steamId, app, key, issuedAt, validUntil);
}

function fresh(steamId: string, key: Uint8Array = KEY): string {
    const now = Math.floor(Date.now() / 1000);
    return ticket(steamId, now, now + 3600, key);
}

function resetFails(): void {
    store.delete("meta", "fails");
}

async function accepted(): Promise<void> {
    const a = await login([], false, fresh(ID_A));
    eq("first Steam account gets the first user id", a.userId, 1000);
    const doc = must(store.get("accounts", "1000"));
    eq("the identity keeps every digit of the SteamID64", doc.identity, "steam:" + ID_A);
    eq("steamIndex maps the identity to the user", must(store.get("steamIndex", "steam:" + ID_A)).userId, 1000);
    eq("a Steam account is not a guest", must(store.get("meta", "counters")).guests, 0);
    const again = await login([], false, fresh(ID_A));
    eq("a new ticket of the same Steam id gives the same account", again.userId, 1000);
    check("a new login makes a new session", again.sessionId !== a.sessionId);
    const b = await login([], false, fresh(ID_B));
    eq("another Steam id gets another account", b.userId, 1001);
    eq("accounts counted", must(store.get("meta", "counters")).accounts, 2);
    check("the largest id text is kept as text", (await login([], false, fresh(ID_C))).userId === 1002);
    eq("a 20 digit id is stored exactly", must(store.get("accounts", "1002")).identity, "steam:" + ID_C);
    const d = await send("POST", STEAM, [], loginBody(fresh(ID_A)));
    eq("login status", d.status, 200);
    eq("login answer is two documents", parsedStream(d).length, 2);
    eq("the userId of the answer is the module id, not the Steam id", parsedStream(d)[1].userId, 1000);
}

async function refused(): Promise<void> {
    resetFails();
    const now = Math.floor(Date.now() / 1000);
    expectError("expired ticket", await send("POST", STEAM, [], loginBody(ticket(ID_A, now - 7200, now - 3600))), 401);
    expectError(
        "stale ticket (older than the window)",
        await send("POST", STEAM, [], loginBody(ticket(ID_A, now - 700, now + 3600))),
        401
    );
    expectError(
        "ticket issued in the future",
        await send("POST", STEAM, [], loginBody(ticket(ID_A, now + 300, now + 3600))),
        401
    );
    const near = await send("POST", STEAM, [], loginBody(ticket(ID_A, now + 20, now + 3600)));
    eq("a few seconds of clock skew are accepted", near.status, 200);
    expectError("wrong key", await send("POST", STEAM, [], loginBody(fresh(ID_A, crypto.randomBytes(32)))), 401);
    expectError(
        "ticket of another app",
        await send("POST", STEAM, [], loginBody(ticket(ID_A, now, now + 3600, KEY, 480))),
        401
    );
    const good = must(enc.fromBase64(fresh(ID_B)));
    expectError("truncated", await send("POST", STEAM, [], loginBody(enc.base64(good.slice(0, good.length - 7)))), 401);
    expectError("only the first bytes", await send("POST", STEAM, [], loginBody(enc.base64(good.slice(0, 20)))), 401);
    const flipped = new Uint8Array(good);
    flipped[flipped.length - 3] = flipped[flipped.length - 3] ^ 1;
    expectError("bit flipped", await send("POST", STEAM, [], loginBody(enc.base64(flipped))), 401);
    const extended = new Uint8Array(good.length + 1);
    extended.set(good);
    expectError("trailing byte", await send("POST", STEAM, [], loginBody(enc.base64(extended))), 401);
    expectError(
        "random bytes of a plausible size",
        await send("POST", STEAM, [], loginBody(enc.base64(crypto.randomBytes(144)))),
        401
    );
    expectError(
        "a large random blob within the size cap",
        await send("POST", STEAM, [], loginBody(enc.base64(crypto.randomBytes(4096)))),
        401
    );
    expectError("oversized text", await send("POST", STEAM, [], loginBody("A".repeat(90000))), 400);
    expectError("not base64", await send("POST", STEAM, [], loginBody("!!!not base64!!!")), 400);
    eq("no guest was created by any refusal", must(store.get("meta", "counters")).guests, 0);
    check("no guest identity exists", store.get("steamIndex", "guest:127.0.0.1") == null);
}

async function replay(): Promise<void> {
    resetFails();
    const t = fresh(["76561198", "000000999"].join(""));
    eq("first use of a ticket", (await send("POST", STEAM, [], loginBody(t))).status, 200);
    expectError("the same ticket again", await send("POST", STEAM, [], loginBody(t)), 401);
    const seen = JSON.stringify(store.get("meta", "ticketsSeen"));
    check("the replay record holds a hash, not the ticket", seen.indexOf(t) < 0 && seen.indexOf("76561198") < 0);
    // The record is bounded.
    const entries: { h: string; at: number }[] = [];
    for (let i = 0; i < 600; i++) {
        entries.push({ h: "h" + i, at: Date.now() });
    }
    store.put("meta", "ticketsSeen", { entries: entries });
    eq("a login after a full record", (await send("POST", STEAM, [], loginBody(fresh(ID_B)))).status, 200);
    check("the record stays within its cap", must(store.get("meta", "ticketsSeen")).entries.length <= 512);
    // Entries older than the window are forgotten.
    store.put("meta", "ticketsSeen", { entries: [{ h: "old", at: Date.now() - 3600000 }] });
    eq("an expired record is dropped", (await send("POST", STEAM, [], loginBody(fresh(ID_A)))).status, 200);
    eq("the old entry is gone", must(store.get("meta", "ticketsSeen")).entries.length, 1);
}

async function logs(): Promise<void> {
    const text = beTestLogs().join("\n");
    check("no ticket in the log", text.indexOf("AAAA") < 0 && text.indexOf(enc.base64(KEY)) < 0);
    check("no Steam id in the log", text.indexOf("76561198") < 0 && text.indexOf(ID_C) < 0);
}

async function failureCap(): Promise<void> {
    resetFails();
    let last = 0;
    for (let i = 0; i < 22; i++) {
        last = (await send("POST", STEAM, [], loginBody(fresh(ID_A, crypto.randomBytes(32))))).status;
    }
    eq("invalid tickets count as failed logins and end in the cap", last, 429);
    resetFails();
}

async function guestDefault(): Promise<void> {
    // Without the manifest opt-in (the fake host reports it off) the guest rule applies as before.
    beTestTicketSetup(APP, null);
    resetFails();
    store.delete("meta", "guestRate");
    const g = await login();
    check("guest login still works without the opt-in", g.userId >= 1000);
    const guest = must(store.get("accounts", String(g.userId)));
    eq("guest identity", guest.identity.indexOf("guest:"), 0);
    eq("guest counted", must(store.get("meta", "counters")).guests, 1);
    // An opted-in module never reaches the guest rule for a request without a ticket.
    beTestTicketSetup(APP, KEY);
}

export async function run(): Promise<string> {
    useEntry(handle);
    beTestTicketSetup(APP, KEY);
    await accepted();
    await refused();
    await replay();
    await failureCap();
    await logs();
    await guestDefault();
    return summarize();
}
