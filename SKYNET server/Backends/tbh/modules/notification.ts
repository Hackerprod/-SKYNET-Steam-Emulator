// Realtime notification socket: socket.io (engine.io protocol 3) over a WebSocket. The client pings, the server only
// answers. The client sends its access token with an "authorize" event; the answer says whether this module issued it.
import { WsConn, WsHandlers, WsMessage, crypto, json, log, res } from "../../framework/backend";
import { accessTokenValid } from "./auth";

const PING_INTERVAL_MS = 25000;
const PING_TIMEOUT_MS = 20000;
const DENIED_REASON = "bad gamerId";

function isDigit(code: number): boolean {
    return code >= 48 && code <= 57;
}

function openPacket(sid: string): string {
    return `0{"sid":"${sid}","upgrades":[],"pingInterval":${PING_INTERVAL_MS},"pingTimeout":${PING_TIMEOUT_MS}}`;
}

// An event packet is "42" + optional acknowledgement id + a JSON array whose first element is the event name.
// The authorize answer has the same shape: "42[...]" without an id, "43<id>[...]" with one.
function answerAuthorize(c: WsConn, ackId: string, result: boolean, reason: string): void {
    const packet = ackId.length > 0 ? `43${ackId}` : "42";
    c.send(`${packet}["authorize",${JSON.stringify({ result: result, reason: reason })}]`);
}

function authorizeEvent(c: WsConn, ackId: string, arg: unknown): void {
    const token = json.get(arg, "accessToken");
    const clientAppId = json.get(arg, "clientAppId");
    if (typeof token === "string" && typeof clientAppId === "string" && accessTokenValid(token, clientAppId)) {
        answerAuthorize(c, ackId, true, `successed w/ ${c.data.sid}`);
        return;
    }
    // The real service answers an unknown token with a refusal, a disconnect packet and a close.
    answerAuthorize(c, ackId, false, DENIED_REASON);
    c.send("41");
    c.close();
}

function handleEvent(c: WsConn, text: string): void {
    let at = 2;
    while (at < text.length && isDigit(text.charCodeAt(at))) {
        at = at + 1;
    }
    const ackId = text.substring(2, at);
    const parsed = json.parse(text.substring(at));
    if (!Array.isArray(parsed) || parsed.length === 0 || typeof parsed[0] !== "string") {
        log.warn(`notification: ignored malformed event packet (${text.length} chars)`);
        return;
    }
    if (parsed[0] === "authorize") {
        authorizeEvent(c, ackId, parsed.length > 1 ? parsed[1] : null);
        return;
    }
    if (c.data.otherLogged !== true) {
        c.data.otherLogged = true;
        log.info(`notification: no reply to event ${parsed[0]}`);
    }
}

export function notificationHandlers(): WsHandlers {
    return {
        open: (c: WsConn) => {
            if (c.req.queryParam("EIO") !== "3" || c.req.queryParam("transport") !== "websocket") {
                return res.status(400, "unsupported transport");
            }
            const sid = crypto.randomId(20);
            c.data.sid = sid;
            c.send(openPacket(sid));
            c.send("40");
            c.send('42["connection"]');
            return null;
        },
        message: (c: WsConn, m: WsMessage) => {
            const text = m.text;
            if (text == null) {
                log.warn(`notification: ignored binary frame of ${m.size} bytes`);
                return;
            }
            if (text === "2") {
                c.send("3");
            } else if (text === "2probe") {
                c.send("3probe");
            } else if (text === "3") {
                return;
            } else if (text === "1" || text.startsWith("41")) {
                c.close();
            } else if (text.startsWith("42")) {
                handleEvent(c, text);
            } else {
                log.warn(`notification: ignored frame ${text.length > 40 ? text.substring(0, 40) : text}`);
            }
        },
        close: (c: WsConn, info) => {
            log.info(`notification: closed ${c.data.sid} code ${info.code}`);
        }
    };
}
