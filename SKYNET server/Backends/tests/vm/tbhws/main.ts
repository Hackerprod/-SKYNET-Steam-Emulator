// Suite for the notification socket of the example module: every event goes through the module's handleWs() with the
// frames of the capture.
import { json } from "../../../framework/backend";
import { handle, handleWs } from "../../../tbh/main";
import { check, eq, must, summarize } from "../lib/check";
import { WsResult, sentTexts, wsBinary, wsClosed, wsOpen, wsText } from "../lib/ws";
import {
    CAP_WS_AUTHORIZED,
    CAP_WS_AUTHORIZE_LENGTH,
    CAP_WS_AUTHORIZE_MIDDLE,
    CAP_WS_AUTHORIZE_PREFIX,
    CAP_WS_AUTHORIZE_SUFFIX,
    CAP_WS_CLIENT_APP_ID,
    CAP_WS_CLIENT_DISCONNECT,
    CAP_WS_CLIENT_PING,
    CAP_WS_CONNECTION_PACKET,
    CAP_WS_DENIED,
    CAP_WS_DISCONNECT,
    CAP_WS_NAMESPACE_PACKET,
    CAP_WS_OPEN_PACKET,
    CAP_WS_SERVER_PONG,
    CAP_WS_SID,
    CAP_WS_TOKEN
} from "./captured";

const entry = () => handleWs();
const SOCKET_HOST = "game.notification.thebackend.io";
const EIO = "EIO=3&transport=websocket&t=639316614978572443-0";

// A login through the module, so the token is one it issued.
async function login(appId: string): Promise<string> {
    const pair = beTestRsaKeyPair(512);
    const body = json.stringify({
        access_token: "",
        device: "test-device",
        etc: "",
        os: "windows",
        os_version: "x",
        publicKey: pair.publicPem,
        type: "steam"
    });
    beTestSetRequest(
        "POST",
        "auth.thebackend.io",
        "/federation/single/v1.3/authorize",
        "",
        [["client_app_id", appId]],
        beUtf8Encode(body)
    );
    await handle();
    const d = beTestDecision();
    return json.parse(must(beUtf8Decode(must(d.body)))).accessToken;
}

// The client frame of the capture with the given client app id and token.
function authorizeFrame(appId: string, token: string): string {
    return `${CAP_WS_AUTHORIZE_PREFIX}${appId}${CAP_WS_AUTHORIZE_MIDDLE}${token}${CAP_WS_AUTHORIZE_SUFFIX}`;
}

// The open sequence of a connection with the session id replaced by the one of the capture.
function normalised(r: WsResult, sid: string): string[] {
    const out: string[] = [];
    for (const t of sentTexts(r)) {
        out.push(t.replaceAll(sid, CAP_WS_SID));
    }
    return out;
}

async function connect(connId: number): Promise<string> {
    const r = await wsOpen(entry, connId, "/socket.io/", EIO, [["Upgrade", "WebSocket"]], SOCKET_HOST);
    const first = sentTexts(r)[0];
    return json.parse(first.substring(1)).sid;
}

export async function run(): Promise<string> {
    eq(
        "recorded authorize frame length",
        authorizeFrame(CAP_WS_CLIENT_APP_ID, CAP_WS_TOKEN).length,
        CAP_WS_AUTHORIZE_LENGTH
    );

    // Open sequence
    let r = await wsOpen(entry, 1, "/socket.io/", EIO, [["Upgrade", "WebSocket"]], SOCKET_HOST);
    eq("open is accepted", r.decision, "accept");
    eq("open sends three frames", r.sends.length, 3);
    const sid: string = json.parse(sentTexts(r)[0].substring(1)).sid;
    eq("session id is 20 characters", sid.length, 20);
    eq("open sequence is the recorded one", normalised(r, sid), [
        CAP_WS_OPEN_PACKET,
        CAP_WS_NAMESPACE_PACKET,
        CAP_WS_CONNECTION_PACKET
    ]);
    eq("open does not close", r.closeCode, null);
    eq("open without faults", r.faults, []);
    const sid2 = await connect(2);
    check("each connection gets its own session id", sid2 !== sid);

    // Transport checks
    r = await wsOpen(entry, 3, "/socket.io/", "EIO=4&transport=websocket", [], SOCKET_HOST);
    eq("other protocol revision is rejected", r.status, 400);
    r = await wsOpen(entry, 4, "/socket.io/", "EIO=3&transport=polling", [], SOCKET_HOST);
    eq("polling transport is rejected", r.decision, "respond");
    r = await wsOpen(entry, 5, "/other", EIO, [], SOCKET_HOST);
    eq("other path is not a socket", r.decision, "fallthrough");
    r = await wsText(entry, 3, CAP_WS_CLIENT_PING);
    eq("rejected connection is unknown", r.handled, false);
    beTestSetRequest("GET", SOCKET_HOST, "/socket.io/", EIO, [], beUtf8Encode(""));
    await handle();
    eq("plain HTTP on the socket path is still a 404", beTestDecision().status, 404);

    // Ping and pong
    r = await wsText(entry, 1, CAP_WS_CLIENT_PING);
    eq("ping is answered with pong", sentTexts(r), [CAP_WS_SERVER_PONG]);
    eq("pong is plain text", r.sends[0].binary, false);
    r = await wsText(entry, 1, "2probe");
    eq("probe is answered", sentTexts(r), ["3probe"]);
    r = await wsText(entry, 1, "3");
    eq("pong from the client is ignored", r.sends.length, 0);
    eq("pong from the client does not close", r.closeCode, null);

    // Authorize with a token the module issued
    const token = await login(CAP_WS_CLIENT_APP_ID);
    r = await wsText(entry, 1, authorizeFrame(CAP_WS_CLIENT_APP_ID, token));
    eq("issued token is accepted with the recorded answer", normalised(r, sid), [CAP_WS_AUTHORIZED]);
    eq("accepted authorize keeps the socket", r.closeCode, null);
    r = await wsText(entry, 2, authorizeFrame(CAP_WS_CLIENT_APP_ID, token));
    eq("the answer names the session of its own connection", sentTexts(r)[0].includes(sid2), true);
    check("the answer of another connection does not mention this one", !sentTexts(r)[0].includes(sid));

    // Compact JSON and acknowledgement ids
    const compact = `42["authorize",{"clientAppId":"${CAP_WS_CLIENT_APP_ID}","accessToken":"${token}","authVersion":"any"}]`;
    r = await wsText(entry, 1, compact);
    eq("compact authorize is accepted", normalised(r, sid), [CAP_WS_AUTHORIZED]);
    r = await wsText(entry, 1, `4212${compact.substring(2)}`);
    eq("acknowledgement id is echoed", normalised(r, sid), [CAP_WS_AUTHORIZED.replace("42[", "4312[")]);

    // Denials: the recorded sequence of an unknown token
    r = await wsText(entry, 1, authorizeFrame(CAP_WS_CLIENT_APP_ID, CAP_WS_TOKEN));
    eq("unknown token: refusal then disconnect packet", sentTexts(r), [CAP_WS_DENIED, CAP_WS_DISCONNECT]);
    eq("unknown token: then a normal close", r.closeCode, 1000);
    eq("unknown token: empty close reason", r.closeReason, "");
    eq("unknown token: no faults", r.faults, []);
    const cut = token.substring(0, token.length - 3);
    r = await wsText(entry, 1, authorizeFrame(CAP_WS_CLIENT_APP_ID, `${cut}abc`));
    eq("damaged signature is denied", sentTexts(r), [CAP_WS_DENIED, CAP_WS_DISCONNECT]);
    r = await wsText(entry, 1, authorizeFrame("another-app", token));
    eq("token of another client app is denied", sentTexts(r), [CAP_WS_DENIED, CAP_WS_DISCONNECT]);
    r = await wsText(entry, 1, `42["authorize",{"clientAppId":"${CAP_WS_CLIENT_APP_ID}","authVersion":"any"}]`);
    eq("missing token is denied", sentTexts(r), [CAP_WS_DENIED, CAP_WS_DISCONNECT]);
    r = await wsText(entry, 1, '42["authorize"]');
    eq("authorize without a payload is denied", sentTexts(r), [CAP_WS_DENIED, CAP_WS_DISCONNECT]);
    r = await wsText(entry, 1, '42["authorize",{"clientAppId":5,"accessToken":7}]');
    eq("wrongly typed fields are denied", sentTexts(r), [CAP_WS_DENIED, CAP_WS_DISCONNECT]);
    const lone = await login("");
    r = await wsText(entry, 1, authorizeFrame("any-app", lone));
    eq("session issued without a client app id accepts any", normalised(r, sid), [CAP_WS_AUTHORIZED]);

    // Disconnect
    r = await wsText(entry, 1, CAP_WS_CLIENT_DISCONNECT);
    eq("client disconnect packet closes", r.closeCode, 1000);
    eq("client disconnect sends nothing", r.sends.length, 0);
    r = await wsText(entry, 1, "41");
    eq("bare disconnect packet closes", r.closeCode, 1000);
    r = await wsText(entry, 1, "1");
    eq("engine close packet closes", r.closeCode, 1000);

    // Ignored input
    for (const frame of ["42", "42[", "42{}", "42[1]", "42[]", '42["x"', "9", "", "5", "4"]) {
        r = await wsText(entry, 2, frame);
        check(`ignored frame ${frame}`, r.sends.length === 0 && r.closeCode == null && r.faults.length === 0, frame);
    }
    r = await wsText(entry, 2, '42["chat",{"a":1}]');
    eq("other event: no reply", r.sends.length, 0);
    eq("other event: no close", r.closeCode, null);
    r = await wsBinary(entry, 2, new Uint8Array([1, 2, 3]));
    eq("binary frame: no reply", r.sends.length, 0);
    eq("binary frame: no close", r.closeCode, null);
    const logs = beTestLogs();
    let warned = false;
    let loggedEvent = 0;
    for (const line of logs) {
        if (line.includes("ignored binary frame of 3 bytes")) {
            warned = true;
        }
        if (line.includes("no reply to event chat")) {
            loggedEvent = loggedEvent + 1;
        }
    }
    check("binary frame is logged", warned);
    r = await wsText(entry, 2, '42["chat",{"a":2}]');
    let loggedAgain = 0;
    for (const line of beTestLogs()) {
        if (line.includes("no reply to event chat")) {
            loggedAgain = loggedAgain + 1;
        }
    }
    eq("other event is logged once per connection", [loggedEvent, loggedAgain], [1, 1]);

    // Close
    r = await wsClosed(entry, 1, 1000, "", true);
    eq("close event handled", r.handled, true);
    r = await wsText(entry, 1, CAP_WS_CLIENT_PING);
    eq("no frames after close", r.handled, false);
    r = await wsClosed(entry, 2, 1006, "", false);
    eq("abnormal close handled", r.handled, true);
    let closedLogged = false;
    for (const line of beTestLogs()) {
        if (line.includes("closed") && line.includes("code 1006")) {
            closedLogged = true;
        }
    }
    check("close is logged with its code", closedLogged);

    return summarize();
}
