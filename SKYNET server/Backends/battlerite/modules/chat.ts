// The game's chat service: XMPP over BOSH (POST /http-bind on the chat host), the transport private lobbies use. This is
// the part of XMPP the game speaks: PLAIN login with the account id and the API session, resource binding, an empty
// roster, one-to-one messages, and multi-user rooms (join, leave, occupant presence, subject, group messages, direct
// invites, kick). It is not a general XMPP server.
//
// State (module store):
//   chat/<sid>       ChatSessionDoc  one connection; its queue holds stanzas for the next request
//   chatOf/<userId>  { sid }         the account's connection (a new login replaces the old one)
//   rooms/<name>     RoomDoc         a room and its occupants
// The module cannot hold a request open, so every request is answered at once and the client (which polls at about two
// requests a second) picks queued stanzas up on its next one. Everything is bounded: connections, rooms, occupants,
// queued stanzas, stanza size. The sender of a stanza is always the authenticated account; a `from` in a stanza is ignored.
import { BackendRequest, BackendResponse, crypto, enc, res, store, time } from "../../framework/backend";
import { leaveRoom, onRoomIq, onRoomMessage, onRoomPresence, roomOf, roomHas } from "./chatrooms";
import {
    Ctx,
    DOMAIN,
    flush,
    makeCtx,
    MUC_DOMAIN,
    NS_CLIENT,
    NS_CONFERENCE,
    deliver,
    jidOf,
    loadSession,
    saveSession,
    stanzaError
} from "./chatcore";
import { readConfig } from "./config";
import { addressOf } from "./identity";
import {
    CHAT_UNAUTH_SECONDS,
    FAIL_WINDOW_MS,
    MAX_CHAT_BODY_BYTES,
    MAX_CHAT_NEW_PER_WINDOW,
    MAX_CHAT_STANZAS_PER_REQUEST,
    MAX_ROOM_MESSAGE_CHARS,
    MAX_TRACKED_ADDRESSES
} from "./limits";
import { sessionFor } from "./sessions";
import { AddressWindow, ChatSessionDoc, Config, FailsDoc } from "./types";
import { childNamed, element, escapeText, parseXml, XmlNode } from "./xml";

const NS_BOSH = "http://jabber.org/protocol/httpbind";
const NS_STREAM = "http://etherx.jabber.org/streams";
const NS_SASL = "urn:ietf:params:xml:ns:xmpp-sasl";
const NS_BIND = "urn:ietf:params:xml:ns:xmpp-bind";
const NS_ROSTER = "jabber:iq:roster";
const NS_PING = "urn:xmpp:ping";

const SID_SHAPE = /^[0-9a-f]{32}$/;
const RID_SHAPE = /^[0-9]{1,15}$/;
const RESOURCE_SHAPE = /^[A-Za-z0-9._-]{1,32}$/;
// How many requests ahead of the last one a client may be (two connections are in flight at most).
const RID_WINDOW = 8;
const SWEEP_EVERY_MS = 15000;

function bodyXml(inner: string, attrs: Record<string, string> = {}): string {
    const all: Record<string, string> = { xmlns: NS_BOSH, "xmlns:stream": NS_STREAM };
    for (const k of Object.keys(attrs)) {
        all[k] = attrs[k];
    }
    return element("body", all, inner);
}

// `idle`: the answer carries nothing (an empty poll); the relay records a run of these once and counts the rest.
function xmlResponse(body: string, idle: boolean = false): BackendResponse {
    const headers: [string, string][] = [["Cache-Control", "no-cache, no-store"]];
    if (idle) {
        headers.push(["X-Skynet-Idle", "1"]);
    }
    return res.text(body, 200, "text/xml; charset=utf-8", headers);
}

function terminate(condition: string): BackendResponse {
    return xmlResponse(bodyXml("", { type: "terminate", condition: condition }));
}

// Failed chat logins per address have their own counter: they never lock the address out of the API login.
function chatFailuresLeft(ip: string, config: Config): boolean {
    const doc: FailsDoc = store.get("meta", "chatFails") ?? { addresses: [] };
    const now = time.nowMs();
    for (const entry of doc.addresses) {
        if (entry.ip === ip) {
            return now - entry.windowStart >= FAIL_WINDOW_MS || entry.count < config.failedLoginsPer5Min;
        }
    }
    return true;
}

function recordChatFailure(ip: string): void {
    const doc: FailsDoc = store.get("meta", "chatFails") ?? { addresses: [] };
    const now = time.nowMs();
    const live: AddressWindow[] = doc.addresses.filter((e: AddressWindow) => now - e.windowStart < FAIL_WINDOW_MS);
    let found = false;
    for (const entry of live) {
        if (entry.ip === ip) {
            entry.count++;
            found = true;
        }
    }
    if (!found) {
        live.push({ ip: ip, windowStart: now, count: 1 });
    }
    while (live.length > MAX_TRACKED_ADDRESSES) {
        live.shift();
    }
    store.put("meta", "chatFails", { addresses: live });
}

// How long a connection may go unpolled: a connection that has not logged in yet gets a short window.
function idleMs(s: ChatSessionDoc, config: Config): number {
    return (s.authed ? config.chatSessionSeconds : Math.min(config.chatSessionSeconds, CHAT_UNAUTH_SECONDS)) * 1000;
}

// New connections per client address (a bounded document of windows, like the failed-login counters).
function takeNewConnection(ip: string, now: number): boolean {
    const doc: FailsDoc = store.get("meta", "chatNew") ?? { addresses: [] };
    const live: AddressWindow[] = doc.addresses.filter((e: AddressWindow) => now - e.windowStart < FAIL_WINDOW_MS);
    let allowed = true;
    let found = false;
    for (const e of live) {
        if (e.ip === ip) {
            found = true;
            if (e.count >= MAX_CHAT_NEW_PER_WINDOW) {
                allowed = false;
            } else {
                e.count++;
            }
        }
    }
    if (!found) {
        live.push({ ip: ip, windowStart: now, count: 1 });
    }
    while (live.length > MAX_TRACKED_ADDRESSES) {
        live.shift();
    }
    store.put("meta", "chatNew", { addresses: live });
    return allowed;
}

// Ends a connection: leaves its rooms (the others are told), removes its rows.
function endSession(ctx: Ctx, s: ChatSessionDoc): void {
    for (const name of s.rooms.slice()) {
        leaveRoom(ctx, name, s.userId, true);
    }
    s.rooms = [];
    const of: { sid: string } | null = store.get("chatOf", String(s.userId));
    if (of != null && of.sid === s.sid) {
        store.delete("chatOf", String(s.userId));
    }
    store.delete("chat", s.sid);
    flush(ctx);
}

// Removes connections that were not polled within the inactivity window; at most one pass per SWEEP_EVERY_MS.
function sweep(ctx: Ctx): void {
    const last: { at: number } | null = store.get("meta", "chatSweep");
    if (last != null && ctx.now - last.at < SWEEP_EVERY_MS) {
        return;
    }
    store.put("meta", "chatSweep", { at: ctx.now });
    const sessions: { id: string; value: unknown }[] = store.list("chat", "", ctx.config.maxChatSessions + 1);
    for (const entry of sessions) {
        const s = entry.value as ChatSessionDoc;
        if (s.sid !== ctx.session.sid && ctx.now - s.lastSeen > idleMs(s, ctx.config)) {
            endSession(makeCtx(s, ctx.now, ctx.config), s);
        }
    }
}

function features(s: ChatSessionDoc): string {
    if (!s.authed) {
        return element(
            "stream:features",
            {},
            element("mechanisms", { xmlns: NS_SASL }, element("mechanism", {}, "PLAIN"))
        );
    }
    if (!s.bound) {
        return element("stream:features", {}, element("bind", { xmlns: NS_BIND }));
    }
    return element("stream:features", {});
}

// SASL PLAIN: "\0<account id>\0<API session id>". The session must be live and belong to the account.
function onAuth(ctx: Ctx, node: XmlNode, req: BackendRequest): void {
    const s = ctx.session;
    const ip = addressOf(req);
    const fail = (): void => {
        recordChatFailure(ip);
        ctx.out.push(element("failure", { xmlns: NS_SASL }, element("not-authorized", {})));
    };
    if (s.authed || node.attrs["mechanism"] !== "PLAIN" || !chatFailuresLeft(ip, ctx.config)) {
        fail();
        return;
    }
    const bytes = enc.fromBase64(node.text.trim());
    const text = bytes == null || bytes.length > 512 ? null : enc.utf8Text(bytes);
    const parts = text == null ? [] : text.split("\u0000");
    if (parts.length !== 3 || !/^[0-9]{1,16}$/.test(parts[1])) {
        fail();
        return;
    }
    const live = sessionFor(parts[2], ctx.now);
    if (live == null || String(live.userId) !== parts[1]) {
        fail();
        return;
    }
    // One connection per account: a new login replaces the old one.
    const old: { sid: string } | null = store.get("chatOf", String(live.userId));
    if (old != null && old.sid !== s.sid) {
        const prior = loadSession(old.sid);
        if (prior != null) {
            endSession(makeCtx(prior, ctx.now, ctx.config), prior);
        }
    }
    s.userId = live.userId;
    s.authed = true;
    store.put("chatOf", String(live.userId), { sid: s.sid });
    ctx.out.push(element("success", { xmlns: NS_SASL }));
}

function onIq(ctx: Ctx, node: XmlNode): void {
    const s = ctx.session;
    const type = node.attrs["type"];
    const id = (node.attrs["id"] === undefined ? "" : node.attrs["id"]).substring(0, 128);
    if (type !== "get" && type !== "set") {
        return;
    }
    const to = node.attrs["to"];
    if (to !== undefined && to !== "" && to !== DOMAIN && to !== jidOf(s.userId, s.resource)) {
        if (roomOf(to) != null) {
            onRoomIq(ctx, node, id, to);
        } else {
            ctx.out.push(stanzaError("iq", "service-unavailable", "cancel", id));
        }
        return;
    }
    const bind = childNamed(node, "bind", NS_BIND);
    if (bind != null && type === "set") {
        const wanted = childNamed(bind, "resource");
        const resource = wanted != null && RESOURCE_SHAPE.test(wanted.text.trim()) ? wanted.text.trim() : "br-client";
        s.resource = resource;
        s.bound = true;
        ctx.out.push(
            element(
                "iq",
                { xmlns: NS_CLIENT, type: "result", id: id },
                element("bind", { xmlns: NS_BIND }, element("jid", {}, jidOf(s.userId, resource)))
            )
        );
        return;
    }
    if (!s.bound) {
        ctx.out.push(stanzaError("iq", "not-authorized", "auth", id));
        return;
    }
    if (childNamed(node, "query", NS_ROSTER) != null) {
        // No friend list is kept: the roster is empty and a roster change is accepted and forgotten.
        ctx.out.push(
            element(
                "iq",
                { xmlns: NS_CLIENT, type: "result", id: id },
                type === "get" ? element("query", { xmlns: NS_ROSTER }) : ""
            )
        );
        return;
    }
    if (childNamed(node, "ping", NS_PING) != null) {
        ctx.out.push(element("iq", { xmlns: NS_CLIENT, type: "result", id: id }));
        return;
    }
    ctx.out.push(stanzaError("iq", "service-unavailable", "cancel", id));
}

function onPresence(ctx: Ctx, node: XmlNode): void {
    if (!ctx.session.bound) {
        return;
    }
    const to = node.attrs["to"];
    if (to === undefined) {
        // Presence broadcast: nobody is subscribed to anybody, so there is nobody to tell.
        return;
    }
    const room = roomOf(to);
    if (room != null) {
        onRoomPresence(ctx, node, room[0], room[1]);
    }
    // Presence to a user (subscription requests and answers) is ignored: there is no friend list.
}

function onMessage(ctx: Ctx, node: XmlNode): void {
    const s = ctx.session;
    const to = node.attrs["to"];
    if (!s.bound || to === undefined) {
        return;
    }
    const type = node.attrs["type"];
    const room = roomOf(to);
    if (room != null) {
        if (type === "groupchat") {
            onRoomMessage(ctx, node, room[0]);
        } else {
            // Not addressed to the room itself: a room accepts group messages and nothing else.
            ctx.out.push(stanzaError("message", "not-acceptable", "modify", "", { to: jidOf(s.userId, s.resource) }));
        }
        return;
    }
    const at = to.indexOf("@");
    const slash = to.indexOf("/");
    const user = at < 0 ? "" : to.substring(0, at);
    const domain = at < 0 ? "" : to.substring(at + 1, slash < 0 ? to.length : slash);
    if (!/^[0-9]{1,16}$/.test(user) || domain !== DOMAIN) {
        return;
    }
    const target = Number(user);
    if (type !== undefined && type !== "chat" && type !== "normal") {
        return;
    }
    let inner = "";
    const body = childNamed(node, "body");
    if (body != null && body.text.length <= MAX_ROOM_MESSAGE_CHARS) {
        inner += element("body", {}, escapeText(body.text));
    }
    // A direct room invitation: only from someone who is in that room, naming it and the inviter, nothing else.
    const invite = childNamed(node, "x", NS_CONFERENCE);
    if (invite != null) {
        const inviteRoom = roomOf(invite.attrs["jid"] === undefined ? "" : invite.attrs["jid"]);
        if (inviteRoom == null || !roomHas(inviteRoom[0], s.userId)) {
            return;
        }
        inner += element("x", {
            xmlns: NS_CONFERENCE,
            jid: inviteRoom[0] + "@" + MUC_DOMAIN,
            reason: String(s.userId)
        });
    }
    if (inner === "") {
        return;
    }
    const attrs: Record<string, string> = { xmlns: NS_CLIENT, from: jidOf(s.userId, s.resource), to: to };
    if (invite == null) {
        attrs["type"] = "chat";
    }
    deliver(ctx, target, element("message", attrs, inner));
}

function onStanza(ctx: Ctx, node: XmlNode, req: BackendRequest): void {
    if (node.name === "auth" && node.ns === NS_SASL) {
        onAuth(ctx, node, req);
        return;
    }
    if (!ctx.session.authed) {
        // Nothing but the login is answered before it.
        return;
    }
    if (node.name === "iq") {
        onIq(ctx, node);
    } else if (node.name === "presence") {
        onPresence(ctx, node);
    } else if (node.name === "message") {
        onMessage(ctx, node);
    }
}

function createSession(root: XmlNode, ctx: Ctx, req: BackendRequest): BackendResponse {
    const rid = root.attrs["rid"];
    if (rid === undefined || !RID_SHAPE.test(rid) || root.attrs["to"] !== DOMAIN) {
        return terminate("bad-request");
    }
    const ip = addressOf(req);
    if (!chatFailuresLeft(ip, ctx.config) || !takeNewConnection(ip, ctx.now)) {
        return terminate("policy-violation");
    }
    const count = store.list("chat", "", ctx.config.maxChatSessions + 1).length;
    if (count >= ctx.config.maxChatSessions) {
        return terminate("internal-server-error");
    }
    const s: ChatSessionDoc = {
        sid: enc.hex(crypto.randomBytes(16)),
        userId: 0,
        authed: false,
        bound: false,
        resource: "br-client",
        rid: Number(rid),
        lastSeen: ctx.now,
        queue: [],
        queueBytes: 0,
        rooms: [],
        last: null
    };
    ctx.session = s;
    const body = bodyXml(features(s), {
        sid: s.sid,
        wait: "10",
        hold: "1",
        inactivity: String(ctx.config.chatSessionSeconds),
        polling: "1",
        requests: "2",
        ver: "1.6",
        from: DOMAIN,
        "xmlns:xmpp": "urn:xmpp:xbosh",
        "xmpp:version": "1.0"
    });
    saveSession(s);
    return xmlResponse(body);
}

export function handleBind(req: BackendRequest): BackendResponse {
    if (req.body.length > MAX_CHAT_BODY_BYTES) {
        return res.text("request too large", 413, "text/plain");
    }
    const text = req.text();
    const root = text == null ? null : parseXml(text);
    if (root == null || root.name !== "body" || root.ns !== NS_BOSH) {
        return res.text("bad request", 400, "text/plain");
    }
    const config = readConfig();
    const now = time.nowMs();
    const blank: ChatSessionDoc = {
        sid: "",
        userId: 0,
        authed: false,
        bound: false,
        resource: "",
        rid: 0,
        lastSeen: now,
        queue: [],
        queueBytes: 0,
        rooms: [],
        last: null
    };
    const ctx: Ctx = makeCtx(blank, now, config);
    sweep(ctx);
    const sid = root.attrs["sid"];
    if (sid === undefined) {
        return createSession(root, ctx, req);
    }
    const stored = SID_SHAPE.test(sid) ? loadSession(sid) : null;
    const rid = root.attrs["rid"];
    if (stored == null || now - stored.lastSeen > idleMs(stored, config)) {
        if (stored != null) {
            endSession(makeCtx(stored, now, config), stored);
        }
        return terminate("item-not-found");
    }
    ctx.session = stored;
    if (rid === undefined || !RID_SHAPE.test(rid)) {
        endSession(ctx, stored);
        return terminate("bad-request");
    }
    const number = Number(rid);
    if (number <= stored.rid) {
        // A request that was already answered (a retry): the same answer again, nothing is processed twice.
        return xmlResponse(
            number === stored.rid && stored.last != null && stored.last.rid === number ? stored.last.body : bodyXml("")
        );
    }
    if (number > stored.rid + RID_WINDOW) {
        endSession(ctx, stored);
        return terminate("item-not-found");
    }
    stored.lastSeen = now;
    const held: { rid: number; text: string }[] = stored.held == null ? [] : stored.held;
    if (number > stored.rid + 1) {
        // Ahead of an earlier request that has not arrived yet (two requests are in flight at most): kept and processed,
        // in request id order, when the missing one arrives. The request itself is answered with nothing.
        let bytes = 0;
        for (const h of held) {
            bytes += h.text.length;
        }
        if (
            held.length < RID_WINDOW &&
            !held.some((h) => h.rid === number) &&
            bytes + (text ?? "").length <= MAX_CHAT_BODY_BYTES
        ) {
            held.push({ rid: number, text: text ?? "" });
        }
        stored.held = held;
        saveSession(stored);
        return xmlResponse(bodyXml(""), true);
    }
    stored.rid = number;
    let quit = runBody(ctx, root, req);
    // Held requests that are now next in line.
    for (;;) {
        const next = held.findIndex((h) => h.rid === stored.rid + 1);
        if (next < 0 || quit) {
            break;
        }
        const entry = held.splice(next, 1)[0];
        const parsed = parseXml(entry.text);
        stored.rid = entry.rid;
        if (parsed != null) {
            quit = runBody(ctx, parsed, req);
        }
    }
    stored.held = held.length === 0 ? undefined : held;
    flush(ctx);
    if (quit) {
        endSession(ctx, stored);
        return xmlResponse(bodyXml("", { type: "terminate" }));
    }
    // Everything queued for this connection goes out with this answer.
    let inner = "";
    for (const q of stored.queue) {
        inner += q;
    }
    stored.queue = [];
    stored.queueBytes = 0;
    for (const o of ctx.out) {
        inner += o;
    }
    const answer = bodyXml(inner);
    const idle = inner === "";
    stored.last = !idle && answer.length <= MAX_CHAT_BODY_BYTES ? { rid: number, body: answer } : null;
    saveSession(stored);
    return xmlResponse(answer, idle);
}

// One body of a connection: the stream restart, then its stanzas in order. True when the body ends the connection.
function runBody(ctx: Ctx, root: XmlNode, req: BackendRequest): boolean {
    if (root.attrs["xmpp:restart"] === "true") {
        ctx.out.push(features(ctx.session));
    }
    let handled = 0;
    for (const child of root.children) {
        if (++handled > MAX_CHAT_STANZAS_PER_REQUEST) {
            break;
        }
        onStanza(ctx, child, req);
    }
    return root.attrs["type"] === "terminate";
}
