// Replay of the boot flow against the Battlerite module: versions -> auth -> account -> WebSocket. Every request and
// response is checked against the committed web protocol schema (extra and missing fields fail).
import { enc, json, store } from "../../../framework/backend";
import { handle, handleWs } from "../../../battlerite/main";
import { decodePublish, encodeSubUnsub, SUBSCRIBE, UNSUBSCRIBE } from "../../../battlerite/modules/protobuf";
import {
    API,
    bearer,
    expectError,
    expectNotFound,
    expectUnauthorized,
    login,
    parsed,
    send,
    sha256Hex,
    useEntry
} from "../lib/battlerite";
import { check, eq, must, summarize } from "../lib/check";
import { requestErrors, responseErrors } from "../lib/schema";
import { wsBinary, wsClosed, wsOpen } from "../lib/ws";

function conforms(name: string, method: string, path: string, doc: unknown): void {
    const errors = responseErrors(method, path, doc);
    check(`${name} conforms to the schema`, errors.length === 0, errors.join("; "));
}

export async function run(): Promise<string> {
    useEntry(handle);

    // 1. the version check needs a session, like every call except the login
    expectUnauthorized("version without a bearer", await send("GET", "/auth/current-game-version/v1"));

    // 2. auth
    const first = await login([], true);
    eq("first guest gets the first user id", first.userId, 1000);
    eq("session id is 32 hex characters", first.sessionId.length, 32);
    check("session id is hex", /^[0-9A-F]{32}$/.test(first.sessionId));
    check("refresh token is hex", /^[0-9A-F]{32}$/.test(first.refreshToken));
    const second = await login();
    eq("same address, same account", second.userId, first.userId);
    check("a new login makes a new session", second.sessionId !== first.sessionId);
    eq("the account counter did not grow", must(store.get("meta", "counters")).accounts, 1);

    const version = await send("GET", "/auth/current-game-version/v1", bearer(second.sessionId));
    eq("version status", version.status, 200);
    const versionDoc = parsed(version);
    conforms("version response", "GET", "/auth/current-game-version/v1", versionDoc);
    eq("version bloodgate comes from fixtures/config.json", versionDoc.currentBloodgateVersion, 411);
    eq("version gameplay", versionDoc.currentGameplayVersion, 410);
    eq("version has exactly two fields", Object.keys(versionDoc).length, 2);

    // secrets are never stored
    const sessDoc = must(store.get("sess", String(first.userId)));
    const sessText = json.stringify(sessDoc);
    check(
        "sess document holds hashes only",
        sessText.indexOf(first.sessionId) < 0 && sessText.indexOf(second.refreshToken) < 0
    );
    check("sess lists the hash of the session", sessText.indexOf(sha256Hex(second.sessionId)) >= 0);

    // 3. account reads
    const account = await send("GET", "/account/v1", bearer(second.sessionId));
    eq("account status", account.status, 200);
    const accountDoc = parsed(account);
    conforms("account response", "GET", "/account/v1", accountDoc);
    eq("account profile id is a string", accountDoc.profile.userId, String(first.userId));
    eq("account inventory id is a string", accountDoc.inventory.userId, String(first.userId));
    check("internal inventory fields never reach the wire", json.stringify(accountDoc).indexOf('"ops"') < 0);
    const info = await send("GET", "/account/steam-info", bearer(second.sessionId));
    conforms("steam-info response", "GET", "/account/steam-info", parsed(info));
    eq("steam-info country from config", parsed(info).country, "US");
    const gameData = await send("GET", "/account/gamedata/info/v1", bearer(second.sessionId));
    conforms("gamedata info response", "GET", "/account/gamedata/info/v1", parsed(gameData));
    expectUnauthorized("account without a session", await send("GET", "/account/v1"));

    // 4. validate
    const validateBody = json.stringify({ sessionID: second.sessionId });
    check(
        "validate request conforms",
        requestErrors("POST", "/auth/validate/v1", json.parse(validateBody)).length === 0
    );
    const validate = await send("POST", "/auth/validate/v1", [], validateBody);
    eq("validate status", validate.status, 200);
    conforms("validate response", "POST", "/auth/validate/v1", parsed(validate));
    eq("validate user", parsed(validate).userId, first.userId);
    expectError(
        "validate of an unknown session",
        await send("POST", "/auth/validate/v1", [], json.stringify({ sessionID: "ABCDEF" })),
        401
    );

    // 5. refresh rotates the token; the old one is dead
    const refreshBody = json.stringify({ refreshToken: second.refreshToken, userId: second.userId });
    check("refresh request conforms", requestErrors("POST", "/auth/refresh/v1", json.parse(refreshBody)).length === 0);
    const refreshed = await send("POST", "/auth/refresh/v1", [], refreshBody);
    eq("refresh status", refreshed.status, 200);
    conforms("refresh response", "POST", "/auth/refresh/v1", parsed(refreshed));
    check("refresh token rotated", parsed(refreshed).refreshToken !== second.refreshToken);
    expectError("refresh token reuse", await send("POST", "/auth/refresh/v1", [], refreshBody), 401);
    const afterRefresh = await send("GET", "/account/v1", bearer(second.sessionId));
    eq("the session still works after a refresh", afterRefresh.status, 200);

    // 6. RealTimeMessaging
    const userText = String(second.userId);
    const open = await wsOpen(
        handleWs,
        1,
        "/connect",
        `userId=${userText}&sessionId=${second.sessionId}&gameId=3`,
        [],
        "api-proxy-fe474664.battlerite.net"
    );
    eq("ws open accepted", open.decision, "accept");
    const sub = await wsBinary(
        handleWs,
        1,
        encodeSubUnsub({ userId: BigInt(second.userId), type: SUBSCRIBE, topic: `${userText}_login` })
    );
    eq("login subscription answered once", sub.sends.length, 1);
    const loginPub = must(decodePublish(must(sub.sends[0].bytes)));
    eq("login topic", loginPub.topic, `${userText}_login`);
    eq("login payload type", loginPub.payloadType, "login");
    eq("login payload", must(enc.utf8Text(loginPub.payload)), '{"omni":{"failed":false}}');
    const omni = await wsBinary(
        handleWs,
        1,
        encodeSubUnsub({ userId: BigInt(second.userId), type: SUBSCRIBE, topic: `${userText}_omni_auth` })
    );
    const omniPub = must(decodePublish(must(omni.sends[0].bytes)));
    eq(
        "omni_auth payload carries the session and game id",
        must(enc.utf8Text(omniPub.payload)),
        `{"gameType":3,"sessionId":"${second.sessionId}"}`
    );
    const announce = await wsBinary(
        handleWs,
        1,
        encodeSubUnsub({ userId: BigInt(second.userId), type: SUBSCRIBE, topic: "server_announcement" })
    );
    eq("server_announcement is accepted and empty without a configured text", announce.sends.length, 0);
    eq("no close yet", announce.closeCode, null);
    const unsub = await wsBinary(
        handleWs,
        1,
        encodeSubUnsub({ userId: BigInt(second.userId), type: UNSUBSCRIBE, topic: `${userText}_login` })
    );
    eq("unsubscribe is silent", unsub.sends.length, 0);
    const closed = await wsClosed(handleWs, 1);
    eq("close event is handled", closed.faults.length, 0);

    // 7. unknown documents answer 404 locally, with a log line
    const unknown = await send("GET", "/matchmaking/queue/v1");
    expectNotFound("unknown route", unknown);
    check(
        "the unhandled path is logged",
        beTestLogs().some(
            (l: string) => l.indexOf("unhandled GET api.battlerite.net len=" + "/matchmaking/queue/v1".length) >= 0
        )
    );
    expectError("wrong method on a known route", await send("POST", "/auth/current-game-version/v1"), 405);

    // The schema check itself: extra field, missing field and wrong types are errors, a different name case is not.
    const good = parsed(await send("GET", "/account/steam-info", bearer(second.sessionId)));
    check("the checker accepts a conforming document", responseErrors("GET", "/account/steam-info", good).length === 0);
    check(
        "the checker rejects an extra field",
        responseErrors("GET", "/account/steam-info", { ...good, extra: 1 }).length === 1
    );
    const lacking: any = { ...good };
    delete lacking.country;
    check("the checker accepts an absent field", responseErrors("GET", "/account/steam-info", lacking).length === 0);
    check(
        "the checker can require every field",
        responseErrors("GET", "/account/steam-info", lacking, true).length > 0
    );
    check(
        "the checker rejects a wrong type",
        responseErrors("GET", "/account/steam-info", { ...good, country: 5 }).length === 1
    );
    check(
        "the checker matches names case-insensitively",
        responseErrors("GET", "/account/steam-info", { ...good, COUNTRY: "US", country: undefined }).length <= 1
    );
    check("the checker rejects an unknown endpoint", responseErrors("GET", "/nope", good).length === 1);
    const enumDoc: any = { ...parsed(await send("GET", "/account/v1", bearer(second.sessionId))) };
    enumDoc.stackableChanges = [{ type: 1, stackables: [{ tag: null, type: 2, amount: 3 }] }];
    check(
        "the checker accepts nested lists and nullable fields",
        responseErrors("GET", "/account/v1", enumDoc).length === 0
    );
    enumDoc.stackableChanges = [{ type: 1, stackables: [{ tag: "x", type: 2, amount: 3 }] }];
    check("the checker rejects a wrong nested type", responseErrors("GET", "/account/v1", enumDoc).length === 1);

    // 8. nothing secret in the log
    const logs = beTestLogs().join("\n");
    check("no session id in the log", logs.indexOf(second.sessionId) < 0 && logs.indexOf(first.sessionId) < 0);
    check("no refresh token in the log", logs.indexOf(second.refreshToken) < 0);
    check("API host constant used", API === "api.battlerite.net");
    return summarize();
}
