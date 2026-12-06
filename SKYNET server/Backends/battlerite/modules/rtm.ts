// RealTimeMessaging socket: /connect?userId=U&sessionId=S&gameId=G. The session id in the URL is the HTTP bearer, so
// the connection is bound to the user of that session at open; a frame never decides identity. The module only
// reacts to subscribe frames (there are no timers), and everything it does is idempotent and writes nothing.
import { enc, json, time, WsConn, WsHandlers, WsMessage } from "../../framework/backend";
import { readConfig } from "./config";
import { MAX_FRAME_BYTES, MAX_SUBSCRIPTIONS_PER_CONNECTION } from "./limits";
import { decodeSubUnsub, encodePublish, SUBSCRIBE, UNSUBSCRIBE } from "./protobuf";
import { sessionFor } from "./sessions";
import { unauthorized } from "./http";

const WS_POLICY = 1008;
const WS_BAD_PAYLOAD = 1007;
const WS_UNSUPPORTED = 1003;

function publish(c: WsConn, topic: string, payloadType: string, payload: string): void {
    c.sendBinary(encodePublish({ topic: topic, payloadType: payloadType, payload: enc.utf8(payload) }));
}

// What a subscription to a topic is answered with: [payloadType, JSON text] or null for no answer.
function answerFor(topicName: string, c: WsConn): [string, string] | null {
    if (topicName === "login") {
        return ["login", json.stringify({ omni: { failed: false } })];
    }
    if (topicName === "omni_auth") {
        return ["omni_auth", json.stringify({ gameType: c.data.gameId, sessionId: c.data.sessionId })];
    }
    if (topicName === "server_announcement") {
        const text = readConfig().announcement;
        return text === "" ? null : ["server_announcement", json.stringify({ message: text, type: 0, level: 0 })];
    }
    return null;
}

function onSubscribe(c: WsConn, userId: number, topic: string): void {
    const own = String(userId) + "_";
    let name = "";
    if (topic === "server_announcement") {
        name = topic;
    } else if (topic.startsWith(own)) {
        name = topic.substring(own.length);
    } else {
        c.close(WS_POLICY, "topic not allowed");
        return;
    }
    if (c.data.subs >= MAX_SUBSCRIPTIONS_PER_CONNECTION) {
        c.close(WS_POLICY, "too many subscriptions");
        return;
    }
    c.data.subs = c.data.subs + 1;
    const answer = answerFor(name, c);
    if (answer != null) {
        publish(c, topic, answer[0], answer[1]);
    }
}

export const rtmHandlers: WsHandlers = {
    open: (c: WsConn) => {
        const userText = c.req.queryParam("userId");
        const sessionId = c.req.queryParam("sessionId");
        const gameText = c.req.queryParam("gameId");
        if (userText == null || sessionId == null || !/^[0-9]{1,16}$/.test(userText)) {
            return unauthorized();
        }
        const session = sessionFor(sessionId, time.nowMs());
        if (session == null || String(session.userId) !== userText) {
            return unauthorized();
        }
        c.data.userId = session.userId;
        c.data.sessionId = sessionId;
        c.data.gameId = gameText != null && /^[0-9]{1,9}$/.test(gameText) ? Number(gameText) : 0;
        c.data.subs = 0;
    },
    message: (c: WsConn, m: WsMessage) => {
        // The connection lives only as long as its session: an expired or revoked one closes it on the next frame.
        const live = sessionFor(c.data.sessionId, time.nowMs());
        if (live == null || live.userId !== c.data.userId) {
            c.close(WS_POLICY, "session expired");
            return;
        }
        if (m.bytes == null) {
            c.close(WS_UNSUPPORTED, "binary frames only");
            return;
        }
        if (m.bytes.length > MAX_FRAME_BYTES) {
            c.close(WS_POLICY, "frame too large");
            return;
        }
        const message = decodeSubUnsub(m.bytes);
        if (message == null) {
            c.close(WS_BAD_PAYLOAD, "malformed message");
            return;
        }
        // The bound user is the only identity; a frame naming another user ends the connection.
        if (message.userId !== BigInt(c.data.userId)) {
            c.close(WS_POLICY, "user mismatch");
            return;
        }
        if (message.type === SUBSCRIBE) {
            onSubscribe(c, c.data.userId, message.topic);
        } else if (message.type !== UNSUBSCRIBE) {
            // unknown enum value: ignored
            return;
        }
    }
};
