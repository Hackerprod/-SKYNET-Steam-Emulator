// Hostile and malformed input against the Battlerite module: bodies, keys, bearers, refresh tokens, quotas, eviction
// and the WebSocket binding.
import { enc, json, store } from "../../../framework/backend";
import { handle, handleWs } from "../../../battlerite/main";
import { setIdentityResolver } from "../../../battlerite/modules/identity";
import { encodePublish, encodeSubUnsub, SUBSCRIBE } from "../../../battlerite/modules/protobuf";
import {
    bearer,
    expectError,
    expectUnauthorized,
    login,
    loginBody,
    parsed,
    send,
    sha256Hex,
    ticketKey,
    useEntry
} from "../lib/battlerite";
import { check, eq, must, summarize } from "../lib/check";
import { wsBinary, wsOpen, wsText } from "../lib/ws";

const STEAM = "/auth/steam-async/v1";
const REFRESH = "/auth/refresh/v1";

// Simulated client addresses: tests pick the identity through a header (the harness always reports one address).
function ipHeader(ip: string): string[][] {
    return [["X-Test-Ip", ip]];
}

function resetGuestRate(): void {
    store.delete("meta", "guestRate");
}

// Between sections: forget failed-login windows and the new-guest window (the harness reports one client address).
function resetFails(): void {
    store.delete("meta", "fails");
    resetGuestRate();
}

async function bodyCases(): Promise<void> {
    const cases: [string, string][] = [
        ["not JSON", "this is not json"],
        ["empty body", ""],
        ["JSON array", "[1,2,3]"],
        ["JSON string", '"abc"'],
        ["JSON null", "null"],
        ["key missing", "{}"],
        ["key is a number", '{"key":12345}'],
        ["key is null", '{"key":null}'],
        ["key is an object", '{"key":{"a":1}}'],
        ["key is empty", '{"key":""}'],
        ["key is not base64", '{"key":"!!!!!!!!!!!!!!!!!!!!!!!!"}'],
        ["key too short (8 bytes)", json.stringify({ key: enc.base64(new Uint8Array(8)) })],
        ["key over the cap", json.stringify({ key: "A".repeat(87388) })]
    ];
    for (const c of cases) {
        resetFails();
        expectError("steam-async " + c[0], await send("POST", STEAM, [], c[1]), 400);
    }
    resetFails();
    // Oversized body: refused before parsing
    const huge = await send("POST", STEAM, [], '{"key":"' + "A".repeat(300 * 1024) + '"}');
    expectError("steam-async body of 300 KiB", huge, 413);
    // A hex key is valid base64 text: the shape check accepts it (it proves nothing, see the identity notes).
    const hexKey = enc.hex(new Uint8Array(24));
    eq(
        "a hex string passes the base64 shape check",
        (await send("POST", STEAM, [], json.stringify({ key: hexKey }))).status,
        200
    );
    // Unknown fields are ignored; the property name matches case-insensitively.
    const extra = await send("POST", STEAM, [], json.stringify({ KEY: ticketKey(), extra: { a: [1, 2] }, userID: 5 }));
    eq("unknown fields are ignored and KEY matches case-insensitively", extra.status, 200);
}

async function bearerCases(): Promise<void> {
    resetFails();
    const a = await login(ipHeader("10.0.0.1"));
    const b = await login(ipHeader("10.0.0.2"));
    check("two addresses are two accounts", a.userId !== b.userId);
    eq("own token works", (await send("GET", "/account/v1", bearer(a.sessionId))).status, 200);
    eq(
        "the account belongs to the token's user",
        parsed(await send("GET", "/account/v1", bearer(b.sessionId))).profile.userId,
        String(b.userId)
    );
    expectUnauthorized(
        "lower case scheme",
        await send("GET", "/account/v1", [["Authorization", "bearer " + a.sessionId]])
    );
    expectUnauthorized("two spaces", await send("GET", "/account/v1", [["Authorization", "Bearer  " + a.sessionId]]));
    expectUnauthorized(
        "trailing space",
        await send("GET", "/account/v1", [["Authorization", "Bearer " + a.sessionId + " "]])
    );
    expectUnauthorized("no scheme", await send("GET", "/account/v1", [["Authorization", a.sessionId]]));
    expectUnauthorized("empty token", await send("GET", "/account/v1", [["Authorization", "Bearer "]]));
    expectUnauthorized("long token", await send("GET", "/account/v1", bearer("A".repeat(5000))));
    expectUnauthorized("token with a separator", await send("GET", "/account/v1", bearer(a.sessionId + ",x")));
    expectUnauthorized(
        "duplicated Authorization header",
        await send("GET", "/account/v1", [
            ["Authorization", "Bearer " + a.sessionId],
            ["authorization", "Bearer " + b.sessionId]
        ])
    );
    eq(
        "header name case does not matter",
        (await send("GET", "/account/v1", [["authorization", "Bearer " + a.sessionId]])).status,
        200
    );
    expectUnauthorized(
        "the hash of a token is not a token",
        await send("GET", "/account/v1", bearer(sha256Hex(a.sessionId)))
    );

    // Expired token (seeded row): refused and the row is purged on presentation.
    const h = sha256Hex(a.sessionId);
    store.put("tok", h, { userId: a.userId, exp: 1 });
    expectUnauthorized("expired token", await send("GET", "/account/v1", bearer(a.sessionId)));
    eq("the expired tok row is deleted when presented", store.get("tok", h), null);

    // Orphan tok row (not listed in sess/<userId>) does not authenticate.
    const orphan = "ABCDEF0123456789ABCDEF0123456789";
    store.put("tok", sha256Hex(orphan), { userId: b.userId, exp: 9000000000000 });
    expectUnauthorized("orphan tok row", await send("GET", "/account/v1", bearer(orphan)));
    // A tok row of another user than the one whose sess lists it does not authenticate either.
    const stolen = await login(ipHeader("10.0.0.3"));
    store.put("tok", sha256Hex(stolen.sessionId), { userId: a.userId, exp: 9000000000000 });
    expectUnauthorized("tok row pointing at another user", await send("GET", "/account/v1", bearer(stolen.sessionId)));
    store.put("tok", sha256Hex(stolen.sessionId), { userId: stolen.userId, exp: 9000000000000 });
    eq("restored row authenticates again", (await send("GET", "/account/v1", bearer(stolen.sessionId))).status, 200);

    // Banned account.
    const acc = must(store.get("accounts", String(stolen.userId)));
    acc.banned = true;
    store.put("accounts", String(stolen.userId), acc);
    expectUnauthorized("banned account", await send("GET", "/account/v1", bearer(stolen.sessionId)));
}

async function refreshCases(): Promise<void> {
    resetFails();
    const a = await login(ipHeader("10.0.1.1"));
    const b = await login(ipHeader("10.0.1.2"));
    const bodyOf = (token: string, userId: unknown): string => json.stringify({ refreshToken: token, userId: userId });
    expectError(
        "refresh with another user's id",
        await send("POST", REFRESH, [], bodyOf(a.refreshToken, b.userId)),
        401
    );
    eq(
        "the refresh token of the owner still works after that attempt",
        (await send("POST", REFRESH, [], bodyOf(a.refreshToken, a.userId))).status,
        200
    );
    expectError("refresh token reuse", await send("POST", REFRESH, [], bodyOf(a.refreshToken, a.userId)), 401);
    expectError(
        "refresh with a string user id",
        await send("POST", REFRESH, [], bodyOf(b.refreshToken, String(b.userId))),
        400
    );
    expectError("refresh with a negative user id", await send("POST", REFRESH, [], bodyOf(b.refreshToken, -5)), 400);
    expectError(
        "refresh with a fractional user id",
        await send("POST", REFRESH, [], bodyOf(b.refreshToken, 1000.5)),
        400
    );
    expectError(
        "refresh with a user id above 2^53",
        await send("POST", REFRESH, [], '{"refreshToken":"' + b.refreshToken + '","userId":4611686018427387905}'),
        400
    );
    expectError(
        "refresh with a user id above 2^63",
        await send("POST", REFRESH, [], '{"refreshToken":"' + b.refreshToken + '","userId":18446744073709551615}'),
        400
    );
    expectError("refresh without a token", await send("POST", REFRESH, [], '{"userId":' + b.userId + "}"), 400);
    expectError(
        "refresh with a numeric token",
        await send("POST", REFRESH, [], '{"refreshToken":5,"userId":' + b.userId + "}"),
        400
    );
    expectError("refresh with a long token", await send("POST", REFRESH, [], bodyOf("A".repeat(5000), b.userId)), 401);
    // Expired refresh token (seeded).
    const sess = must(store.get("sess", String(b.userId)));
    sess.refresh.exp = 1;
    store.put("sess", String(b.userId), sess);
    expectError("refresh after expiry", await send("POST", REFRESH, [], bodyOf(b.refreshToken, b.userId)), 401);
    // Unknown user.
    expectError("refresh of an unknown user", await send("POST", REFRESH, [], bodyOf(b.refreshToken, 999999)), 401);
    // Validate edge cases.
    expectError("validate with a number", await send("POST", "/auth/validate/v1", [], '{"sessionID":5}'), 400);
    expectError("validate with another body", await send("POST", "/auth/validate/v1", [], "x"), 400);
}

async function sessionCases(): Promise<void> {
    resetFails();
    const sessions: string[] = [];
    let userId = 0;
    for (let i = 0; i < 5; i++) {
        const l = await login(ipHeader("10.0.2.1"));
        sessions.push(l.sessionId);
        userId = l.userId;
    }
    const doc = must(store.get("sess", String(userId)));
    eq("at most four sessions are kept", doc.tokens.length, 4);
    eq(
        "the oldest session no longer authenticates",
        (await send("GET", "/account/v1", bearer(sessions[0]))).status,
        401
    );
    eq("the oldest tok row is deleted", store.get("tok", sha256Hex(sessions[0])), null);
    eq("the newest session works", (await send("GET", "/account/v1", bearer(sessions[4]))).status, 200);
    eq("the second session still works", (await send("GET", "/account/v1", bearer(sessions[1]))).status, 200);
}

async function guestCases(): Promise<void> {
    resetFails();
    store.delete("meta", "counters");
    store.delete("meta", "guestIndex");
    // newGuestsPer5Min: the sixth new address within the window is refused.
    resetGuestRate();
    const created: number[] = [];
    for (let i = 0; i < 5; i++) {
        created.push((await login(ipHeader("10.1.0." + i))).userId);
    }
    const sixth = await send("POST", STEAM, ipHeader("10.1.0.99"), loginBody());
    expectError("sixth new guest in the window", sixth, 429);
    eq(
        "an existing address still logs in at the cap",
        (await send("POST", STEAM, ipHeader("10.1.0.0"), loginBody())).status,
        200
    );
    // maxGuests (64): fill with the rate window reset each time, then the 65th is refused.
    for (let i = 5; i < 64; i++) {
        resetGuestRate();
        const d = await send("POST", STEAM, ipHeader("10.1.0." + i), loginBody());
        if (d.status !== 200) {
            check("guest " + i + " created", false, "status " + d.status);
            return;
        }
    }
    eq("64 guests exist", must(store.get("meta", "counters")).guests, 64);
    resetGuestRate();
    expectError("the 65th guest", await send("POST", STEAM, ipHeader("10.1.1.1"), loginBody()), 503);
    // Idle eviction: age one guest beyond guestIdleDays; the 65th now evicts it and purges all its rows.
    const victim = created[0];
    const victimAccount = must(store.get("accounts", String(victim)));
    const index = must(store.get("meta", "guestIndex"));
    for (const e of index.entries) {
        if (e.userId === victim) {
            e.lastSeen = 1;
        }
    }
    store.put("meta", "guestIndex", index);
    store.put("queue", "eu/" + victim, { startedMs: 1 });
    store.put("storage", victim + "/settings", { v: 1 });
    resetGuestRate();
    const newcomer = await send("POST", STEAM, ipHeader("10.1.1.1"), loginBody());
    eq("the 65th guest replaces an idle one", newcomer.status, 200);
    eq("evicted account row", store.get("accounts", String(victim)), null);
    eq("evicted identity index", store.get("steamIndex", victimAccount.identity), null);
    eq("evicted inventory", store.get("inventory", String(victim)), null);
    eq("evicted sessions", store.get("sess", String(victim)), null);
    eq("evicted queue entry", store.get("queue", "eu/" + victim), null);
    eq("evicted storage file", store.get("storage", victim + "/settings"), null);
    eq("the account counter follows", must(store.get("meta", "counters")).accounts, 64);
    check(
        "the evicted user is not in the guest index",
        json.stringify(store.get("meta", "guestIndex")).indexOf('"userId":' + victim + ",") < 0
    );
    // maxAccounts guards the total too.
    const counters = must(store.get("meta", "counters"));
    counters.accounts = 1000;
    store.put("meta", "counters", counters);
    store.delete("meta", "guestIndex");
    resetGuestRate();
    expectError("account limit", await send("POST", STEAM, ipHeader("10.1.2.1"), loginBody()), 503);
    // No identity: the resolver returns null.
    setIdentityResolver(() => null);
    expectError("a request without an identity", await send("POST", STEAM, [], loginBody()), 400);
    setIdentityResolver((req) => "guest:" + (req.header("X-Test-Ip") ?? "127.0.0.1"));
    // Back to the real count so the next sections can create accounts again.
    counters.accounts = 64;
    store.put("meta", "counters", counters);
}

async function failureCap(): Promise<void> {
    resetFails();
    for (let i = 0; i < 20; i++) {
        eq("failure " + i + " is a 400", (await send("POST", STEAM, [], "x")).status, 400);
    }
    expectError("the 21st attempt is refused", await send("POST", STEAM, [], loginBody()), 429);
    expectError("refresh is refused too", await send("POST", REFRESH, [], "{}"), 429);
    // Window expiry (seeded): an old window does not count.
    const fails = must(store.get("meta", "fails"));
    for (const e of fails.addresses) {
        e.windowStart = 1;
    }
    store.put("meta", "fails", fails);
    eq("an expired window is forgotten", (await send("POST", STEAM, [], loginBody())).status, 200);
    // The tracked address list is bounded.
    const many: unknown[] = [];
    for (let i = 0; i < 300; i++) {
        many.push({ ip: "10.9." + i, windowStart: 9000000000000, count: 1 });
    }
    store.put("meta", "fails", { addresses: many });
    resetFails();
}

async function wsCases(): Promise<void> {
    resetFails();
    const a = await login(ipHeader("10.2.0.1"));
    const b = await login(ipHeader("10.2.0.2"));
    const host = "api-proxy-fe474664.battlerite.net";
    const query = (u: number | string, s: string): string => `userId=${u}&sessionId=${s}&gameId=3`;
    eq(
        "open with another user's id and a valid session",
        (await wsOpen(handleWs, 1, "/connect", query(b.userId, a.sessionId), [], host)).status,
        401
    );
    eq(
        "that answer is a response, not an accept",
        (await wsOpen(handleWs, 1, "/connect", query(b.userId, a.sessionId), [], host)).decision,
        "respond"
    );
    eq("open without a session", (await wsOpen(handleWs, 2, "/connect", `userId=${a.userId}`, [], host)).status, 401);
    eq(
        "open without a user id",
        (await wsOpen(handleWs, 3, "/connect", `sessionId=${a.sessionId}`, [], host)).status,
        401
    );
    eq(
        "open with a non-numeric user id",
        (await wsOpen(handleWs, 4, "/connect", `userId=abc&sessionId=${a.sessionId}`, [], host)).status,
        401
    );
    eq(
        "open with an unknown session",
        (await wsOpen(handleWs, 5, "/connect", query(a.userId, "ABCDEF"), [], host)).status,
        401
    );
    eq(
        "open with a 2^64 user id",
        (await wsOpen(handleWs, 6, "/connect", query("18446744073709551615", a.sessionId), [], host)).status,
        401
    );
    const orphan = "00112233445566778899AABBCCDDEEFF";
    store.put("tok", sha256Hex(orphan), { userId: a.userId, exp: 9000000000000 });
    eq(
        "open with an orphan tok row",
        (await wsOpen(handleWs, 7, "/connect", query(a.userId, orphan), [], host)).status,
        401
    );

    eq(
        "a valid open",
        (await wsOpen(handleWs, 10, "/connect", query(a.userId, a.sessionId), [], host)).decision,
        "accept"
    );
    const me = BigInt(a.userId);
    const other = await wsBinary(
        handleWs,
        10,
        encodeSubUnsub({ userId: me, type: SUBSCRIBE, topic: `${b.userId}_omni_auth` })
    );
    eq("subscribe to another user's topic closes", other.closeCode, 1008);
    eq("nothing was published to it", other.sends.length, 0);

    await wsOpen(handleWs, 11, "/connect", query(a.userId, a.sessionId), [], host);
    const foreign = await wsBinary(
        handleWs,
        11,
        encodeSubUnsub({ userId: BigInt(b.userId), type: SUBSCRIBE, topic: `${b.userId}_login` })
    );
    eq("a frame naming another user closes", foreign.closeCode, 1008);
    eq("and publishes nothing", foreign.sends.length, 0);

    await wsOpen(handleWs, 12, "/connect", query(a.userId, a.sessionId), [], host);
    const announce = await wsBinary(
        handleWs,
        12,
        encodeSubUnsub({ userId: me, type: SUBSCRIBE, topic: "server_announcement" })
    );
    eq("server_announcement is allowed", announce.closeCode, null);
    const unknownTopic = await wsBinary(
        handleWs,
        12,
        encodeSubUnsub({ userId: me, type: SUBSCRIBE, topic: "something_else" })
    );
    eq("an unknown global topic closes", unknownTopic.closeCode, 1008);

    await wsOpen(handleWs, 13, "/connect", query(a.userId, a.sessionId), [], host);
    const unknownOwn = await wsBinary(
        handleWs,
        13,
        encodeSubUnsub({ userId: me, type: SUBSCRIBE, topic: `${a.userId}_unknown_kind` })
    );
    eq(
        "an unknown own topic is accepted and answered with nothing",
        unknownOwn.closeCode === null && unknownOwn.sends.length === 0,
        true
    );
    const prefixTrick = await wsBinary(
        handleWs,
        13,
        encodeSubUnsub({ userId: me, type: SUBSCRIBE, topic: `${a.userId}0_login` })
    );
    eq("a topic that only starts with the user id digits closes", prefixTrick.closeCode, 1008);

    await wsOpen(handleWs, 14, "/connect", query(a.userId, a.sessionId), [], host);
    eq(
        "truncated protobuf closes with 1007",
        (await wsBinary(handleWs, 14, new Uint8Array([0x1a, 0x05, 0x41]))).closeCode,
        1007
    );
    await wsOpen(handleWs, 15, "/connect", query(a.userId, a.sessionId), [], host);
    eq(
        "varint overflow closes with 1007",
        (await wsBinary(handleWs, 15, new Uint8Array([0x08, 255, 255, 255, 255, 255, 255, 255, 255, 255, 2])))
            .closeCode,
        1007
    );
    await wsOpen(handleWs, 16, "/connect", query(a.userId, a.sessionId), [], host);
    const unknownEnum = await wsBinary(
        handleWs,
        16,
        new Uint8Array([0x08, ...Array.from(varintOf(a.userId)), 0x10, 9, 0x1a, 3, 0x61, 0x62, 0x63])
    );
    eq("an unknown enum value is ignored", unknownEnum.closeCode === null && unknownEnum.sends.length === 0, true);
    await wsOpen(handleWs, 17, "/connect", query(a.userId, a.sessionId), [], host);
    eq("a text frame closes with 1003", (await wsText(handleWs, 17, "hello")).closeCode, 1003);
    await wsOpen(handleWs, 18, "/connect", query(a.userId, a.sessionId), [], host);
    eq("an oversized frame closes with 1008", (await wsBinary(handleWs, 18, new Uint8Array(5000))).closeCode, 1008);
    await wsOpen(handleWs, 19, "/connect", query(a.userId, a.sessionId), [], host);
    eq(
        "a PublishMessage from the client is not a SubUnsubMessage and is ignored or closed, never answered",
        (await wsBinary(handleWs, 19, encodePublish({ topic: "x", payloadType: "y", payload: enc.utf8("{}") }))).sends
            .length,
        0
    );

    // Subscription cap per connection.
    await wsOpen(handleWs, 20, "/connect", query(a.userId, a.sessionId), [], host);
    let closedAt: number = -1;
    for (let i = 0; i < 200; i++) {
        const r = await wsBinary(
            handleWs,
            20,
            encodeSubUnsub({ userId: me, type: SUBSCRIBE, topic: `${a.userId}_login` })
        );
        if (r.closeCode != null) {
            closedAt = i;
            break;
        }
    }
    eq("the 65th subscription closes the connection", closedAt, 64);
}

async function expiryCases(): Promise<void> {
    resetFails();
    // A refresh never revives an expired session: it is dropped, and with no live session the refresh is refused.
    const a = await login(ipHeader("10.3.0.1"));
    store.put("tok", sha256Hex(a.sessionId), { userId: a.userId, exp: 1 });
    expectError(
        "refresh with only an expired session",
        await send("POST", REFRESH, [], json.stringify({ refreshToken: a.refreshToken, userId: a.userId })),
        401
    );
    expectUnauthorized("the expired session stays dead", await send("GET", "/account/v1", bearer(a.sessionId)));
    // One live and one expired session: the refresh extends only the live one.
    const old = await login(ipHeader("10.3.0.2"));
    const live = await login(ipHeader("10.3.0.2"));
    store.put("tok", sha256Hex(old.sessionId), { userId: old.userId, exp: 1 });
    const refreshed = await send(
        "POST",
        REFRESH,
        [],
        json.stringify({ refreshToken: live.refreshToken, userId: live.userId })
    );
    eq("refresh with a live session works", refreshed.status, 200);
    expectUnauthorized("the expired sibling is not revived", await send("GET", "/account/v1", bearer(old.sessionId)));
    eq("the live session works", (await send("GET", "/account/v1", bearer(live.sessionId))).status, 200);
    eq("the expired tok row is gone", store.get("tok", sha256Hex(old.sessionId)), null);

    // A bearer is exactly 32 hex characters.
    expectUnauthorized("31 hex characters", await send("GET", "/account/v1", bearer(live.sessionId.substring(1))));
    expectUnauthorized("33 hex characters", await send("GET", "/account/v1", bearer(live.sessionId + "A")));
    expectUnauthorized("non-hex letters", await send("GET", "/account/v1", bearer("G".repeat(32))));

    // A WebSocket ends with its session: the next frame after the expiry closes it.
    const host = "api-proxy-fe474664.battlerite.net";
    const w = await login(ipHeader("10.3.0.3"));
    await wsOpen(handleWs, 40, "/connect", `userId=${w.userId}&sessionId=${w.sessionId}&gameId=1`, [], host);
    const frame = encodeSubUnsub({ userId: BigInt(w.userId), type: SUBSCRIBE, topic: `${w.userId}_login` });
    eq("a live session keeps the socket", (await wsBinary(handleWs, 40, frame)).closeCode, null);
    store.put("tok", sha256Hex(w.sessionId), { userId: w.userId, exp: 1 });
    const closed = await wsBinary(handleWs, 40, frame);
    eq("the frame after the expiry closes the socket", closed.closeCode, 1008);
    eq("and publishes nothing", closed.sends.length, 0);

    // The version header is read leniently and never decides access; a mismatch is only logged.
    resetFails();
    const odd = await send(
        "POST",
        STEAM,
        [
            ["Client-Version", "Bloodgate=1,Gameplay=2"],
            ["GameId", "x"]
        ],
        loginBody()
    );
    eq("a mismatched client version still logs in", odd.status, 200);
    check(
        "the mismatch is logged",
        beTestLogs().some((l: string) => l.indexOf("client version 1/2 differs") >= 0)
    );
}

function varintOf(value: number): number[] {
    const out: number[] = [];
    let rest: number = value;
    while (rest >= 128) {
        out.push((rest % 128) + 128);
        rest = Math.floor(rest / 128);
    }
    out.push(rest);
    return out;
}

export async function run(): Promise<string> {
    useEntry(handle);
    setIdentityResolver((req) => "guest:" + (req.header("X-Test-Ip") ?? "127.0.0.1"));
    try {
        await bodyCases();
        await bearerCases();
        await refreshCases();
        await sessionCases();
        await guestCases();
        await failureCap();
        await wsCases();
        await expiryCases();
    } catch (e) {
        check("CRASH", false, String(e));
    }
    const logs = beTestLogs().join("\n");
    check("no key in the log", logs.indexOf("AAAAAAAA") < 0);
    return summarize();
}
