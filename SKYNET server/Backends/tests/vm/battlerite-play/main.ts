// What a player sees and does after login: the account name that follows the SKYNET user, chests (starter chests, the
// reward table, idempotency, caps) and public lobbies (ownership, caps, expiry, abuse). Synthetic data only.
import { crypto, json, store } from "../../../framework/backend";
import { handle } from "../../../battlerite/main";
import { purgeAccount } from "../../../battlerite/modules/accounts";
import { defaultConfig, setConfigOverride } from "../../../battlerite/modules/config";
import type { Config } from "../../../battlerite/modules/types";
import { setIdentityResolver } from "../../../battlerite/modules/identity";
import { bearer, expectError, expectUnauthorized, login, parsed, send, useEntry } from "../lib/battlerite";
import { check, eq, must, summarize } from "../lib/check";
import { requestErrors, responseErrors } from "../lib/schema";

const APP = 504370;
const KEY = crypto.randomBytes(32);

// Runtime-built ids (above 2^53).
const ID_1 = ["76561198", "000000201"].join("");
const ID_2 = ["76561198", "000000202"].join("");
const ID_3 = ["76561198", "000000203"].join("");
const ID_4 = ["76561198", "000000204"].join("");

let serial = 0;
function fresh(steamId: string): string {
    const now = Math.floor(Date.now() / 1000);
    serial = (serial + 1) % 500;
    return beTestMakeTicket(steamId, APP, KEY, now - serial, now + 3600);
}

// The default configuration with some fields replaced (for setConfigOverride).
function configWith(changes: Record<string, unknown>): Config {
    const copy: any = json.parse(json.stringify(defaultConfig()));
    for (const key of Object.keys(changes)) {
        copy[key] = changes[key];
    }
    return copy;
}

function ip(address: string): string[][] {
    return [["X-Test-Ip", address]];
}

function resetRate(): void {
    store.delete("meta", "guestRate");
    store.delete("meta", "fails");
}

async function post(path: string, token: string, doc: unknown): Promise<any> {
    const d = await send("POST", path, bearer(token), JSON.stringify(doc));
    eq(`POST ${path} status`, d.status, 200);
    return parsed(d);
}

async function account(token: string): Promise<any> {
    const d = await send("GET", "/account/v1", bearer(token));
    eq("GET /account/v1 status", d.status, 200);
    return parsed(d);
}

function amountIn(view: any, type: number): number {
    for (const s of view.inventory.stackables) {
        if (s.type === type) {
            return s.amount;
        }
    }
    return 0;
}

// The name follows the SKYNET user until the player picks one in the game.
async function names(): Promise<void> {
    setIdentityResolver(null);
    beTestTicketSetup(APP, KEY);
    store.delete("meta", "fails");
    beTestSetPersona(ID_1, "Skynet Pilot");
    const a = await login([], false, fresh(ID_1));
    eq("the account shows the SKYNET user name", (await account(a.sessionId)).profile.name, "Skynet Pilot");
    eq("the name is stored as coming from SKYNET", must(store.get("accounts", String(a.userId))).nameSource, "skynet");
    eq("the userId stays the module id", a.userId, 1000);

    // the same Steam id is always the same account; a SKYNET rename follows at the next login
    beTestSetPersona(ID_1, "Pilot Two");
    const again = await login([], false, fresh(ID_1));
    eq("same Steam id, same account", again.userId, a.userId);
    eq("a SKYNET rename follows", (await account(again.sessionId)).profile.name, "Pilot Two");
    eq(
        "the old name is available again",
        parsed(await send("POST", "/account/name/available/v1", bearer(again.sessionId), '{"name":"Skynet Pilot"}'))
            .result,
        0
    );

    // a second SKYNET user with the same name gets a suffix, never the same name
    beTestSetPersona(ID_2, "Pilot Two");
    const b = await login([], false, fresh(ID_2));
    const second = (await account(b.sessionId)).profile.name;
    check("a taken name gets the user id as suffix", second === "Pilot Two_" + String(b.userId), second);

    // a name chosen in the game is never replaced
    const change = { modId: "m1", newName: "Chosen Name", expectedTokens: 0, nameChangeType: "Normal" };
    eq("the player picks a name", (await post("/account/name/change/v1", again.sessionId, change)).result, 1);
    eq("the name is marked as chosen", must(store.get("accounts", String(a.userId))).nameSource, "user");
    beTestSetPersona(ID_1, "Pilot Three");
    const third = await login([], false, fresh(ID_1));
    eq("a chosen name stays", (await account(third.sessionId)).profile.name, "Chosen Name");

    // names are cleaned to the game's alphabet and length
    beTestSetPersona(ID_3, "Zoë<b>" + "x".repeat(40));
    const c = await login([], false, fresh(ID_3));
    const cleaned = (await account(c.sessionId)).profile.name;
    check(
        "a long name with symbols is cleaned",
        /^[A-Za-z0-9 ._-]{3,20}$/.test(cleaned) && cleaned.length <= 20,
        cleaned
    );
    check("unknown characters become underscores", cleaned.startsWith("Zo__b_"), cleaned);
    // reserved default names and too short names
    beTestSetPersona(ID_4, "Player77");
    const d = await login([], false, fresh(ID_4));
    const reserved = (await account(d.sessionId)).profile.name;
    check("a reserved default name gets a suffix", reserved === "Player77_" + String(d.userId), reserved);
    beTestSetPersona(ID_4, "ab");
    await login([], false, fresh(ID_4));
    eq("a too short name keeps the earlier one", (await account(d.sessionId)).profile.name, reserved);
    // an unknown user keeps the default name
    const ID_5 = ["76561198", "000000205"].join("");
    const e = await login([], false, fresh(ID_5));
    eq("no SKYNET user, default name", (await account(e.sessionId)).profile.name, "Player" + String(e.userId));
    // a user name must not be able to take another account's chosen name
    beTestSetPersona(ID_5, "Chosen Name");
    await login([], false, fresh(ID_5));
    const taken = (await account(e.sessionId)).profile.name;
    check("another account's chosen name is not taken", taken !== "Chosen Name", taken);
    // a suffixed name that is already owned is not taken over, and long ids keep the name within 20 characters
    const ID_6 = ["76561198", "000000206"].join("");
    const ID_7 = ["76561198", "000000207"].join("");
    beTestSetPersona(ID_6, "Shared Name");
    const f = await login([], false, fresh(ID_6));
    const fName = (await account(f.sessionId)).profile.name;
    beTestSetPersona(ID_7, "Shared Name");
    const g = await login([], false, fresh(ID_7));
    const gName = (await account(g.sessionId)).profile.name;
    check("the second user gets the suffixed name", gName === "Shared Name_" + String(g.userId), gName);
    // a third account that already owns exactly that suffixed name through the game keeps it: the new one is not given it
    store.put("names", gName.toLowerCase(), { userId: f.userId });
    const ID_8 = ["76561198", "000000208"].join("");
    beTestSetPersona(ID_8, "Shared Name");
    const counters = must(store.get("meta", "counters"));
    counters.nextUserId = 12345678;
    store.put("meta", "counters", counters);
    const h = await login([], false, fresh(ID_8));
    const hName = (await account(h.sessionId)).profile.name;
    check(
        "a long id keeps the name within 20 characters",
        hName.length <= 20 && /^[A-Za-z0-9 ._-]{3,20}$/.test(hName),
        hName
    );
    check("and the name is not one that is owned", store.get("names", hName.toLowerCase()).userId === h.userId, hName);
    check("the owner of a name row is never replaced", store.get("names", gName.toLowerCase()).userId === f.userId);
    void fName;
    // without the ticket opt-in the host gives no names
    beTestTicketSetup(APP, null);
}

async function chests(): Promise<void> {
    setIdentityResolver((req) => "guest:" + (req.header("X-Test-Ip") ?? "127.0.0.1"));
    resetRate();
    const a = await login(ip("10.2.0.1"));
    const view = await account(a.sessionId);
    eq("a new account has the starter chests", amountIn(view, 400002), 3);
    const before = amountIn(view, 100);
    const version = view.inventory.version;
    const opened = await post("/account/lootbox/open", a.sessionId, { modId: "c1", stackableId: 400002 });
    eq("the chest opens", opened.success, true);
    eq("the answer conforms to the schema", responseErrors("POST", "/account/lootbox/open", opened), []);
    eq(
        "the request conforms to the schema",
        requestErrors("POST", "/account/lootbox/open", { modId: "c1", stackableId: 400002 }),
        []
    );
    eq("the chest is a -1 delta", opened.stackableModifications[0], { type: 400002, amount: -1 });
    eq("one reward is shown", opened.itemsReceived.length, 1);
    check(
        "the shown reward is a currency drop",
        opened.itemsReceived[0].type >= 901 && opened.itemsReceived[0].type <= 904
    );
    eq("the reward pays coins", opened.stackableModifications[1].type, 100);
    eq("the shown amount is paid", opened.stackableModifications[1].amount, opened.itemsReceived[0].amount);
    eq("the inventory version moved by one", opened.newInventoryVersion, version + 1);
    const after = await account(a.sessionId);
    eq("two chests are left", amountIn(after, 400002), 2);
    eq("the coins arrived", amountIn(after, 100), before + opened.itemsReceived[0].amount);
    eq("the stored version matches", after.inventory.version, version + 1);
    // idempotent: the same request id changes nothing
    const repeat = await post("/account/lootbox/open", a.sessionId, { modId: "c1", stackableId: 400002 });
    eq("a repeated request id is refused", repeat.success, false);
    eq("nothing changed", amountIn(await account(a.sessionId), 400002), 2);
    // starter chests are granted once, also after they were spent
    await post("/account/lootbox/open", a.sessionId, { modId: "c2", stackableId: 400002 });
    await post("/account/lootbox/open", a.sessionId, { modId: "c3", stackableId: 400002 });
    eq("all chests spent", amountIn(await account(a.sessionId), 400002), 0);
    const empty = await post("/account/lootbox/open", a.sessionId, { modId: "c4", stackableId: 400002 });
    eq("no chest left, no opening", empty.success, false);
    eq("an account read does not grant them again", amountIn(await account(a.sessionId), 400002), 0);
    const relog = await login(ip("10.2.0.1"));
    eq("a new login does not grant them again", amountIn(await account(relog.sessionId), 400002), 0);
    // an inventory that predates the starter version gets them once
    const old = must(store.get("inventory", String(a.userId)));
    old.starter = undefined;
    store.put("inventory", String(a.userId), old);
    eq("an older inventory is granted", amountIn(await account(a.sessionId), 400002), 3);
    eq("and only once", amountIn(await account(a.sessionId), 400002), 3);
    // not a chest: system and non-box ids never open
    eq(
        "a system stackable does not open",
        (await post("/account/lootbox/open", a.sessionId, { modId: "s1", stackableId: 203 })).success,
        false
    );
    expectError(
        "a missing request id",
        await send("POST", "/account/lootbox/open", bearer(a.sessionId), '{"stackableId":400002}'),
        400
    );
    expectUnauthorized(
        "no bearer",
        await send("POST", "/account/lootbox/open", [], '{"modId":"x","stackableId":400002}')
    );
    // another account cannot spend this account's chests
    const b = await login(ip("10.2.0.2"));
    eq("each account has its own chests", amountIn(await account(b.sessionId), 400002), 3);
    await post("/account/lootbox/open", b.sessionId, { modId: "c1", stackableId: 400002 });
    eq("the first account's chests are untouched", amountIn(await account(a.sessionId), 400002), 3);
}

async function rewardTable(): Promise<void> {
    resetRate();
    const a = await login(ip("10.2.1.1"));
    const give = (type: number, amount: number): void => {
        const inv = must(store.get("inventory", String(a.userId)));
        inv.stackables = [{ type: type, amount: amount }];
        store.put("inventory", String(a.userId), inv);
    };
    // an empty table pays nothing and still consumes the chest
    setConfigOverride(configWith({ chestRewards: [] }));
    give(400002, 2);
    const none = await post("/account/lootbox/open", a.sessionId, { modId: "r1", stackableId: 400002 });
    eq("an empty table: success", none.success, true);
    eq("an empty table: nothing shown", none.itemsReceived, []);
    eq("an empty table: only the chest delta", none.stackableModifications, [{ type: 400002, amount: -1 }]);
    // a table with one row pays that row; the payout cap refuses before consuming
    setConfigOverride(configWith({ chestRewards: [{ type: 902, amount: 250, weight: 1, currency: 100 }] }));
    const paid = await post("/account/lootbox/open", a.sessionId, { modId: "r2", stackableId: 400002 });
    eq("one row: shown", paid.itemsReceived, [{ type: 902, amount: 250 }]);
    eq("one row: paid on the currency", paid.stackableModifications[1], { type: 100, amount: 250 });
    const inv = must(store.get("inventory", String(a.userId)));
    inv.stackables = [
        { type: 400002, amount: 2 },
        { type: 100, amount: 999900 }
    ];
    store.put("inventory", String(a.userId), inv);
    const capped = await post("/account/lootbox/open", a.sessionId, { modId: "r3", stackableId: 400002 });
    eq("a payout past the stack cap is refused", capped.success, false);
    eq("the chest was not consumed", amountIn(await account(a.sessionId), 400002), 2);
    setConfigOverride(configWith({ chestRewards: [{ type: 901, amount: 10, weight: 1, currency: 100 }] }));
    const retry = await post("/account/lootbox/open", a.sessionId, { modId: "r3", stackableId: 400002 });
    eq("the refused request id was not spent", retry.success, true);
    // an item row: first copy is granted, the next one pays dust as a duplicate
    setConfigOverride(configWith({ chestRewards: [{ type: 600005, amount: 1, weight: 1, currency: 0 }] }));
    give(400002, 3);
    const first = await post("/account/lootbox/open", a.sessionId, { modId: "r4", stackableId: 400002 });
    eq("an item is granted", first.stackableModifications[1], { type: 600005, amount: 1 });
    eq("no duplicate the first time", first.duplicates, []);
    const second = await post("/account/lootbox/open", a.sessionId, { modId: "r5", stackableId: 400002 });
    eq("a second copy is a duplicate", second.duplicates, [{ stackableId: 600005, dustGain: 50 }]);
    eq("the duplicate pays dust", second.stackableModifications[1], { type: 101, amount: 50 });
    eq("the item count did not grow", amountIn(await account(a.sessionId), 600005), 1);
    // the duplicate dust respects the stack cap too: nothing is consumed and the request id is not spent
    const full = must(store.get("inventory", String(a.userId)));
    full.stackables = [
        { type: 400002, amount: 2 },
        { type: 600005, amount: 1 },
        { type: 101, amount: 999980 }
    ];
    store.put("inventory", String(a.userId), full);
    const dustCapped = await post("/account/lootbox/open", a.sessionId, { modId: "d1", stackableId: 400002 });
    eq("a duplicate whose dust would pass the cap is refused", dustCapped.success, false);
    eq("the chest is kept", amountIn(await account(a.sessionId), 400002), 2);
    eq("the dust is unchanged", amountIn(await account(a.sessionId), 101), 999980);
    // the weights are respected: a heavy row wins nearly always, a zero-width table never indexes out of range
    setConfigOverride(
        configWith({
            chestRewards: [
                { type: 901, amount: 1, weight: 1000, currency: 100 },
                { type: 904, amount: 2, weight: 1, currency: 100 }
            ]
        })
    );
    give(400002, 40);
    let heavy = 0;
    for (let i = 0; i < 40; i++) {
        const r = await post("/account/lootbox/open", a.sessionId, { modId: "w" + String(i), stackableId: 400002 });
        if (r.itemsReceived[0].type === 901) {
            heavy++;
        }
    }
    check("weights decide the draw", heavy >= 35, String(heavy));
    setConfigOverride(null);
}

function lobby(id: string, extra: any = {}): any {
    return {
        lobbyData: {
            version: 1,
            id: id,
            settings: {
                name: "Test room",
                gameType: 1,
                teamSize: 2,
                teamCount: 2,
                map: 7,
                region: "synthetic_a",
                roundTime: 90,
                winScore: 3,
                cooldownModifier: 1
            },
            session: { teamOneScore: 0, teamTwoScore: 0 },
            players: [{ userId: 1000, team: 1, slot: 0, isBot: false }],
            observers: [],
            isInMatch: false,
            ...extra
        }
    };
}

async function lobbies(): Promise<void> {
    resetRate();
    const a = await login(ip("10.2.2.1"));
    const b = await login(ip("10.2.2.2"));
    const c = await login(ip("10.2.2.3"));
    const list = async (token: string): Promise<any[]> => {
        const d = await send("GET", "/match-lobby/public/get-all/v1", bearer(token));
        eq("get-all status", d.status, 200);
        const body = parsed(d);
        eq("get-all conforms", responseErrors("GET", "/match-lobby/public/get-all/v1", body), []);
        return body.lobbies;
    };
    eq("no lobby at first", (await list(a.sessionId)).length, 0);
    const doc = lobby("PrivateLobby_aaa");
    eq("the update request conforms", requestErrors("POST", "/match-lobby/public/update/v1", doc), []);
    const upd = await post("/match-lobby/public/update/v1", a.sessionId, doc);
    eq("update answers success", upd, { success: true });
    eq("the update answer conforms", responseErrors("POST", "/match-lobby/public/update/v1", upd), []);
    const seen = await list(b.sessionId);
    eq("another player sees the lobby", seen.length, 1);
    eq("the id is kept", seen[0].id, "PrivateLobby_aaa");
    eq(
        "the settings are kept",
        [seen[0].settings.name, seen[0].settings.map, seen[0].settings.winScore],
        ["Test room", 7, 3]
    );
    eq("the players are kept", seen[0].players.length, 1);
    const got = parsed(
        await send("GET", "/match-lobby/public/get/v1", bearer(b.sessionId), "", "lobbyId=PrivateLobby_aaa")
    );
    eq("get answers the lobby", [got.success, got.lobby.id], [true, "PrivateLobby_aaa"]);
    eq("get conforms", responseErrors("GET", "/match-lobby/public/get/v1", got), []);
    const none = parsed(await send("GET", "/match-lobby/public/get/v1", bearer(b.sessionId), "", "lobbyId=Nope"));
    eq("get of an unknown lobby", none, { success: false });

    // ownership
    expectError(
        "another player cannot update it",
        await send("POST", "/match-lobby/public/update/v1", bearer(b.sessionId), JSON.stringify(doc)),
        403
    );
    expectError(
        "another player cannot ping it",
        await send("PUT", "/match-lobby/public/ping/v1", bearer(b.sessionId), "", "lobbyId=PrivateLobby_aaa"),
        403
    );
    expectError(
        "another player cannot remove it",
        await send("DELETE", "/match-lobby/public/remove/v1", bearer(b.sessionId), "", "lobbyId=PrivateLobby_aaa"),
        403
    );
    eq("the lobby is still there", (await list(c.sessionId)).length, 1);
    const ping = parsed(
        await send("PUT", "/match-lobby/public/ping/v1", bearer(a.sessionId), "", "lobbyId=PrivateLobby_aaa")
    );
    eq("the owner pings", ping, { success: true });
    const lost = await send("PUT", "/match-lobby/public/ping/v1", bearer(a.sessionId), "", "lobbyId=PrivateLobby_zzz");
    eq("ping of an unknown lobby is 404", lost.status, 404);
    eq("with code 1 (send it again)", parsed(lost).code, 1);

    // versions: an older update changes nothing, a newer one replaces
    const newer = lobby("PrivateLobby_aaa", {
        version: 5,
        players: [
            { userId: 1000, team: 1, slot: 0 },
            { userId: "1001", team: 2, slot: 0 }
        ]
    });
    await post("/match-lobby/public/update/v1", a.sessionId, newer);
    eq("a newer version replaces", (await list(c.sessionId))[0].players.length, 2);
    eq("a string user id is read as a number", (await list(c.sessionId))[0].players[1].userId, 1001);
    await post("/match-lobby/public/update/v1", a.sessionId, lobby("PrivateLobby_aaa", { version: 2 }));
    eq("an older version changes nothing", (await list(c.sessionId))[0].players.length, 2);

    // one lobby per account: a new id replaces the old one
    await post("/match-lobby/public/update/v1", a.sessionId, lobby("PrivateLobby_bbb"));
    const ids = (await list(c.sessionId)).map((l) => l.id);
    eq("the old lobby of the account is gone", ids, ["PrivateLobby_bbb"]);

    // remove is idempotent and only for the owner
    eq(
        "remove",
        parsed(
            await send("DELETE", "/match-lobby/public/remove/v1", bearer(a.sessionId), "", "lobbyId=PrivateLobby_bbb")
        ),
        {}
    );
    eq(
        "remove again",
        (await send("DELETE", "/match-lobby/public/remove/v1", bearer(a.sessionId), "", "lobbyId=PrivateLobby_bbb"))
            .status,
        200
    );
    eq("the list is empty", (await list(c.sessionId)).length, 0);
    check(
        "no row is left behind",
        store.list("lobbies", "", 10).length === 0 && store.list("lobbyOf", "", 10).length === 0
    );

    // abuse: bad ids and bodies, bounded lists, text cleaning
    for (const bad of ["", "a b", "x".repeat(129), "../x", "a/b", "<script>"]) {
        expectError(
            "lobby id " + JSON.stringify(bad.substring(0, 12)),
            await send("POST", "/match-lobby/public/update/v1", bearer(a.sessionId), JSON.stringify(lobby(bad))),
            400
        );
    }
    expectError(
        "not an object",
        await send("POST", "/match-lobby/public/update/v1", bearer(a.sessionId), '{"lobbyData":5}'),
        400
    );
    expectError("no body", await send("POST", "/match-lobby/public/update/v1", bearer(a.sessionId), ""), 400);
    expectError("no lobby id on ping", await send("PUT", "/match-lobby/public/ping/v1", bearer(a.sessionId), ""), 400);
    expectUnauthorized("list without a bearer", await send("GET", "/match-lobby/public/get-all/v1", []));
    expectUnauthorized(
        "update without a bearer",
        await send("POST", "/match-lobby/public/update/v1", [], JSON.stringify(doc))
    );
    const many: any[] = [];
    for (let i = 0; i < 40; i++) {
        many.push({ userId: 2000 + i, team: 1, slot: i });
    }
    many.push({ userId: -5, team: 1, slot: 0 });
    many.push({ userId: "x", team: 1, slot: 0 });
    await post(
        "/match-lobby/public/update/v1",
        a.sessionId,
        lobby("PrivateLobby_ccc", {
            players: many,
            observers: many,
            settings: {
                name: "bad\u0001name" + "y".repeat(200),
                region: "r".repeat(200),
                map: "x",
                roundTime: -1,
                cooldownModifier: 99,
                extra: "ignored"
            }
        })
    );
    const big = (await list(c.sessionId))[0];
    eq("players are capped", big.players.length, 16);
    eq("observers are capped", big.observers.length, 16);
    check(
        "the name is cleaned and cut",
        big.settings.name.length <= 64 && big.settings.name.indexOf("\u0001") < 0,
        big.settings.name
    );
    eq("a bad number falls back", [big.settings.map, big.settings.roundTime, big.settings.cooldownModifier], [0, 0, 1]);
    check("unknown fields are not stored", big.settings.extra === undefined);

    // the table is capped, and an expired lobby disappears
    setConfigOverride(configWith({ maxLobbies: 1 }));
    await post("/match-lobby/public/update/v1", a.sessionId, lobby("PrivateLobby_ddd"));
    expectError(
        "a second owner over the cap",
        await send(
            "POST",
            "/match-lobby/public/update/v1",
            bearer(b.sessionId),
            JSON.stringify(lobby("PrivateLobby_eee"))
        ),
        503
    );
    await post("/match-lobby/public/update/v1", a.sessionId, lobby("PrivateLobby_ddd", { version: 9 }));
    eq("the owner may still update at the cap", (await list(c.sessionId)).length, 1);
    await send("DELETE", "/match-lobby/public/remove/v1", bearer(a.sessionId), "", "lobbyId=PrivateLobby_ddd");
    setConfigOverride(configWith({ lobbySeconds: 0 }));
    await post("/match-lobby/public/update/v1", b.sessionId, lobby("PrivateLobby_fff"));
    eq("an expired lobby is not listed", (await list(c.sessionId)).length, 0);
    eq("and its rows are removed", store.list("lobbies", "", 10).length, 0);
    const gone = await send("PUT", "/match-lobby/public/ping/v1", bearer(b.sessionId), "", "lobbyId=PrivateLobby_fff");
    eq("ping of an expired lobby", gone.status, 404);
    eq(
        "an expired lobby can be taken over by another account",
        (
            await send(
                "POST",
                "/match-lobby/public/update/v1",
                bearer(c.sessionId),
                JSON.stringify(lobby("PrivateLobby_fff"))
            )
        ).status,
        200
    );
    setConfigOverride(null);

    // deleting an account removes its lobby
    await post("/match-lobby/public/update/v1", a.sessionId, lobby("PrivateLobby_ggg"));
    purgeAccount(a.userId);
    check(
        "an account purge removes its lobby",
        store.get("lobbies", "PrivateLobby_ggg") == null && store.get("lobbyOf", String(a.userId)) == null
    );
}

export async function run(): Promise<string> {
    useEntry(handle);
    try {
        await names();
        await chests();
        await rewardTable();
        await lobbies();
    } catch (e) {
        check("CRASH", false, String(e));
    } finally {
        setConfigOverride(null);
    }
    return summarize();
}
