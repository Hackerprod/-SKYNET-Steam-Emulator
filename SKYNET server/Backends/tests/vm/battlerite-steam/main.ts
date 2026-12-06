// Steam encrypted app ticket identity against the Battlerite module: valid, expired, stale, wrong key, wrong app, damaged,
// truncated, oversized and replayed tickets. Tickets are built by the harness from decimal SteamID64 text, so the ids
// (above 2^53) never pass through a script number.
import { crypto, enc, store } from "../../../framework/backend";
import { handle } from "../../../battlerite/main";
import { seenBefore } from "../../../battlerite/modules/identity";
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

// A ticket is the same bytes for the same id and times, so each call uses another issue second (a real server issues one
// ticket per id and minute); a repeat of one ticket is a replay.
let serial = 0;
function fresh(steamId: string, key: Uint8Array = KEY): string {
    const now = Math.floor(Date.now() / 1000);
    serial = (serial + 1) % 500;
    return ticket(steamId, now - serial, now + 3600, key);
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
    const strikes = JSON.stringify(store.get("meta", "fails"));
    expectError("the same ticket again", await send("POST", STEAM, [], loginBody(t)), 401);
    eq("a replay is not a failed login of the address", JSON.stringify(store.get("meta", "fails")), strikes);
    const seen = JSON.stringify(store.list("ticketsSeen", "", 100));
    check("the replay record holds a hash, not the ticket", seen.indexOf(t) < 0 && seen.indexOf("76561198") < 0);
    // The record is bounded per document (256 entries) and forgets entries older than the window.
    for (let i = 0; i < 300; i++) {
        seenBefore("a" + String(i).padStart(10, "0"), Date.now(), 600000);
    }
    const shard = must(store.get("ticketsSeen", "a"));
    eq("a shard stays within its cap", shard.entries.length, 256);
    check(
        "the oldest entries were dropped, the newest kept",
        seenBefore("a" + "299".padStart(10, "0"), Date.now(), 600000)
    );
    check("a dropped entry is new again", !seenBefore("a" + "0".padStart(10, "0"), Date.now(), 600000));
    store.put("ticketsSeen", "b", { entries: [{ h: "bold", at: Date.now() - 3600000 }] });
    check("an entry older than the window is forgotten", !seenBefore("bold", Date.now(), 600000));
    eq("and the old entry is gone", must(store.get("ticketsSeen", "b")).entries.length, 1);
}

async function encodings(): Promise<void> {
    resetFails();
    const id = ["76561198", "000000777"].join("");
    const text = fresh(id);
    const bytes = must(enc.fromBase64(text));
    eq("the original ticket logs in", (await send("POST", STEAM, [], loginBody(text))).status, 200);
    const variants: [string, string][] = [];
    variants.push(["whitespace in the text", text.substring(0, 8) + " " + text.substring(8)]);
    variants.push(["newline in the text", text.substring(0, 12) + "\n" + text.substring(12)]);
    variants.push(["trailing whitespace", text + " "]);
    // The padding characters carry no data when the length is not a multiple of 3: change the last data character
    // to another one with the same top bits (non-canonical trailing bits).
    const padStart = text.indexOf("=");
    if (padStart > 0) {
        const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        const last = alphabet.indexOf(text.charAt(padStart - 1));
        const other = alphabet.charAt(last ^ 1);
        variants.push([
            "non-canonical trailing bits",
            text.substring(0, padStart - 1) + other + text.substring(padStart)
        ]);
    }
    variants.push(["without padding", text.replace(/=+$/, "")]);
    variants.push(["url-safe alphabet", text.replaceAll("+", "-").replaceAll("/", "_")]);
    // Non-canonical varints in the outer message: tag 0x08 sent as 0x88 0x00, and a fifth byte with overflow bits.
    const longTag = new Uint8Array(bytes.length + 1);
    longTag[0] = 0x88;
    longTag[1] = 0x00;
    longTag.set(bytes.slice(1), 2);
    variants.push(["non-minimal varint tag", enc.base64(longTag)]);
    const overflow = new Uint8Array(bytes.length + 4);
    overflow.set([0x08, 0x81, 0x80, 0x80, 0x80, 0x70]);
    overflow.set(bytes.slice(2), 6);
    variants.push(["varint with overflow bits", enc.base64(overflow)]);
    for (const [name, variant] of variants) {
        const d = await send("POST", STEAM, [], loginBody(variant));
        check(`variant "${name}" is not accepted`, d.status !== 200, "status " + d.status);
    }
    resetFails();
}

// With the manifest flag on and no key that can be read, every login is refused: the guest rule is never reached.
async function noKey(): Promise<void> {
    resetFails();
    store.delete("meta", "guestRate");
    beTestTicketSetup(APP, null, true);
    const before = must(store.get("meta", "counters")).accounts;
    expectError("flag on, no key", await send("POST", STEAM, [], loginBody(ticketKeyText())), 401);
    eq("no account was created", must(store.get("meta", "counters")).accounts, before);
    check("no guest identity exists", store.get("steamIndex", "guest:127.0.0.1") == null);
    beTestTicketSetup(APP, KEY);
    resetFails();
}

function ticketKeyText(): string {
    return enc.base64(crypto.randomBytes(24));
}

// The validation forgery: a client chose the user data of an issued ticket and cut a ticket for another SteamID out of it.
async function forgery(): Promise<void> {
    resetFails();
    const now = Math.floor(Date.now() / 1000);
    const victim = ["76561198", "000000888"].join("");
    const forged = beTestForgedTicket(victim, APP, KEY, now, now + 3600);
    expectError("forged ticket for another SteamID", await send("POST", STEAM, [], loginBody(forged)), 401);
    check("no account exists for the victim", store.get("steamIndex", "steam:" + victim) == null);
    expectError(
        "a genuine ticket without the keyed tag",
        await send("POST", STEAM, [], loginBody(beTestMakeTicket(victim, APP, KEY, now, now + 3600, false))),
        401
    );
    check("still no account for the victim", store.get("steamIndex", "steam:" + victim) == null);
    resetFails();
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
    await encodings();
    await noKey();
    await forgery();
    await failureCap();
    await logs();
    await guestDefault();
    return summarize();
}
