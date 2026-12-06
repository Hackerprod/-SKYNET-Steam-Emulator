// The chat service (XMPP over BOSH) as the game's client uses it: login with the API session, binding, rooms for private
// lobbies, group messages, invitations and kicks, plus hostile input. Every stanza here is synthetic.
import { enc, json, store } from "../../../framework/backend";
import { handle } from "../../../battlerite/main";
import { defaultConfig, setConfigOverride } from "../../../battlerite/modules/config";
import type { Config } from "../../../battlerite/modules/types";
import { setIdentityResolver } from "../../../battlerite/modules/identity";
import { childNamed, parseXml, XmlNode } from "../../../battlerite/modules/xml";
import { bearer, login, sendTo, useEntry, LoggedIn } from "../lib/battlerite";
import { check, eq, must, summarize } from "../lib/check";

const HOST = "chat2.battlerite.net";
const MUC = "conference.chat2.battlerite.net";
const NS_BOSH = "http://jabber.org/protocol/httpbind";
const NS_SASL = "urn:ietf:params:xml:ns:xmpp-sasl";
const NS_BIND = "urn:ietf:params:xml:ns:xmpp-bind";

interface Reply {
    idle: boolean;
    status: number;
    text: string;
    root: XmlNode | null;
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
    store.delete("meta", "chatNew");
    store.delete("meta", "chatFails");
}

// One BOSH connection of the test client.
interface Conn {
    user: LoggedIn;
    sid: string;
    rid: number;
}

async function post(body: string): Promise<Reply> {
    const d = await sendTo(HOST, "POST", "/http-bind", [["Content-Type", "text/xml; charset=utf-8"]], body);
    const text = d.body == null ? "" : must(beUtf8Decode(d.body));
    return {
        idle: d.headers.some((h) => h[0].toLowerCase() === "x-skynet-idle"),
        status: d.status,
        text: text,
        root: d.status === 200 ? parseXml(text) : null
    };
}

function kids(r: Reply): XmlNode[] {
    return r.root == null ? [] : r.root.children;
}

function named(r: Reply, name: string): XmlNode[] {
    return kids(r).filter((n) => n.name === name);
}

function codes(p: XmlNode): string[] {
    const x = childNamed(p, "x");
    return x == null ? [] : x.children.filter((c) => c.name === "status").map((c) => c.attrs["code"]);
}

function item(p: XmlNode): XmlNode | null {
    const x = childNamed(p, "x");
    return x == null ? null : childNamed(x, "item");
}

function body(conn: Conn, inner: string, attrs: string = ""): string {
    conn.rid++;
    return `<body xmlns='${NS_BOSH}' xmlns:xmpp='urn:xmpp:xbosh' sid='${conn.sid}' rid='${conn.rid}' ${attrs}>${inner}</body>`;
}

async function send(conn: Conn, inner: string, attrs: string = ""): Promise<Reply> {
    return post(body(conn, inner, attrs));
}

async function open(user: LoggedIn, rid: number = 1000): Promise<{ conn: Conn; reply: Reply }> {
    const reply = await post(
        `<body xmlns='${NS_BOSH}' xmlns:xmpp='urn:xmpp:xbosh' to='${HOST}' rid='${rid}' wait='10' hold='1' ver='1.6' xmpp:version='1.0'/>`
    );
    const sid = reply.root == null || reply.root.attrs["sid"] === undefined ? "" : reply.root.attrs["sid"];
    return { conn: { user: user, sid: sid, rid: rid }, reply: reply };
}

function plain(userId: string, secret: string): string {
    return enc.base64(enc.utf8("\u0000" + userId + "\u0000" + secret));
}

async function auth(
    conn: Conn,
    secret: string = conn.user.sessionId,
    userId: string = String(conn.user.userId)
): Promise<Reply> {
    return send(conn, `<auth xmlns='${NS_SASL}' mechanism='PLAIN'>${plain(userId, secret)}</auth>`);
}

// Open, authenticate, restart and bind: a connection ready for stanzas.
async function connect(user: LoggedIn): Promise<Conn> {
    const { conn } = await open(user);
    const a = await auth(conn);
    eq("login succeeds", named(a, "success").length, 1);
    const f = await send(conn, "", "xmpp:restart='true'");
    check(
        "after the restart the features offer binding",
        named(f, "features").length === 1 && childNamed(named(f, "features")[0], "bind") != null
    );
    const b = await send(
        conn,
        `<iq xmlns='jabber:client' type='set' id='b1'><bind xmlns='${NS_BIND}'><resource>br-client</resource></bind></iq>`
    );
    const jid = named(b, "iq")[0];
    eq("bind answers a result", jid.attrs["type"], "result");
    eq(
        "the bound address is the account",
        must(childNamed(must(childNamed(jid, "bind")), "jid")).text,
        `${user.userId}@${HOST}/br-client`
    );
    return conn;
}

function join(conn: Conn, room: string, nick: string = String(conn.user.userId)): string {
    return `<presence xmlns='jabber:client' to='${room}@${MUC}/${nick}'><x xmlns='http://jabber.org/protocol/muc'><history maxchars='0'/></x></presence>`;
}

function groupMessage(room: string, text: string): string {
    return `<message xmlns='jabber:client' type='groupchat' to='${room}@${MUC}'><body>${text}</body></message>`;
}

async function poll(conn: Conn): Promise<Reply> {
    return send(conn, "");
}

async function handshake(): Promise<void> {
    resetRate();
    const user = await login(ip("10.3.0.1"));
    const { conn, reply } = await open(user);
    const root = must(reply.root);
    check("a session id is issued", /^[0-9a-f]{32}$/.test(conn.sid));
    eq("the server domain", root.attrs["from"], HOST);
    check("an inactivity window is announced", Number(root.attrs["inactivity"]) > 0);
    const mech = childNamed(must(childNamed(root, "features")), "mechanisms");
    eq(
        "PLAIN is the only mechanism",
        must(mech).children.map((m) => m.text),
        ["PLAIN"]
    );
    // nothing but the login is answered before it
    const early = await send(conn, join(conn, "PrivateLobby_early"));
    eq("a stanza before the login is ignored", kids(early), []);
    check("and creates no room", store.get("rooms", "PrivateLobby_early") == null);
    // bad logins
    const wrong = await auth(conn, "0".repeat(32));
    eq("a wrong session id fails", named(wrong, "failure").length, 1);
    const other = await login(ip("10.3.0.2"));
    const swap = await auth(conn, other.sessionId);
    eq("another account's session id does not log in as this one", named(swap, "failure").length, 1);
    const user2 = await auth(conn, other.sessionId, String(other.userId + 1));
    eq("a session id with another user id fails", named(user2, "failure").length, 1);
    eq(
        "garbage base64 fails",
        named(await send(conn, `<auth xmlns='${NS_SASL}' mechanism='PLAIN'>!!!</auth>`), "failure").length,
        1
    );
    eq(
        "a body without NUL separators fails",
        named(
            await send(conn, `<auth xmlns='${NS_SASL}' mechanism='PLAIN'>${enc.base64(enc.utf8("abc"))}</auth>`),
            "failure"
        ).length,
        1
    );
    eq(
        "another mechanism fails",
        named(await send(conn, `<auth xmlns='${NS_SASL}' mechanism='ANONYMOUS'/>`), "failure").length,
        1
    );
    eq("a non numeric user fails", named(await auth(conn, user.sessionId, "abc"), "failure").length, 1);
    eq(
        "an oversized credential fails",
        named(
            await send(
                conn,
                `<auth xmlns='${NS_SASL}' mechanism='PLAIN'>${enc.base64(enc.utf8("\u0000" + "1".repeat(600) + "\u0000x"))}</auth>`
            ),
            "failure"
        ).length,
        1
    );
    check("a failed login is counted against the address", must(store.get("meta", "chatFails")).addresses.length > 0);
    eq("and not against the API login counter", store.get("meta", "fails"), null);
    const good = await auth(conn);
    eq("the right credentials log in", named(good, "success").length, 1);
    eq("a second login on the same connection fails", named(await auth(conn), "failure").length, 1);
    // binding and the small iq set
    const features = await send(conn, "", "xmpp:restart='true'");
    check("bind is offered after the login", childNamed(named(features, "features")[0], "bind") != null);
    const unbound = await send(
        conn,
        "<iq xmlns='jabber:client' type='get' id='r0'><query xmlns='jabber:iq:roster'/></iq>"
    );
    eq("a roster request before binding is refused", named(unbound, "iq")[0].attrs["type"], "error");
    await send(
        conn,
        `<iq xmlns='jabber:client' type='set' id='b1'><bind xmlns='${NS_BIND}'><resource>br client!</resource></bind></iq>`
    );
    const roster = await send(
        conn,
        "<iq xmlns='jabber:client' type='get' id='r1'><query xmlns='jabber:iq:roster'/></iq>"
    );
    const iq = named(roster, "iq")[0];
    eq("the roster answers a result", [iq.attrs["type"], iq.attrs["id"]], ["result", "r1"]);
    eq("the roster is empty", must(childNamed(iq, "query")).children.length, 0);
    const ping = await send(conn, "<iq xmlns='jabber:client' type='get' id='p1'><ping xmlns='urn:xmpp:ping'/></iq>");
    eq("ping answers a result", named(ping, "iq")[0].attrs["type"], "result");
    const unknown = await send(
        conn,
        "<iq xmlns='jabber:client' type='get' id='u1'><query xmlns='jabber:iq:private'/></iq>"
    );
    eq(
        "an unknown query is a service-unavailable error",
        childNamed(must(childNamed(named(unknown, "iq")[0], "error")), "service-unavailable") != null,
        true
    );
    check("an unusable resource falls back to the default", must(store.get("chat", conn.sid)).resource === "br-client");
    // the same rid again returns the same answer and processes nothing
    const rid = conn.rid;
    const dup = await post(
        `<body xmlns='${NS_BOSH}' sid='${conn.sid}' rid='${rid}'>${join(conn, "PrivateLobby_dup")}</body>`
    );
    eq("a repeated request id is answered again", dup.status, 200);
    check("and not processed", store.get("rooms", "PrivateLobby_dup") == null);
    // an ended connection
    const end = await send(conn, "", "type='terminate'");
    eq("terminate is acknowledged", must(end.root).attrs["type"], "terminate");
    const after = await poll(conn);
    eq("the ended connection is gone", must(after.root).attrs["condition"], "item-not-found");
    eq("no chat row is left", store.list("chat", "", 10).length, 0);
}

async function rooms(): Promise<void> {
    resetRate();
    const ua = await login(ip("10.3.1.1"));
    const ub = await login(ip("10.3.1.2"));
    const uc = await login(ip("10.3.1.3"));
    const a = await connect(ua);
    const b = await connect(ub);
    const c = await connect(uc);
    const room = "PrivateLobby_abc";
    const A = String(ua.userId);
    const B = String(ub.userId);
    const C = String(uc.userId);

    // the first joiner creates the room: owner, moderator, status 110 and 201
    const created = await send(a, join(a, room));
    const own = named(created, "presence");
    eq("the creator gets one presence", own.length, 1);
    eq("it comes from the room and the account", own[0].attrs["from"], `${room}@${MUC}/${A}`);
    eq(
        "owner and moderator",
        [must(item(own[0])).attrs["affiliation"], must(item(own[0])).attrs["role"]],
        ["owner", "moderator"]
    );
    eq("it is the creator's own presence, in a new room", codes(own[0]), ["110", "201"]);
    const instant = await send(
        a,
        `<iq xmlns='jabber:client' type='set' id='ir' to='${room}@${MUC}'><query xmlns='http://jabber.org/protocol/muc#owner'><x xmlns='jabber:x:data' type='submit'/></query></iq>`
    );
    eq("the instant room request is accepted", named(instant, "iq")[0].attrs["type"], "result");
    // the subject goes to everyone, the sender included
    const subject = await send(
        a,
        `<message xmlns='jabber:client' type='groupchat' to='${room}@${MUC}'><subject>{"lobby":"one"}</subject></message>`
    );
    const echo = named(subject, "message")[0];
    eq(
        "the subject is echoed to the sender",
        [echo.attrs["type"], must(childNamed(echo, "subject")).text],
        ["groupchat", '{"lobby":"one"}']
    );
    eq("from the room and the sender", echo.attrs["from"], `${room}@${MUC}/${A}`);

    // a second account joins: it learns the creator, sees itself, then the subject
    const joined = await send(b, join(b, room));
    const presences = named(joined, "presence");
    eq("the newcomer gets two presences", presences.length, 2);
    eq("first the creator", presences[0].attrs["from"], `${room}@${MUC}/${A}`);
    eq("then itself", [presences[1].attrs["from"], codes(presences[1])], [`${room}@${MUC}/${B}`, ["110"]]);
    eq(
        "as a participant",
        [must(item(presences[1])).attrs["affiliation"], must(item(presences[1])).attrs["role"]],
        ["none", "participant"]
    );
    eq(
        "the newcomer gets the subject",
        must(childNamed(named(joined, "message")[0], "subject")).text,
        '{"lobby":"one"}'
    );
    const seenByA = await poll(a);
    eq(
        "the creator is told of the newcomer",
        named(seenByA, "presence").map((p) => p.attrs["from"]),
        [`${room}@${MUC}/${B}`]
    );
    eq("and nothing else", kids(seenByA).length, 1);
    eq("the queue is empty afterwards", kids(await poll(a)), []);

    // group messages reach everyone once, from the room and the sender
    const said = await send(b, groupMessage(room, "hello &amp; welcome"));
    eq("the sender gets its own message back", named(said, "message")[0].attrs["from"], `${room}@${MUC}/${B}`);
    const got = named(await poll(a), "message")[0];
    eq(
        "the other occupant gets it",
        [got.attrs["type"], must(childNamed(got, "body")).text],
        ["groupchat", "hello & welcome"]
    );
    eq("from the sender, not from a forged address", got.attrs["from"], `${room}@${MUC}/${B}`);
    const forged = await send(
        b,
        `<message xmlns='jabber:client' type='groupchat' from='${A}@${HOST}/x' to='${room}@${MUC}'><body>forged</body></message>`
    );
    eq("a from attribute is ignored", named(forged, "message")[0].attrs["from"], `${room}@${MUC}/${B}`);
    await poll(a);
    // text is data: markup in a message arrives as text, never as stanzas
    const markup = await send(b, groupMessage(room, "&lt;/body&gt;&lt;presence to=&quot;x&quot;/&gt; &amp; ]]&gt;"));
    eq("markup in a message stays one message", named(markup, "message").length + kids(markup).length, 2);
    const heard = named(await poll(a), "message");
    eq(
        "the receiver gets the markup as text",
        [heard.length, must(childNamed(heard[0], "body")).text],
        [1, '</body><presence to="x"/> & ]]>']
    );
    // a stranger cannot talk into the room
    const outsider = await send(c, groupMessage(room, "let me in"));
    eq("a stranger gets an error", named(outsider, "message")[0].attrs["type"], "error");
    eq("and nobody hears it", kids(await poll(a)), []);

    // direct messages and invitations
    const dm = await send(
        a,
        `<message xmlns='jabber:client' type='chat' to='${C}@${HOST}'><body>AAEC</body></message>`
    );
    eq("a direct message has no immediate answer", kids(dm), []);
    const dmGot = named(await poll(c), "message")[0];
    eq(
        "the recipient gets it from the sender",
        [dmGot.attrs["from"], must(childNamed(dmGot, "body")).text],
        [`${A}@${HOST}/br-client`, "AAEC"]
    );
    await send(
        a,
        `<message xmlns='jabber:client' to='${C}@${HOST}'><x xmlns='jabber:x:conference' jid='${room}@${MUC}' reason='7777'/></message>`
    );
    const inv = named(await poll(c), "message")[0];
    const x = must(childNamed(inv, "x"));
    eq("the invitation names the room", x.attrs["jid"], `${room}@${MUC}`);
    eq("the inviter is the sender, whatever the stanza says", x.attrs["reason"], A);
    await send(
        c,
        `<message xmlns='jabber:client' to='${A}@${HOST}'><x xmlns='jabber:x:conference' jid='${room}@${MUC}' reason='1'/></message>`
    );
    eq("someone outside the room cannot invite into it", kids(await poll(a)), []);
    await send(a, `<message xmlns='jabber:client' to='99999@${HOST}'><body>x</body></message>`);
    check("a message to an offline account is dropped", store.get("chatOf", "99999") == null);
    await send(a, `<message xmlns='jabber:client' to='abc@${HOST}'><body>x</body></message>`);
    await send(a, `<message xmlns='jabber:client' to='${B}@other.example'><body>x</body></message>`);
    eq("messages to other servers are dropped", kids(await poll(b)).length, 0);

    // moderation: only a moderator removes, only an occupant is removed
    const noKick = await send(
        b,
        `<iq xmlns='jabber:client' type='set' id='k1' to='${room}@${MUC}'><query xmlns='http://jabber.org/protocol/muc#admin'><item nick='${A}' role='none'/></query></iq>`
    );
    eq("a participant cannot kick", named(noKick, "iq")[0].attrs["type"], "error");
    const noOwner = await send(
        b,
        `<iq xmlns='jabber:client' type='set' id='k2' to='${room}@${MUC}'><query xmlns='http://jabber.org/protocol/muc#owner'><x xmlns='jabber:x:data' type='submit'/></query></iq>`
    );
    eq("a participant cannot configure the room", named(noOwner, "iq")[0].attrs["type"], "error");
    const ghost = await send(
        a,
        `<iq xmlns='jabber:client' type='set' id='k3' to='${room}@${MUC}'><query xmlns='http://jabber.org/protocol/muc#admin'><item nick='424242' role='none'/></query></iq>`
    );
    eq("a kick of someone who is not there fails", named(ghost, "iq")[0].attrs["type"], "error");
    const kick = await send(
        a,
        `<iq xmlns='jabber:client' type='set' id='k4' to='${room}@${MUC}'><query xmlns='http://jabber.org/protocol/muc#admin'><item nick='${B}' role='none'/></query></iq>`
    );
    eq("the moderator kicks", named(kick, "iq")[0].attrs["type"], "result");
    eq(
        "the moderator sees the departure",
        named(kick, "presence").map((p) => p.attrs["type"]),
        ["unavailable"]
    );
    const kicked = named(await poll(b), "presence")[0];
    eq(
        "the kicked account is told: unavailable, 110 and 307",
        [kicked.attrs["type"], codes(kicked)],
        ["unavailable", ["110", "307"]]
    );
    check("the room list of the kicked connection is updated", must(store.get("chat", b.sid)).rooms.length === 0);
    const afterKick = await send(b, groupMessage(room, "still here?"));
    eq("the kicked account cannot talk", named(afterKick, "message")[0].attrs["type"], "error");

    // leaving: the room goes with its last occupant; the owner role passes on
    await send(b, join(b, room));
    await poll(a);
    const leave = await send(a, `<presence xmlns='jabber:client' type='unavailable' to='${room}@${MUC}/${A}'/>`);
    const bye = named(leave, "presence")[0];
    eq("the leaver gets its own departure", [bye.attrs["type"], codes(bye)], ["unavailable", ["110"]]);
    const left = named(await poll(b), "presence");
    eq(
        "the other occupant sees the departure and the new owner",
        left.map((p) => p.attrs["type"] ?? "available"),
        ["unavailable", "available"]
    );
    eq("the next occupant became the owner", must(item(left[1])).attrs["affiliation"], "owner");
    await send(b, `<presence xmlns='jabber:client' type='unavailable' to='${room}@${MUC}/${B}'/>`);
    check("the empty room is deleted", store.get("rooms", room) == null);
    // leaving a room one is not in does nothing
    eq(
        "leaving an unknown room is silent",
        kids(await send(a, `<presence xmlns='jabber:client' type='unavailable' to='nothing@${MUC}/${A}'/>`)),
        []
    );
}

async function abuse(): Promise<void> {
    resetRate();
    setConfigOverride(configWith({ newGuestsPer5Min: 1000, maxGuests: 1000, maxChatRooms: 2 }));
    const ua = await login(ip("10.3.2.1"));
    const ub = await login(ip("10.3.2.2"));
    const a = await connect(ua);
    const b = await connect(ub);
    const A = String(ua.userId);
    // room nicknames are the account id
    const wrongNick = await send(a, join(a, "PrivateLobby_n1", "7"));
    eq("a nickname that is not the account id is refused", named(wrongNick, "presence")[0].attrs["type"], "error");
    check("and creates no room", store.get("rooms", "PrivateLobby_n1") == null);
    // room names and lengths
    for (const name of ["a b", "x".repeat(65), "../x", "room;drop"]) {
        const r = await send(a, `<presence xmlns='jabber:client' to='${name}@${MUC}/${A}'/>`);
        eq("room name " + JSON.stringify(name.substring(0, 10)) + " is ignored", kids(r), []);
    }
    // per account two rooms; per server maxChatRooms
    await send(a, join(a, "PrivateLobby_r1"));
    await send(a, join(a, "PrivateLobby_r2"));
    const third = await send(a, join(a, "PrivateLobby_r3"));
    eq("a third room for one account is refused", named(third, "presence")[0].attrs["type"], "error");
    const full = await send(b, join(b, "PrivateLobby_r4"));
    eq("the server room cap refuses a new room", named(full, "presence")[0].attrs["type"], "error");
    const into = await send(b, join(b, "PrivateLobby_r1"));
    eq("an existing room can still be joined", named(into, "presence").length, 2);
    // a rejoin is idempotent
    const again = await send(b, join(b, "PrivateLobby_r1"));
    eq("joining twice leaves one occupant", must(store.get("rooms", "PrivateLobby_r1")).occupants.length, 2);
    eq("and answers the state again", named(again, "presence").length, 2);
    setConfigOverride(null);
    await send(a, `<presence xmlns='jabber:client' type='unavailable' to='PrivateLobby_r1@${MUC}/${A}'/>`);
    await send(a, `<presence xmlns='jabber:client' type='unavailable' to='PrivateLobby_r2@${MUC}/${A}'/>`);
    await send(b, `<presence xmlns='jabber:client' type='unavailable' to='PrivateLobby_r1@${MUC}/${ub.userId}'/>`);

    // oversized stanzas and bounded work per request
    const subjectBig = await send(
        a,
        join(a, "PrivateLobby_big") +
            `<message xmlns='jabber:client' type='groupchat' to='PrivateLobby_big@${MUC}'><subject>${"s".repeat(9000)}</subject></message>`
    );
    eq(
        "an oversized subject is refused",
        named(subjectBig, "message").map((m) => m.attrs["type"]),
        ["error"]
    );
    const bigBody = await send(a, groupMessage("PrivateLobby_big", "b".repeat(9000)));
    eq("an oversized message is not sent on", named(bigBody, "message").length, 0);
    let flood = "";
    for (let i = 0; i < 80; i++) {
        flood += groupMessage("PrivateLobby_big", "m" + String(i));
    }
    const floodReply = await send(a, flood);
    eq("only the first stanzas of a request are processed", named(floodReply, "message").length, 32);
    // a connection that never reads cannot make the queue grow without bound
    await send(b, join(b, "PrivateLobby_big"));
    for (let i = 0; i < 6; i++) {
        await send(a, flood);
    }
    const queued = must(store.get("chat", b.sid));
    check(
        "the queue of an idle connection is capped",
        queued.queue.length <= 128 && queued.queueBytes <= 131072,
        String(queued.queue.length)
    );
    const drained = await poll(b);
    check("it is delivered in one answer", kids(drained).length <= 128 + 0, String(kids(drained).length));
    eq("and empties", must(store.get("chat", b.sid)).queue.length, 0);

    // malformed and hostile XML
    const bad: [string, string][] = [
        ["not xml", "hello"],
        ["unclosed", `<body xmlns='${NS_BOSH}' sid='${b.sid}' rid='1'>`],
        ["doctype", `<!DOCTYPE body [<!ENTITY x "y">]><body xmlns='${NS_BOSH}'/>`],
        ["entity", `<body xmlns='${NS_BOSH}'>&unknown;</body>`],
        ["processing instruction", `<body xmlns='${NS_BOSH}'><?pi x?></body>`],
        ["wrong root", `<message xmlns='jabber:client'/>`],
        ["wrong namespace", `<body xmlns='urn:x'/>`],
        ["mismatched close", `<body xmlns='${NS_BOSH}'><a></b></body>`],
        ["duplicate attribute", `<body xmlns='${NS_BOSH}' a='1' a='2'/>`],
        ["deep nesting", `<body xmlns='${NS_BOSH}'>${"<a>".repeat(40)}${"</a>".repeat(40)}</body>`],
        ["many nodes", `<body xmlns='${NS_BOSH}'>${"<a/>".repeat(1000)}</body>`],
        ["a control character reference", `<body xmlns='${NS_BOSH}'>&#1;</body>`],
        ["trailing data", `<body xmlns='${NS_BOSH}'/><x/>`]
    ];
    for (const [name, text] of bad) {
        const r = await post(text);
        check("malformed input is a 400: " + name, r.status === 400, String(r.status));
    }
    eq(
        "a body over the size cap is a 413",
        (await post("<body xmlns='" + NS_BOSH + "'>" + " ".repeat(70000) + "</body>")).status,
        413
    );
    eq("GET on the endpoint is not an answer", (await sendTo(HOST, "GET", "/http-bind")).status, 404);
    eq(
        "the chat host does not serve API routes",
        (await sendTo(HOST, "GET", "/account/v1", bearer(ua.sessionId))).status,
        404
    );
    eq(
        "the API host does not serve the chat endpoint",
        (await sendTo("api.battlerite.net", "POST", "/http-bind", [], "<body/>")).status,
        404
    );

    // session ids and request ids
    const unknown = await post(`<body xmlns='${NS_BOSH}' sid='${"0".repeat(32)}' rid='1'/>`);
    eq("an unknown connection is terminated", must(unknown.root).attrs["condition"], "item-not-found");
    const shaped = await post(`<body xmlns='${NS_BOSH}' sid='../../x' rid='1'/>`);
    eq("a malformed connection id is terminated", must(shaped.root).attrs["condition"], "item-not-found");
    const jump = await post(`<body xmlns='${NS_BOSH}' sid='${a.sid}' rid='${a.rid + 1000}'/>`);
    eq("a request id far ahead ends the connection", must(jump.root).attrs["condition"], "item-not-found");
    eq("and removes it", store.get("chat", a.sid), null);
    const noRid = await post(`<body xmlns='${NS_BOSH}' sid='${b.sid}'/>`);
    eq("a request without an id ends the connection", must(noRid.root).attrs["condition"], "bad-request");
    const badTo = await post(`<body xmlns='${NS_BOSH}' to='evil.example' rid='5'/>`);
    eq("a connection for another domain is refused", must(badTo.root).attrs["condition"], "bad-request");
    const badRid = await post(`<body xmlns='${NS_BOSH}' to='${HOST}' rid='abc'/>`);
    eq("a start request id must be a number", must(badRid.root).attrs["condition"], "bad-request");
}

async function fixes(): Promise<void> {
    resetRate();
    const ua = await login(ip("10.6.0.1"));
    const ub = await login(ip("10.6.0.2"));
    const a = await connect(ua);
    const b = await connect(ub);
    const B = String(ub.userId);
    const room = "PrivateLobby_fx";
    const subjectOf = (c: Conn, text: string): string =>
        `<message xmlns="jabber:client" type="groupchat" to="${room}@${MUC}"><subject>${text}</subject></message>`;
    // only a moderator publishes the room state
    await send(a, join(a, room));
    await send(b, join(b, room));
    await poll(a);
    await send(a, subjectOf(a, '{"s":1}'));
    const hijack = await send(b, subjectOf(b, "HIJACKED"));
    eq(
        "a participant cannot publish the subject",
        named(hijack, "message").some((m) => m.attrs["type"] === "error"),
        true
    );
    eq("the subject is unchanged", must(store.get("rooms", room)).subject, '{"s":1}');
    // a leader handover names the new leader, who may publish afterwards
    await send(a, subjectOf(a, `{"RoomLeader":${B}}`));
    const now = await send(b, subjectOf(b, `{"RoomLeader":${B},"n":2}`));
    eq(
        "the named leader can publish",
        named(now, "message").some((m) => m.attrs["type"] === "error"),
        false
    );
    eq("and the subject changed", must(store.get("rooms", room)).subject, `{"RoomLeader":${B},"n":2}`);
    // a room named after another account's live public lobby cannot be taken first
    const lobbyDoc = {
        lobbyData: { version: 1, id: "PrivateLobby_sq", settings: {}, players: [], observers: [], isInMatch: false }
    };
    const up = await sendTo(
        "api.battlerite.net",
        "POST",
        "/match-lobby/public/update/v1",
        bearer(ua.sessionId),
        JSON.stringify(lobbyDoc)
    );
    eq("the public lobby is posted", up.status, 200);
    const squat = await send(b, join(b, "PrivateLobby_sq"));
    eq("another account cannot create the room of that lobby", named(squat, "presence")[0].attrs["type"], "error");
    check("and no room exists", store.get("rooms", "PrivateLobby_sq") == null);
    const owned = await send(a, join(a, "PrivateLobby_sq"));
    eq("its owner creates it", codes(named(owned, "presence")[0]), ["110", "201"]);
    // requests that arrive out of order are processed in order, none is dropped
    const text = (n: string): string =>
        `<message xmlns="jabber:client" type="groupchat" to="${room}@${MUC}"><body>${n}</body></message>`;
    await poll(b);
    await poll(a);
    const rid = a.rid;
    const wrap = (r: number, inner: string): string =>
        `<body xmlns="${NS_BOSH}" sid="${a.sid}" rid="${r}">${inner}</body>`;
    const second = await post(wrap(rid + 2, text("two")));
    eq(
        "a request ahead of the missing one is answered with nothing",
        [second.status, kids(second).length, second.idle],
        [200, 0, true]
    );
    const first = await post(wrap(rid + 1, text("one")));
    eq(
        "the missing one releases both, in order",
        named(first, "message").map((m) => must(childNamed(m, "body")).text),
        ["one", "two"]
    );
    eq("the request id moved past both", must(store.get("chat", a.sid)).rid, rid + 2);
    a.rid = rid + 2;
    const heard = named(await poll(b), "message").map((m) => must(childNamed(m, "body")).text);
    eq("the room heard them in order", heard, ["one", "two"]);
    const dup = await post(wrap(rid + 2, text("again")));
    eq("a repeated one is not processed again", kids(dup).length, 0);
    // characters outside the XML range are refused
    for (const bad of [String.fromCharCode(1), String.fromCharCode(0xffff), String.fromCharCode(0xfffe)]) {
        const r = await send(a, text("x" + bad + "y"));
        check("a character outside the XML range is refused", r.status === 400, String(r.status));
    }
    // refused bodies do not consume a request id
    a.rid -= 3;
    const astral = await send(a, groupMessage(room, "ok " + String.fromCharCode(0xd83d, 0xde00)));
    eq("a valid surrogate pair is accepted", astral.status, 200);
    // an idle poll is marked, a poll with content is not
    const empty = await poll(a);
    eq("an empty poll is marked idle", empty.idle, true);
    const busy = await send(a, groupMessage(room, "x"));
    eq("an answer with a stanza is not", busy.idle, false);
    // failed chat logins have their own counter: the API login still works
    store.delete("meta", "fails");
    store.delete("meta", "chatFails");
    for (let i = 0; i < 25; i++) {
        const c = await open(ua, 7000 + i);
        if (c.conn.sid === "") {
            break;
        }
        await auth(c.conn, "0".repeat(32));
        store.delete("chat", c.conn.sid);
        store.delete("meta", "chatNew");
    }
    check("the chat counter is full", must(store.get("meta", "chatFails")).addresses[0].count >= 20);
    const api = await sendTo(
        "api.battlerite.net",
        "POST",
        "/auth/refresh/v1",
        [],
        JSON.stringify({ userId: ua.userId, refreshToken: ua.refreshToken })
    );
    eq("the API login is not locked out", api.status, 200);
}

async function throttle(): Promise<void> {
    resetRate();
    // a connection that never logs in is dropped after a short window
    const user = await login(ip("10.5.0.1"));
    const idle = await open(user);
    const row = must(store.get("chat", idle.conn.sid));
    row.lastSeen = row.lastSeen - 30000;
    store.put("chat", idle.conn.sid, row);
    eq(
        "a connection without a login expires quickly",
        must((await poll(idle.conn)).root).attrs["condition"],
        "item-not-found"
    );
    // new connections per address are limited
    resetRate();
    let refused = 0;
    for (let i = 0; i < 70; i++) {
        const r = await open(user, 5000 + i);
        if (r.reply.root != null && r.reply.root.attrs["condition"] === "policy-violation") {
            refused++;
        }
        if (i % 20 === 19) {
            store.delete("chat", r.conn.sid);
        }
    }
    check("new connections from one address are limited", refused >= 5 && refused <= 12, String(refused));
    resetRate();
    for (const e of store.list("chat", "", 300) as { id: string }[]) {
        store.delete("chat", e.id);
    }
}

async function sessions(): Promise<void> {
    resetRate();
    const ua = await login(ip("10.3.3.1"));
    const ub = await login(ip("10.3.3.2"));
    const a = await connect(ua);
    const b = await connect(ub);
    const room = "PrivateLobby_s1";
    await send(a, join(a, room));
    await send(b, join(b, room));
    await poll(a);
    // a new login of the same account replaces its connection: the old one ends and leaves its rooms
    const a2 = await connect(ua);
    const old = await poll(a);
    eq("the replaced connection is gone", must(old.root).attrs["condition"], "item-not-found");
    eq("one connection per account", store.get("chatOf", String(ua.userId)).sid, a2.sid);
    const told = named(await poll(b), "presence");
    eq(
        "the room was told that it left, and of the new owner",
        told.map((p) => p.attrs["type"] ?? "available"),
        ["unavailable", "available"]
    );
    eq("only the other account is in the room", must(store.get("rooms", room)).occupants.length, 1);
    // an idle connection expires, leaves its rooms and is swept
    await send(a2, join(a2, room));
    await poll(b);
    setConfigOverride(configWith({ chatSessionSeconds: 0 }));
    const expired = await poll(b);
    eq("a connection past its inactivity window is ended", must(expired.root).attrs["condition"], "item-not-found");
    setConfigOverride(null);
    // the sweep removes idle connections on the next request of anyone
    const uc = await login(ip("10.3.3.3"));
    store.delete("meta", "chatSweep");
    setConfigOverride(configWith({ chatSessionSeconds: 30 }));
    const stale = must(store.get("chat", a2.sid));
    stale.lastSeen = 1;
    store.put("chat", a2.sid, stale);
    const c = await connect(uc);
    eq("the sweep removed the idle connection", store.get("chat", a2.sid), null);
    eq("and its room entries", store.get("rooms", room), null);
    check("the connection of the sweeper stays", store.get("chat", c.sid) != null);
    // the connection cap
    setConfigOverride(configWith({ maxChatSessions: 1 }));
    const extra = await open(uc);
    check("a connection over the cap is refused", must(extra.reply.root).attrs["condition"] !== undefined);
    setConfigOverride(null);
    // 17 accounts fill a room of 16
    setConfigOverride(configWith({ newGuestsPer5Min: 1000, maxGuests: 1000, maxAccounts: 1000 }));
    const crowd: Conn[] = [];
    for (let i = 0; i < 17; i++) {
        crowd.push(await connect(await login(ip("10.4.0." + String(i + 1)))));
    }
    for (let i = 0; i < 17; i++) {
        await send(crowd[i], join(crowd[i], "PrivateLobby_full"));
    }
    eq("a room holds 16 occupants", must(store.get("rooms", "PrivateLobby_full")).occupants.length, 16);
    const last = await poll(crowd[16]);
    // one group message reaches each of the others once, and every account is written once
    for (let i = 0; i < 16; i++) {
        await poll(crowd[i]);
    }
    await send(crowd[0], groupMessage("PrivateLobby_full", "hi all"));
    eq("every other occupant has exactly one stanza queued", must(store.get("chat", crowd[9].sid)).queue.length, 1);
    eq("and gets it", named(await poll(crowd[9]), "message").length, 1);
    check("the 17th was refused", store.get("chat", crowd[16].sid).rooms.length === 0, String(kids(last).length));
    setConfigOverride(null);
}

export async function run(): Promise<string> {
    useEntry(handle);
    setIdentityResolver((req) => "guest:" + (req.header("X-Test-Ip") ?? "127.0.0.1"));
    try {
        await handshake();
        await rooms();
        await abuse();
        await fixes();
        await throttle();
        await sessions();
    } catch (e) {
        check("CRASH", false, String(e));
    } finally {
        setConfigOverride(null);
    }
    return summarize();
}
