// Suite for the example module: every route is driven through the module's handle() against the bytes of the capture.
import { crypto, enc, fixtures, jwt, json, store, time } from "../../../framework/backend";
import { handle } from "../../../tbh/main";
import { playerIdentity, sessionSecret } from "../../../tbh/modules/auth";
import { epochToIsoSeconds, isoSecondsToEpoch, jsonQuote, leBytesToDecimal } from "../../../tbh/modules/util";
import { check, eq, headerOf, must, summarize } from "../lib/check";
import type { Decision } from "../lib/check";
import {
    CAP_AUTH_RESPONSE,
    CAP_BOX_REQUEST,
    CAP_BOX_RESULT_SHA256,
    CAP_BOX_WIRE_LENGTH,
    CAP_DEVICE,
    CAP_INIT_REQUEST,
    CAP_INIT_RESPONSE,
    CAP_MANIFEST,
    CAP_OS_VERSION,
    CAP_PRESIGNED_BODY,
    CAP_PUBLIC_KEY,
    CAP_SNAP_BODY,
    CAP_STEAM_ID,
    CAP_TICKET_HEX,
    CAP_TIME_BODY,
    CAP_VERSION_BODY
} from "./captured";

const AUTH = "auth.thebackend.io";
const API = "api.thebackend.io";
const LOG = "sdk-log.thebackend.io";
const CDN = "cdn-tbh.nugemstudio.com";
const NO_CONTENT_ETAG = 'W/"2-vyGp6PvFo4RvsFtPoIWeCReyIC8"';

async function send(
    method: string,
    host: string,
    path: string,
    headers: string[][] = [],
    body: string = ""
): Promise<Decision> {
    beTestSetRequest(method, host, path, "", headers, beUtf8Encode(body));
    await handle();
    return beTestDecision();
}

function text(d: Decision): string {
    return d.body == null ? "" : must(beUtf8Decode(d.body));
}

// Replaces the number after the last "nonce" key (plain or escaped inside a string) with N.
function maskNonce(doc: string): string {
    const at = doc.lastIndexOf("nonce");
    let start = at;
    while (start < doc.length && !(doc.charCodeAt(start) >= 48 && doc.charCodeAt(start) <= 57)) {
        start = start + 1;
    }
    let end = start;
    while (end < doc.length && doc.charCodeAt(end) >= 48 && doc.charCodeAt(end) <= 57) {
        end = end + 1;
    }
    return `${doc.substring(0, start)}N${doc.substring(end)}`;
}

function claimTimes(doc: string): string[] {
    const found: string[] = [];
    const parts = doc.split('"claimableAt": "');
    for (let i = 1; i < parts.length; i++) {
        found.push(parts[i].substring(0, 20));
    }
    return found;
}

function maskClaimTimes(doc: string): string {
    return doc
        .split('"claimableAt": "')
        .map((p, i) => (i === 0 ? p : `T${p.substring(20)}`))
        .join('"claimableAt": "');
}

function authBody(ticket: string, publicKey: string): string {
    return json.stringify({
        access_token: ticket,
        device: CAP_DEVICE,
        etc: "",
        os: "windows",
        os_version: CAP_OS_VERSION,
        publicKey: publicKey,
        type: "steam"
    });
}

export async function run(): Promise<string> {
    // Pure helpers
    eq("steam id from the captured ticket", leBytesToDecimal(must(enc.fromHex("3d0af61b01001001"))), CAP_STEAM_ID);
    eq("decimal of zero", leBytesToDecimal(must(enc.fromHex("0000000000000000"))), "0");
    eq("decimal of 2^64-1", leBytesToDecimal(must(enc.fromHex("ffffffffffffffff"))), "18446744073709551615");
    eq("identity from the captured ticket", playerIdentity(CAP_TICKET_HEX, "x"), [CAP_STEAM_ID, CAP_STEAM_ID]);
    const derived = playerIdentity("", "some-device");
    check("identity without a ticket derives from the device", derived[0].startsWith("device-") && derived[1] === "");
    eq("derived identity is stable", playerIdentity("zz", "some-device"), derived);
    eq("iso to epoch", isoSecondsToEpoch("2026-12-01T02:51:39Z"), 1796093499);
    eq("epoch to iso", epochToIsoSeconds(1796093499), "2026-12-01T02:51:39Z");
    // The control character comes from a byte: the runtime does not read \u escapes in string literals.
    const control = must(enc.utf8Text(new Uint8Array([97, 34, 92, 10, 1])));
    eq("jsonQuote escapes", jsonQuote(control), '"a\\"\\\\\\n\\' + "u0001" + '"');

    // Fixture bytes are the capture
    eq("manifest fixture is the capture", fixtures.text("manifest.json.txt"), CAP_MANIFEST);
    eq(
        "process-box fixture hash",
        enc.hex(crypto.sha256(fixtures.bytes("inventory-process-box.txt"))),
        CAP_BOX_RESULT_SHA256
    );

    // Initialisation calls
    const setting = await send("GET", AUTH, "/game/setting/v1", [["client_app_id", "x"]]);
    eq("game setting status", setting.status, 204);
    eq("game setting body", setting.body, null);
    eq("game setting cors", headerOf(setting, "Access-Control-Allow-Origin"), "*");
    eq("game setting etag", headerOf(setting, "Etag"), NO_CONTENT_ETAG);

    const version = await send("GET", API, "/data/setting/version/s");
    eq("version status", version.status, 200);
    eq("version body", text(version), CAP_VERSION_BODY);
    eq("version content type", headerOf(version, "Content-Type"), "application/json; charset=utf-8");
    eq("version etag", headerOf(version, "Etag"), 'W/"1c-DJYS8eOLTn/0rjRBE7t9oSai82k"');

    const clock = await send("GET", API, "/data/time/v1");
    const clockBody = text(clock);
    eq("time status", clock.status, 200);
    eq("time content type", headerOf(clock, "Content-Type"), "application/json");
    eq("time body has the captured length", clockBody.length, CAP_TIME_BODY.length);
    check("time body shape", clockBody.startsWith('{"utcTime":"20') && clockBody.endsWith('Z"}'), clockBody);
    const clockIso = clockBody.substring(12, 36);
    check("time body is live", Math.abs(isoSecondsToEpoch(clockIso) - time.nowSec()) <= 5, clockIso);
    eq("time body keeps milliseconds", clockIso.charAt(19), ".");

    const presigned = await send("GET", API, "/object-storage/folders/snapshot/presigned", [["access_token", "x"]]);
    eq("presigned status", presigned.status, 404);
    eq("presigned body", text(presigned), CAP_PRESIGNED_BODY);
    eq("presigned content type", headerOf(presigned, "Content-Type"), "application/json; charset=utf-8");
    eq("presigned request id", must(headerOf(presigned, "X-Request-Id")).length, 36);

    const telemetry = await send("PUT", LOG, "/log/v1", [["sdk_log_version", "5.18.11"]]);
    eq("sdk log status", telemetry.status, 200);
    eq("sdk log body", text(telemetry), "OK");
    eq("sdk log content type", headerOf(telemetry, "Content-Type"), "text/plain; charset=utf-8");

    // Content host
    const manifest = await send("GET", CDN, "/manifest.json");
    eq("manifest status", manifest.status, 200);
    eq("manifest body", text(manifest), CAP_MANIFEST);
    eq("manifest content type", headerOf(manifest, "Content-Type"), "application/json");
    eq("manifest cache control", headerOf(manifest, "Cache-Control"), "public, max-age=60");
    const manifestDoc = json.parse(text(manifest));
    eq("manifest version", manifestDoc.version, 14);
    eq("manifest config entry", json.get(manifestDoc, "files.config"), {
        path: "files/41b6b471047b/config.json",
        hash: "sha256:41b6b471047bd4f13a349fb42c4ca42e4264b02b43aad8cdb528dbe05763a028",
        size: 412
    });
    // A listed file that is bundled must match the declared hash and size; one that is not is requested upstream.
    for (const name of json.keys(manifestDoc.files)) {
        const entry = manifestDoc.files[name];
        const served = await send("GET", CDN, `/${entry.path}`);
        const bundled = fixtures.exists(`cdn/${entry.path}`);
        if (bundled) {
            check(
                `cdn file ${name} matches the manifest`,
                served.status === 200 &&
                    served.body != null &&
                    served.body.length === entry.size &&
                    `sha256:${enc.hex(crypto.sha256(served.body))}` === entry.hash
            );
        } else {
            eq(`cdn file ${name} not bundled is forwarded`, served.kind, "fallthrough");
        }
    }
    eq("cdn path escape is forwarded", (await send("GET", CDN, "/files/..%2f/x")).kind, "fallthrough");

    // Login with the real captured public key: the ciphertext is one RSA block (64 bytes for 512 bits)
    const first = await send(
        "POST",
        AUTH,
        "/federation/single/v1.3/authorize",
        [
            ["Content-Type", "application/json"],
            ["device_unique_id", "f65ffa3626722cc8f11a57ccef97c393be5abd86"]
        ],
        authBody(CAP_TICKET_HEX, CAP_PUBLIC_KEY)
    );
    eq("authorize (captured key) status", first.status, 200);
    const firstDoc = json.parse(text(first));
    eq("captured-key ciphertext size", must(enc.fromBase64(firstDoc.encryptedSecretKey)).length, 64);
    eq(
        "authorize response has the captured field order",
        json.keys(firstDoc),
        json.keys(json.parse(CAP_AUTH_RESPONSE))
    );
    eq("authorize content type", headerOf(first, "Content-Type"), "application/json; charset=utf-8");
    eq("authorize cors", headerOf(first, "Access-Control-Allow-Origin"), "*");
    eq(
        "captured encryptedSecretKey length",
        must(enc.fromBase64(json.parse(CAP_AUTH_RESPONSE).encryptedSecretKey)).length,
        64
    );

    // Login with a key of our own: decrypt like the client does (OAEP with SHA-1) and compare with the token claim
    const pair = beTestRsaKeyPair(512);
    const login = await send(
        "POST",
        AUTH,
        "/federation/single/v1.3/authorize",
        [["Content-Type", "application/json"]],
        authBody(CAP_TICKET_HEX, pair.publicPem)
    );
    eq("authorize status", login.status, 200);
    const doc = json.parse(text(login));
    eq("authorize keys", json.keys(doc), [
        "accessToken",
        "refreshToken",
        "encryptedSecretKey",
        "gamerNickname",
        "gamerInDate",
        "uid"
    ]);
    eq("nickname is null", doc.gamerNickname, null);
    const access = must(jwt.decode(doc.accessToken));
    const refresh = must(jwt.decode(doc.refreshToken));
    eq("access header", access.header, { alg: "HS256", typ: "JWT" });
    eq("access claim order", json.keys(access.payload), ["key", "iat", "exp"]);
    eq("refresh claim order", json.keys(refresh.payload), ["key", "iat", "exp"]);
    eq("access lifetime", access.payload.exp - access.payload.iat, 86400);
    eq("refresh lifetime", refresh.payload.exp - refresh.payload.iat, 2592000);
    check("token issued now", Math.abs(access.payload.iat - time.nowSec()) <= 5);
    const claimKey: string = access.payload.key;
    eq("key claim length", claimKey.length, 22);
    let alnum = true;
    for (let i = 0; i < claimKey.length; i++) {
        const c = claimKey.charCodeAt(i);
        if (!((c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122))) {
            alnum = false;
        }
    }
    check("key claim is ASCII alphanumeric", alnum, claimKey);
    eq("both tokens carry the same key", refresh.payload.key, claimKey);
    const cipher = must(enc.fromBase64(doc.encryptedSecretKey));
    eq("ciphertext is one 512-bit block", cipher.length, 64);
    eq(
        "oaep-sha1 plaintext is the key claim",
        must(enc.utf8Text(beTestRsaDecrypt(pair.privatePem, cipher, "oaep"))),
        claimKey
    );
    eq("gamerInDate matches uid", time.iso(doc.uid), doc.gamerInDate);
    check("uid is epoch milliseconds", doc.uid > 1700000000000);

    // Persisted state
    const user = store.get("users", CAP_STEAM_ID);
    eq("user stored under the steam id", user == null ? "" : user.steamId, CAP_STEAM_ID);
    eq("user login count", user.logins, 2);
    eq("session secret is remembered per access token", sessionSecret(doc.accessToken), claimKey);
    eq("earlier session of the player stays valid", sessionSecret(firstDoc.accessToken) != null, true);

    // Second login of the same player keeps the account record
    const again = json.parse(
        text(
            await send("POST", AUTH, "/federation/single/v1.3/authorize", [], authBody(CAP_TICKET_HEX, pair.publicPem))
        )
    );
    eq("account date is stable", again.gamerInDate, doc.gamerInDate);
    eq("account uid is stable", again.uid, doc.uid);
    check("new login gets a new secret", jwt.decode(again.accessToken).payload.key !== claimKey);

    // A login without a usable ticket derives the player from the device
    const noTicket = json.parse(
        text(
            await send(
                "POST",
                AUTH,
                "/federation/single/v1.3/authorize",
                [["device_unique_id", "dev-1"]],
                authBody("", pair.publicPem)
            )
        )
    );
    check("device login works", noTicket.accessToken.length > 20);
    check("device user stored", store.get("users", playerIdentity("", "dev-1")[0]) != null);

    // Bad logins
    eq(
        "authorize with a bad body",
        (await send("POST", AUTH, "/federation/single/v1.3/authorize", [], "nope")).status,
        400
    );
    const badKey = await send(
        "POST",
        AUTH,
        "/federation/single/v1.3/authorize",
        [],
        authBody(CAP_TICKET_HEX, "not a key")
    );
    eq("authorize with a bad key", badKey.status, 400);
    eq("bad key body shape", json.keys(json.parse(text(badKey))), ["code", "statusCode", "message"]);

    // Server functions, authenticated by the issued token
    const tokenHeader = [
        ["access_token", again.accessToken],
        ["Content-Type", "application/json"]
    ];
    const init = await send("POST", API, "/backend-function/base/v1", tokenHeader, CAP_INIT_REQUEST);
    eq("initV2 status", init.status, 200);
    eq("initV2 body is the capture (nonce aside)", maskNonce(text(init)), maskNonce(CAP_INIT_RESPONSE));
    eq("initV2 content type", headerOf(init, "Content-Type"), "application/json; charset=utf-8");
    const initInner = must(json.parse(text(init)).result);
    eq("initV2 result is JSON text", json.parse(initInner).message, "success");

    const boxes = await send("POST", API, "/backend-function/base/v1", tokenHeader, CAP_BOX_REQUEST);
    eq("processBoxV3 status", boxes.status, 200);
    const boxInner: string = json.parse(text(boxes)).result;
    const boxFixture = fixtures.text("inventory-process-box.txt");
    eq(
        "processBoxV3 matches the capture apart from times and nonce",
        maskNonce(maskClaimTimes(boxInner)),
        maskNonce(maskClaimTimes(boxFixture))
    );
    const times = claimTimes(boxInner);
    const recorded = claimTimes(boxFixture);
    eq("processBoxV3 box count", times.length, 50);
    check("first box is claimable now", Math.abs(isoSecondsToEpoch(times[0]) - time.nowSec()) <= 5, times[0]);
    let spacingKept = true;
    for (let i = 0; i < times.length; i++) {
        if (
            isoSecondsToEpoch(times[i]) - isoSecondsToEpoch(times[0]) !==
            isoSecondsToEpoch(recorded[i]) - isoSecondsToEpoch(recorded[0])
        ) {
            spacingKept = false;
        }
    }
    check("processBoxV3 keeps the recorded spacing", spacingKept);
    eq(
        "processBoxV3 length is stable apart from the nonce",
        Math.abs(text(boxes).length - CAP_BOX_WIRE_LENGTH) <= 12,
        true
    );
    const calls = store.get("functionCalls", `${CAP_STEAM_ID}:inventoryV2.initV2`);
    eq("function call recorded for the player", calls == null ? 0 : calls.count, 1);

    const unknownFunction = await send(
        "POST",
        API,
        "/backend-function/base/v1",
        tokenHeader,
        '{"functionBody":{"body":{"action":"zzz"}},"functionName":"nope"}'
    );
    eq("unknown function status", unknownFunction.status, 404);
    eq(
        "backend function with a bad body",
        (await send("POST", API, "/backend-function/base/v1", tokenHeader, "x")).status,
        400
    );

    // Data upload
    const snap = await send("POST", API, "/data/gameLog/v2/DataSnap/90", tokenHeader, CAP_SNAP_BODY);
    eq("DataSnap status", snap.status, 204);
    eq("DataSnap body", snap.body, null);
    eq("DataSnap etag", headerOf(snap, "Etag"), NO_CONTENT_ETAG);
    const saved = store.get("snapshots", `${CAP_STEAM_ID}:90`);
    eq("DataSnap upload is kept", saved == null ? "" : saved.body.server_ver, "1.1.4:289cac6+");
    eq(
        "DataSnap payload is kept whole",
        saved == null ? "" : json.stringify(saved.body),
        json.stringify(json.parse(CAP_SNAP_BODY))
    );

    // Unknown requests on claimed hosts
    for (const host of [AUTH, API, LOG, CDN]) {
        const unknown = await send("GET", host, "/no/such/route");
        eq(`unknown path on ${host}`, unknown.status, 404);
        eq(`unknown path body on ${host}`, json.keys(json.parse(text(unknown))), ["code", "statusCode", "message"]);
        eq(
            `unknown path content type on ${host}`,
            headerOf(unknown, "Content-Type"),
            "application/json; charset=utf-8"
        );
    }
    const logged = beTestLogs();
    let loggedGap = false;
    for (let i = 0; i < logged.length; i++) {
        if (logged[i].includes("unhandled GET api.thebackend.io/no/such/route")) {
            loggedGap = true;
        }
    }
    check("unknown requests are logged", loggedGap);

    return summarize();
}
