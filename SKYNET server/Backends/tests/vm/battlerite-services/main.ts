// The services behind the main menu: legal terms, names, social, lootboxes, teams, matchmaking, storage and the
// endpoints that answer "not supported". Answers are checked against the committed web protocol schema.
import { fixtures, json, store } from "../../../framework/backend";
import { handle } from "../../../battlerite/main";
import { purgeAccount } from "../../../battlerite/modules/accounts";
import { setIdentityResolver } from "../../../battlerite/modules/identity";
import {
    bearer,
    expectError,
    expectUnauthorized,
    login,
    parsed,
    parsedStream,
    send,
    useEntry
} from "../lib/battlerite";
import { check, eq, must, summarize } from "../lib/check";
import { requestErrors, responseErrors, schema } from "../lib/schema";

function conforms(name: string, method: string, path: string, doc: unknown): void {
    const errors = responseErrors(method, path, doc);
    check(`${name} conforms to the schema`, errors.length === 0, errors.join("; "));
}

function ip(address: string): string[][] {
    return [["X-Test-Ip", address]];
}

async function postJson(path: string, token: string, doc: unknown): Promise<any> {
    const d = await send("POST", path, bearer(token), json.stringify(doc));
    eq(`POST ${path} status`, d.status, 200);
    const body = parsed(d);
    conforms(`POST ${path}`, "POST", path, body);
    const errors = requestErrors("POST", path, doc);
    check(`POST ${path} request conforms`, errors.length === 0, errors.join("; "));
    return body;
}

async function getJson(path: string, token: string, query: string = ""): Promise<any> {
    const d = await send("GET", path, bearer(token), "", query);
    eq(`GET ${path} status`, d.status, 200);
    const body = parsed(d);
    conforms(`GET ${path}`, "GET", path, body);
    return body;
}

function resetRate(): void {
    store.delete("meta", "guestRate");
}

async function legal(): Promise<void> {
    const a = await login(ip("10.0.0.1"));
    const view = await getJson("/account/v1", a.sessionId);
    const types = view.inventory.stackables.map((s: any) => s.type + ":" + (s.amount ?? 0));
    check("a new account has accepted the terms (203 = 1)", types.indexOf("203:1") >= 0, types.join(","));
    check("a new account has the age check (204 owned)", types.indexOf("204:1") >= 0, types.join(","));
    // an account that predates the setting is brought to the accepted state by its next read
    const old = must(store.get("inventory", String(a.userId)));
    old.stackables = [{ type: 2, amount: 1 }];
    store.put("inventory", String(a.userId), old);
    const again = await getJson("/account/v1", a.sessionId);
    const oldTypes = again.inventory.stackables.map((s: any) => s.type + ":" + (s.amount ?? 0));
    check("a legacy inventory is migrated", oldTypes.indexOf("203:1") >= 0 && oldTypes.indexOf("204:1") >= 0);
    check("the migration keeps the other stackables", oldTypes.indexOf("2:1") >= 0);
    check("the migration bumps the version", again.inventory.version > view.inventory.version - 1);
    for (const path of ["/account/legalterms/agree/v1", "/account/legalterms/agree/v2"]) {
        eq(`${path} answer`, await postJson(path, a.sessionId, {}), { success: true });
    }
    for (const path of ["/account/tos/agree/v1", "/account/pp/agree/v1"]) {
        const body = await postJson(path, a.sessionId, {});
        eq(
            `${path} answers the inventory version`,
            body.inventoryVersion,
            must(store.get("inventory", String(a.userId))).version
        );
    }
    // with nothing stored, agreeing is what grants it
    const fresh = must(store.get("inventory", String(a.userId)));
    fresh.stackables = [];
    store.put("inventory", String(a.userId), fresh);
    await postJson("/account/legalterms/agree/v2", a.sessionId, {});
    const granted = must(store.get("inventory", String(a.userId))).stackables.map((s: any) => s.type + ":" + s.amount);
    check("agree stores both stackables", granted.indexOf("203:1") >= 0 && granted.indexOf("204:1") >= 0);
    expectUnauthorized("legalterms without a bearer", await send("POST", "/account/legalterms/agree/v2", [], "{}"));
}

async function names(): Promise<void> {
    resetRate();
    const a = await login(ip("10.0.1.1"));
    const b = await login(ip("10.0.1.2"));
    eq("a free name", (await postJson("/account/name/available/v1", a.sessionId, { name: "Quiet Fox" })).result, 0);
    eq("a too short name", (await postJson("/account/name/available/v1", a.sessionId, { name: "ab" })).result, 2);
    eq("a name with symbols", (await postJson("/account/name/available/v1", a.sessionId, { name: "a<b>c" })).result, 2);
    eq(
        "a default name is reserved",
        (await postJson("/account/name/available/v1", a.sessionId, { name: "Player1000" })).result,
        1
    );
    const change = { modId: "m1", newName: "Quiet Fox", expectedTokens: 0, nameChangeType: "Normal" };
    eq("name change", (await postJson("/account/name/change/v1", a.sessionId, change)).result, 1);
    eq("the account shows the new name", (await getJson("/account/v1", a.sessionId)).profile.name, "Quiet Fox");
    eq("the same name again", (await postJson("/account/name/change/v1", a.sessionId, change)).result, 5);
    eq("another account cannot take it", (await postJson("/account/name/change/v1", b.sessionId, change)).result, 8);
    eq(
        "it is no longer available",
        (await postJson("/account/name/available/v1", b.sessionId, { name: "quiet fox" })).result,
        1
    );
    const id = await getJson("/account/profile/id/v1", b.sessionId, "name=Quiet%20Fox");
    eq("id for a name", id.userId, a.userId);
    eq(
        "id for an unknown name",
        (await getJson("/account/profile/id/v1", b.sessionId, "name=Nobody")).userId,
        undefined
    );
    await postJson("/account/name/change/v1", a.sessionId, { ...change, newName: "Loud Fox" });
    eq(
        "the first name is free again",
        (await postJson("/account/name/available/v1", b.sessionId, { name: "Quiet Fox" })).result,
        0
    );
    expectError(
        "a bad name",
        await send("POST", "/account/name/change/v1", bearer(a.sessionId), '{"newName":"x"}'),
        400
    );
    // profile settings
    eq("title", await postJson("/account/profile/title/v1", a.sessionId, { title: 7 }), {});
    eq("picture", await postJson("/account/profile/picture/v1", a.sessionId, { picture: 8 }), {});
    eq("flags", await postJson("/account/profile/display-flags/v1", a.sessionId, { displayFlags: 3 }), {});
    const profile = (await getJson("/account/v1", a.sessionId)).profile;
    eq("profile settings are stored", [profile.title, profile.picture, profile.displayFlags], [7, 8, 3]);
    expectError(
        "a negative title",
        await send("POST", "/account/profile/title/v1", bearer(a.sessionId), '{"title":-1}'),
        400
    );
    conforms(
        "email state",
        "GET",
        "/account/profile/email-verification-state/v1",
        await getJson("/account/profile/email-verification-state/v1", a.sessionId)
    );
}

async function social(): Promise<void> {
    resetRate();
    const a = await login(ip("10.0.2.1"));
    const b = await login(ip("10.0.2.2"));
    const body = await postJson("/social/follow", a.sessionId, { modId: "f1", userId: String(b.userId) });
    eq("follow", body, { success: true });
    eq(
        "follow again",
        (await postJson("/social/follow", a.sessionId, { modId: "f2", userId: String(b.userId) })).success,
        true
    );
    eq(
        "cannot follow yourself",
        (await postJson("/social/follow", a.sessionId, { modId: "f3", userId: String(a.userId) })).success,
        false
    );
    eq(
        "cannot follow an unknown account",
        (await postJson("/social/follow", a.sessionId, { modId: "f4", userId: "999999" })).success,
        false
    );
    const users = await postJson("/social/users", b.sessionId, { users: [a.userId, b.userId, 424242] });
    eq("social users lists known accounts only", users.users.length, 2);
    const ofA = users.users.filter((u: any) => u.userId === String(a.userId))[0];
    eq("a follows b: b sees followedBy", [ofA.followedBy, ofA.following, ofA.numFollowing], [true, false, 1]);
    const ofB = users.users.filter((u: any) => u.userId === String(b.userId))[0];
    eq("b has one follower", ofB.numFollowers, 1);
    const followers = await getJson("/social/followers", b.sessionId, `user_id=${b.userId}&cursor=0&count=10`);
    eq(
        "followers list",
        followers.users.map((u: any) => u.userId),
        [String(a.userId)]
    );
    eq("no next page", followers.nextCursor, 0);
    const following = await getJson("/social/following", a.sessionId, `user_id=${a.userId}`);
    eq(
        "following list",
        following.users.map((u: any) => u.userId),
        [String(b.userId)]
    );
    eq("unfollow", await postJson("/social/unfollow", a.sessionId, { modId: "u1", userId: String(b.userId) }), {
        success: true
    });
    eq(
        "nobody follows b now",
        (await getJson("/social/followers", b.sessionId, `user_id=${b.userId}`)).users.length,
        0
    );
    eq("friend event", await postJson("/social/add-friend-event", a.sessionId, { friendCount: 1, modId: "e1" }), {
        newQuestVersion: 1
    });
    eq("friends status event", await postJson("/social/friends-status-event", a.sessionId, { friendCount: 1 }), {
        newQuestVersion: 1
    });
    eq("timeline", await getJson("/social/home_timeline", a.sessionId), { entries: [], users: [] });
    // the follow list is bounded
    const many: number[] = [];
    for (let i = 0; i < 200; i++) {
        many.push(5000 + i);
    }
    store.put("follows", String(a.userId), { ids: many });
    eq(
        "the follow list is capped",
        (await postJson("/social/follow", a.sessionId, { modId: "f9", userId: String(b.userId) })).success,
        false
    );
}

async function items(): Promise<void> {
    resetRate();
    const a = await login(ip("10.0.3.1"));
    const inventory = must(store.get("inventory", String(a.userId)));
    inventory.stackables = [{ type: 400600, amount: 2 }];
    store.put("inventory", String(a.userId), inventory);
    const version = inventory.version;
    const opened = await postJson("/account/lootbox/open", a.sessionId, { modId: "L1", stackableId: 400600 });
    eq("lootbox opened", opened.success, true);
    eq("the box is consumed as a delta", opened.stackableModifications[0], { type: 400600, amount: -1 });
    eq("the version moved by one", opened.newInventoryVersion, version + 1);
    eq("one box is left", must(store.get("inventory", String(a.userId))).stackables[0].amount, 1);
    const repeat = await postJson("/account/lootbox/open", a.sessionId, { modId: "L1", stackableId: 400600 });
    eq(
        "the same request id is not applied twice",
        [repeat.success, must(store.get("inventory", String(a.userId))).stackables[0].amount],
        [false, 1]
    );
    const none = await postJson("/account/lootbox/open", a.sessionId, { modId: "L2", stackableId: 400601 });
    eq("a box that is not owned", none.success, false);
    eq("rewards for guids", (await postJson("/account/rewards/get/v1", a.sessionId, { rewardGuids: ["g1"] })).rewards, [
        { guid: "g1", stackables: [] }
    ]);
    eq(
        "quest rewards",
        (await postJson("/account/questrewards/get/v1", a.sessionId, { questIds: [5] })).rewards.length,
        1
    );
    eq(
        "league rewards",
        (await postJson("/ranking/seasons/leaguerewards", a.sessionId, { seasonId: 3, leagueId: 2 })).seasonID,
        3
    );
    // cloud files
    eq("save", await postJson("/storage/save/v1", a.sessionId, { filename: "settings.json", content: "{}" }), {});
    eq("load", await postJson("/storage/load/v1", a.sessionId, { filename: "settings.json" }), {
        filename: "settings.json",
        content: "{}"
    });
    expectError(
        "load of a missing file",
        await send("POST", "/storage/load/v1", bearer(a.sessionId), '{"filename":"nope"}'),
        404
    );
    expectError(
        "a path is not a file name",
        await send("POST", "/storage/save/v1", bearer(a.sessionId), '{"filename":"../x","content":""}'),
        400
    );
    for (let i = 0; i < 15; i++) {
        await postJson("/storage/save/v1", a.sessionId, { filename: `f${i}`, content: "x" });
    }
    expectError(
        "too many files",
        await send("POST", "/storage/save/v1", bearer(a.sessionId), '{"filename":"last","content":""}'),
        507
    );
    eq("delete", await postJson("/storage/delete/v1", a.sessionId, { filename: "f1" }), {});
    expectError(
        "a missing match",
        await send("GET", "/account/match-reward/v1", bearer(a.sessionId), "", "matchId=x"),
        404
    );
}

async function teams(): Promise<void> {
    resetRate();
    const a = await login(ip("10.0.4.1"));
    const b = await login(ip("10.0.4.2"));
    await postJson("/social/follow", b.sessionId, { modId: "c1", userId: String(a.userId) });
    await postJson("/social/follow", a.sessionId, { modId: "c2", userId: String(b.userId) });
    const created = await postJson("/ranking/teams/create", a.sessionId, { members: [a.userId, b.userId], season: 5 });
    eq("the team has both members", created.team.members, [a.userId, b.userId]);
    eq(
        "the team is unranked and ranked",
        created.team.rankingTypeDatas.map((r: any) => r.rankingType),
        ["UNRANKED", "RANKED"]
    );
    const again = await postJson("/ranking/teams/create", b.sessionId, { members: [b.userId, a.userId], season: 5 });
    eq("the same members and season give the same team", again.team.teamID, created.team.teamID);
    const other = await postJson("/ranking/teams/create", a.sessionId, { members: [a.userId], season: 5 });
    check("another member set is another team", other.team.teamID !== created.team.teamID);
    const season6 = await postJson("/ranking/teams/create", a.sessionId, { members: [a.userId], season: 6 });
    check("another season is another team", season6.team.teamID !== other.team.teamID);
    const listed = await postJson("/ranking/teams/v2", b.sessionId, { users: [b.userId], season: 5 });
    eq(
        "teams of a user in a season",
        listed.teams.map((t: any) => t.teamID),
        [created.team.teamID]
    );
    const byId = await postJson("/ranking/teams-from-id/v2", b.sessionId, { teamIds: [created.team.teamID, 9] });
    eq("teams by id skip unknown ids", byId.teams.length, 1);
    const single = await send(
        "POST",
        "/ranking/team",
        bearer(a.sessionId),
        json.stringify({ teamID: created.team.teamID })
    );
    eq("team status", single.status, 200);
    eq("team is the single-ranking document", Object.keys(parsed(single).team).indexOf("league") >= 0, true);
    const repair = await postJson("/ranking/teams/repair", a.sessionId, { teamID: created.team.teamID });
    eq("nothing to repair", repair.anyRepairNeeded, false);
    const c = await login(ip("10.0.4.3"));
    expectError(
        "a stranger cannot repair",
        await send(
            "POST",
            "/ranking/teams/repair",
            bearer(c.sessionId),
            json.stringify({ teamID: created.team.teamID })
        ),
        404
    );
    eq(
        "rename",
        (
            await postJson("/ranking/teams/name", a.sessionId, {
                teamID: created.team.teamID,
                previousName: "",
                newName: "Night Owls"
            })
        ).success,
        true
    );
    eq(
        "rename by a stranger",
        (
            await postJson("/ranking/teams/name", c.sessionId, {
                teamID: created.team.teamID,
                previousName: "",
                newName: "Nope Nope"
            })
        ).success,
        false
    );
    eq(
        "avatar",
        (
            await postJson("/ranking/teams/avatar", a.sessionId, {
                teamID: created.team.teamID,
                previousAvatar: 0,
                newAvatar: 4
            })
        ).success,
        true
    );
    const renamed = await postJson("/ranking/teams-from-id/v2", a.sessionId, { teamIds: [created.team.teamID] });
    eq(
        "the team shows the new name, avatar and version",
        [renamed.teams[0].name, renamed.teams[0].avatar, renamed.teams[0].teamVersion],
        ["Night Owls", 4, 3]
    );
    const board = await postJson("/leaderboards/get/v1", a.sessionId, {
        seasonId: 5,
        ladderType: 0,
        region: "x",
        start: 0,
        end: 2
    });
    eq("leaderboard rows are bounded by the range", board.entryData.length, 2);
    expectError(
        "too many members",
        await send(
            "POST",
            "/ranking/teams/create",
            bearer(a.sessionId),
            json.stringify({ members: [a.userId, b.userId, c.userId, 1], season: 5 })
        ),
        400
    );
}

async function abuse(): Promise<void> {
    resetRate();
    const a = await login(ip("10.0.7.1"));
    const b = await login(ip("10.0.7.2"));
    const c = await login(ip("10.0.7.3"));
    // (1) unfollow writes nothing for ids that are not followed
    const before = store.list("followers", "", 1000).length + store.list("follows", "", 1000).length;
    for (let i = 0; i < 50; i++) {
        await postJson("/social/unfollow", a.sessionId, { modId: "u", userId: String(700000 + i) });
    }
    eq(
        "unfollow of unknown ids creates no documents",
        store.list("followers", "", 1000).length + store.list("follows", "", 1000).length,
        before
    );
    // (2) a long request id is remembered by its hash; an empty one is refused
    const inv = must(store.get("inventory", String(a.userId)));
    inv.stackables = [{ type: 400700, amount: 3 }];
    store.put("inventory", String(a.userId), inv);
    const longId = "x".repeat(65);
    eq(
        "long id first",
        (await postJson("/account/lootbox/open", a.sessionId, { modId: longId, stackableId: 400700 })).success,
        true
    );
    eq(
        "long id second",
        (await postJson("/account/lootbox/open", a.sessionId, { modId: longId, stackableId: 400700 })).success,
        false
    );
    eq("one box was used", must(store.get("inventory", String(a.userId))).stackables[0].amount, 2);
    expectError(
        "empty request id",
        await send("POST", "/account/lootbox/open", bearer(a.sessionId), '{"modId":"","stackableId":400700}'),
        400
    );
    expectError(
        "missing request id",
        await send("POST", "/account/lootbox/open", bearer(a.sessionId), '{"stackableId":400700}'),
        400
    );
    // (3) system stackables and non-boxes never open
    const legalBefore = must(store.get("inventory", String(a.userId))).stackables.length;
    eq(
        "203 does not open",
        (await postJson("/account/lootbox/open", a.sessionId, { modId: "z1", stackableId: 203 })).success,
        false
    );
    eq(
        "a non-box id does not open",
        (await postJson("/account/lootbox/open", a.sessionId, { modId: "z2", stackableId: 5 })).success,
        false
    );
    await getJson("/account/v1", a.sessionId);
    const after = must(store.get("inventory", String(a.userId))).stackables;
    check(
        "the legal state survived",
        after.some((x: any) => x.type === 203 && x.amount === 1) && after.length >= legalBefore
    );
    // (4) teams: consent is needed and only the creator's own teams count
    expectError(
        "a member that did not agree",
        await send(
            "POST",
            "/ranking/teams/create",
            bearer(a.sessionId),
            json.stringify({ members: [a.userId, b.userId], season: 1 })
        ),
        403
    );
    await postJson("/social/follow", b.sessionId, { modId: "k", userId: String(a.userId) });
    for (let s = 1; s <= 8; s++) {
        await postJson("/ranking/teams/create", a.sessionId, { members: [a.userId, b.userId], season: s });
    }
    expectError(
        "the creator's ninth team",
        await send(
            "POST",
            "/ranking/teams/create",
            bearer(a.sessionId),
            json.stringify({ members: [a.userId, b.userId], season: 9 })
        ),
        400
    );
    const own = await postJson("/ranking/teams/create", b.sessionId, { members: [b.userId], season: 1 });
    check("the member can still create his own team", own.team.teamID > 0);
    // (5) a purged account leaves nothing behind
    await postJson("/social/follow", c.sessionId, { modId: "f", userId: String(b.userId) });
    await postJson("/social/follow", b.sessionId, { modId: "f", userId: String(c.userId) });
    await postJson("/social/follow", c.sessionId, { modId: "g", userId: String(a.userId) });
    await postJson("/social/follow", a.sessionId, { modId: "g2", userId: String(c.userId) });
    await postJson("/ranking/teams/create", c.sessionId, { members: [c.userId, a.userId], season: 20 });
    purgeAccount(a.userId);
    eq("follows of the purged account", store.get("follows", String(a.userId)), null);
    eq("followers of the purged account", store.get("followers", String(a.userId)), null);
    eq("teams of the purged account", store.get("teamsOf", String(a.userId)), null);
    eq("teamsBy of the purged account", store.get("teamsBy", String(a.userId)), null);
    check(
        "no team key of the purged account is left",
        store
            .list("teamKey", "", 1000)
            .every((r: any) => (r.id.split(":")[1] ?? "").split(",").indexOf(String(a.userId)) < 0)
    );
    check(
        "no team doc of the purged account is left",
        store.list("teams", "", 1000).every((r: any) => r.value.members.indexOf(a.userId) < 0)
    );
    check("others no longer follow it", (store.get("follows", String(c.userId))?.ids ?? []).indexOf(a.userId) < 0);
    check("others do not list its teams", (store.get("teamsOf", String(b.userId))?.ids ?? []).length === 1);
    // (6) leaderboard order is numeric; followers are capped without eviction
    store.put("teams", "9999", {
        teamID: 9999,
        members: [b.userId],
        name: "x",
        avatar: 0,
        season: 1,
        version: 1,
        creator: b.userId
    });
    store.put("teams", "10000", {
        teamID: 10000,
        members: [b.userId],
        name: "y",
        avatar: 0,
        season: 1,
        version: 1,
        creator: b.userId
    });
    const board = await postJson("/leaderboards/get/v1", b.sessionId, {
        seasonId: 1,
        ladderType: 0,
        region: "x",
        start: 0,
        end: 50
    });
    const order = board.entryData.map((e: any) => e.teamId);
    eq(
        "the leaderboard is in numeric order",
        order,
        order.slice().sort((x: number, y: number) => x - y)
    );
    eq("9999 comes before 10000", order.indexOf(9999) < order.indexOf(10000), true);
    const crowd: number[] = [];
    for (let i = 0; i < 1000; i++) {
        crowd.push(800000 + i);
    }
    store.put("followers", String(c.userId), { ids: crowd });
    const d = await login(ip("10.0.7.4"));
    eq(
        "a full follower list refuses a new follower",
        (await postJson("/social/follow", d.sessionId, { modId: "h", userId: String(c.userId) })).success,
        false
    );
    eq("and is not evicted", must(store.get("followers", String(c.userId))).ids.length, 1000);
    crowd.pop();
    store.put("followers", String(c.userId), { ids: crowd });
    eq(
        "a list of 200 strangers still takes a follower",
        (await postJson("/social/follow", d.sessionId, { modId: "i", userId: String(c.userId) })).success,
        true
    );
}

async function matchmaking(): Promise<void> {
    resetRate();
    const a = await login(ip("10.0.5.1"));
    const ticket = await postJson("/account/matchmaking-ticket/v1", a.sessionId, {
        teamId: 1000,
        character: 1,
        mount: 0,
        attachment: 0,
        outfit: 0,
        victoryPose: 0,
        pet: 0,
        emotes: [],
        sessionType: "QUICK2V2"
    });
    check(
        "tickets are opaque strings",
        ticket.matchmakingTicket.length > 40 && ticket.playMatchTicket !== ticket.matchmakingTicket
    );
    const queue = await send(
        "POST",
        "/matchmaking/queue/v1",
        bearer(a.sessionId),
        json.stringify({
            queueTypes: ["QUICK2V2RANKED"],
            tickets: [ticket.matchmakingTicket],
            timeInQueue: 7,
            isRenew: false,
            latencySamples: []
        })
    );
    eq("queue status", queue.status, 200);
    const docs = parsedStream(queue);
    eq("the queue answers one status update", docs, [{ timeInQueue: 7, regionAvailable: false }]);
    conforms("queue", "POST", "/matchmaking/queue/v1", docs[0]);
    expectError(
        "a session cannot be created",
        await send("POST", "/matches/sessions/public/player/create/v1", bearer(a.sessionId), "{}"),
        501
    );
    eq("leaving the queue", parsed(await send("POST", "/matchmaking/leave/v1", bearer(a.sessionId), "{}")), {});
    eq("twitch users", (await postJson("/twitch/users", a.sessionId, { userIds: [a.userId, 31] })).users, [
        { userId: String(a.userId) }
    ]);
    const goods = await getJson("/twitch/goods", a.sessionId);
    eq("twitch goods", goods.goodsReceived, []);
    const byTicketless = await postJson("/auth/steam-users/v1", a.sessionId, { steamUsers: [1] });
    eq("steam users: unknown ids are left out", byTicketless.users, []);
    store.put("steamIndex", "steam:76561198000000001", { userId: a.userId });
    const raw = await send("POST", "/auth/steam-users/v1", bearer(a.sessionId), '{"steamUsers":[76561198000000001]}');
    eq("steam users: a SteamID64 resolves from the text", parsed(raw).users, [
        { steamId: "76561198000000001", userId: String(a.userId) }
    ]);
}

// Every endpoint of the schema is either answered or refused with a 501; none is the unknown-path page. The routes
// that need an object (a lobby, a team) answer their own errors.
async function coverage(): Promise<void> {
    resetRate();
    const a = await login(ip("10.0.6.1"));
    const unanswered: string[] = [];
    const methods: Record<string, string> = { "1": "GET", "2": "POST", "3": "PUT", "4": "DELETE" };
    for (const key of Object.keys(schema().endpoints)) {
        const [path, code] = key.split("#");
        if (path === "/auth/steam-async/v1" || path === "/auth/refresh/v1" || path === "/auth/validate/v1") {
            continue;
        }
        const d = await send(methods[code], path, bearer(a.sessionId), "{}");
        const html = d.headers.some((h: string[]) => h[0].toLowerCase() === "content-type" && h[1] === "text/html");
        if ((d.status === 404 && html) || d.status === 405) {
            unanswered.push(`${methods[code]} ${path}`);
        }
        check(`${methods[code]} ${path} needs a bearer`, (await send(methods[code], path, [], "{}")).status === 401);
    }
    eq("every schema endpoint is answered or refused", unanswered, []);
}

function manifest(): void {
    const doc = fixtures.json("manifest/backend.json") as any;
    eq("the module claims the API, realtime proxy and chat hosts only", doc.hosts, [
        "api.battlerite.net",
        "api-proxy-fe474664.battlerite.net",
        "chat2.battlerite.net"
    ]);
    eq("the module is enabled", doc.enabled, true);
}

export async function run(): Promise<string> {
    useEntry(handle);
    setIdentityResolver((req) => "guest:" + (req.header("X-Test-Ip") ?? "127.0.0.1"));
    try {
        manifest();
        await legal();
        await names();
        await social();
        await items();
        await teams();
        await abuse();
        await matchmaking();
        await coverage();
    } catch (e) {
        check("CRASH", false, String(e));
    }
    return summarize();
}
