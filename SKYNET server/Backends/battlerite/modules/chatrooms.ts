// Multi-user rooms of the chat service (the game's private lobbies): who is in a room, the subject its leader publishes,
// group messages, and the presence stanzas the game's client reads to know the room exists and who is in it.
// A room is created by its first joiner (owner, moderator); it disappears with its last occupant.
import { json, store } from "../../framework/backend";
import {
    Ctx,
    MUC_DOMAIN,
    NS_CLIENT,
    NS_MUC_ADMIN,
    NS_MUC_OWNER,
    NS_MUC_USER,
    deliver,
    jidOf,
    loadSession,
    saveSession,
    stanzaError
} from "./chatcore";
import {
    MAX_ROOM_MESSAGE_CHARS,
    MAX_ROOM_NAME_CHARS,
    MAX_ROOM_OCCUPANTS,
    MAX_ROOM_SUBJECT_CHARS,
    MAX_ROOMS_PER_USER
} from "./limits";
import { RoomDoc, RoomOccupant } from "./types";
import { childNamed, element, escapeText, XmlNode } from "./xml";

const ROOM_NAME = /^[A-Za-z0-9_.-]+$/;

// "<room>@<muc domain>[/<nick>]" -> [room, nick]; null for any other address.
export function roomOf(jid: string): [string, string] | null {
    const at = jid.indexOf("@");
    if (at < 1) {
        return null;
    }
    const name = jid.substring(0, at);
    const rest = jid.substring(at + 1);
    const slash = rest.indexOf("/");
    const domain = slash < 0 ? rest : rest.substring(0, slash);
    if (domain !== MUC_DOMAIN || name.length > MAX_ROOM_NAME_CHARS || !ROOM_NAME.test(name)) {
        return null;
    }
    return [name, slash < 0 ? "" : rest.substring(slash + 1)];
}

function loadRoom(name: string): RoomDoc | null {
    return store.get("rooms", name);
}

export function roomHas(name: string, userId: number): boolean {
    const room = loadRoom(name);
    return room != null && occupantOf(room, userId) != null;
}

function occupantOf(room: RoomDoc, userId: number): RoomOccupant | null {
    for (const o of room.occupants) {
        if (o.userId === userId) {
            return o;
        }
    }
    return null;
}

function roomJid(name: string, nick: string = ""): string {
    return name + "@" + MUC_DOMAIN + (nick === "" ? "" : "/" + nick);
}

// The presence of one occupant as the others (and the occupant) see it. Status 110 marks the receiver's own presence,
// 201 a room that was just created, 307 a removal by a moderator.
function presenceOf(name: string, occ: RoomOccupant, receiver: number, codes: string[], gone: boolean): string {
    let inner = element("item", {
        affiliation: gone ? "none" : occ.affiliation,
        role: gone ? "none" : occ.role,
        jid: jidOf(occ.userId, "br-client")
    });
    for (const c of codes) {
        inner += element("status", { code: c });
    }
    const attrs: Record<string, string> = {
        xmlns: NS_CLIENT,
        from: roomJid(name, String(occ.userId)),
        to: jidOf(receiver, "br-client")
    };
    if (gone) {
        attrs["type"] = "unavailable";
    }
    return element("presence", attrs, element("x", { xmlns: NS_MUC_USER }, inner));
}

function subjectStanza(name: string, from: string, receiver: number, subject: string): string {
    return element(
        "message",
        { xmlns: NS_CLIENT, type: "groupchat", from: from, to: jidOf(receiver, "br-client") },
        element("subject", {}, escapeText(subject))
    );
}

// The room name goes from the session's list when the account leaves it (the account's own connection or, for a kick,
// the other account's stored connection).
function forget(ctx: Ctx, userId: number, name: string): void {
    if (userId === ctx.session.userId) {
        ctx.session.rooms = ctx.session.rooms.filter((r) => r !== name);
        return;
    }
    const of: { sid: string } | null = store.get("chatOf", String(userId));
    const s = of == null ? null : loadSession(of.sid);
    if (s != null) {
        s.rooms = s.rooms.filter((r) => r !== name);
        saveSession(s);
    }
}

// Removes an account from a room and tells the others. `selfNotice`: the leaver is told too (a request it made, or a kick).
export function leaveRoom(ctx: Ctx, name: string, userId: number, selfNotice: boolean, codes: string[] = []): void {
    const room = loadRoom(name);
    if (room == null) {
        forget(ctx, userId, name);
        return;
    }
    const occ = occupantOf(room, userId);
    if (occ == null) {
        forget(ctx, userId, name);
        return;
    }
    room.occupants = room.occupants.filter((o) => o.userId !== userId);
    forget(ctx, userId, name);
    if (room.occupants.length === 0) {
        store.delete("rooms", name);
    } else {
        // The oldest occupant takes the room when its owner leaves.
        let promoted: RoomOccupant | null = null;
        if (occ.affiliation === "owner") {
            promoted = room.occupants[0];
            promoted.affiliation = "owner";
            promoted.role = "moderator";
        }
        store.put("rooms", name, room);
        for (const o of room.occupants) {
            deliver(ctx, o.userId, presenceOf(name, occ, o.userId, [], true));
            if (promoted != null) {
                deliver(ctx, o.userId, presenceOf(name, promoted, o.userId, [], false));
            }
        }
    }
    if (selfNotice) {
        deliver(ctx, userId, presenceOf(name, occ, userId, ["110"].concat(codes), true));
    }
}

function joinRoom(ctx: Ctx, name: string, nick: string): void {
    const s = ctx.session;
    const me = s.userId;
    const from = roomJid(name, nick);
    if (nick !== String(me)) {
        // A room nickname is the account id: nobody joins as somebody else.
        ctx.out.push(stanzaError("presence", "not-acceptable", "modify", "", { from: from }));
        return;
    }
    const existing = loadRoom(name);
    let created = false;
    let room: RoomDoc = {
        name: name,
        subject: "",
        occupants: [{ userId: me, affiliation: "owner", role: "moderator" }]
    };
    if (existing == null) {
        // A room is created by the owner of its public lobby (or by anyone when no live public lobby has that id): the room
        // named after another account's live lobby cannot be taken before its leader.
        const lobby: { owner: number; expires: number } | null = store.get("lobbies", name);
        if (lobby != null && lobby.owner !== me && lobby.expires > ctx.now) {
            ctx.out.push(stanzaError("presence", "forbidden", "auth", "", { from: from }));
            return;
        }
        const rooms: { id: string }[] = store.list("rooms", "", ctx.config.maxChatRooms + 1);
        if (s.rooms.length >= MAX_ROOMS_PER_USER || rooms.length >= ctx.config.maxChatRooms) {
            ctx.out.push(stanzaError("presence", "service-unavailable", "cancel", "", { from: from }));
            return;
        }
        created = true;
    } else {
        room = existing;
        if (occupantOf(room, me) == null) {
            if (room.occupants.length >= MAX_ROOM_OCCUPANTS || s.rooms.length >= MAX_ROOMS_PER_USER) {
                ctx.out.push(stanzaError("presence", "service-unavailable", "cancel", "", { from: from }));
                return;
            }
            const newcomer: RoomOccupant = { userId: me, affiliation: "none", role: "participant" };
            room.occupants.push(newcomer);
            for (const o of room.occupants) {
                if (o.userId !== me) {
                    deliver(ctx, o.userId, presenceOf(name, newcomer, o.userId, [], false));
                }
            }
        }
    }
    store.put("rooms", name, room);
    if (s.rooms.indexOf(name) < 0) {
        s.rooms.push(name);
    }
    // The newcomer learns who is there, then sees itself (status 110), then the subject.
    for (const o of room.occupants) {
        if (o.userId !== me) {
            ctx.out.push(presenceOf(name, o, me, [], false));
        }
    }
    const self = occupantOf(room, me);
    if (self != null) {
        ctx.out.push(presenceOf(name, self, me, created ? ["110", "201"] : ["110"], false));
    }
    if (room.subject !== "") {
        ctx.out.push(subjectStanza(name, roomJid(name), me, room.subject));
    }
}

export function onRoomPresence(ctx: Ctx, node: XmlNode, name: string, nick: string): void {
    const room = loadRoom(name);
    if (node.attrs["type"] === "unavailable") {
        if (room != null) {
            leaveRoom(ctx, name, ctx.session.userId, true);
        }
        return;
    }
    if (node.attrs["type"] !== undefined && node.attrs["type"] !== "") {
        return;
    }
    joinRoom(ctx, name, nick);
}

// The RoomLeader of a published subject (the game's JSON), or null.
function leaderOf(subject: string): number | null {
    const doc = json.parse(subject) as Record<string, unknown> | null;
    const v = doc == null || typeof doc !== "object" ? undefined : doc["RoomLeader"];
    if (typeof v !== "number") {
        return null;
    }
    const n = v as number;
    return Math.floor(n) === n && n > 0 ? n : null;
}

export function onRoomMessage(ctx: Ctx, node: XmlNode, name: string): void {
    const room = loadRoom(name);
    const me = ctx.session.userId;
    if (room == null || occupantOf(room, me) == null) {
        ctx.out.push(stanzaError("message", "not-acceptable", "modify", "", { from: roomJid(name) }));
        return;
    }
    const from = roomJid(name, String(me));
    const subject = childNamed(node, "subject");
    const body = childNamed(node, "body");
    if (subject != null) {
        // Only a moderator publishes the room state (the lobby's leader); anyone else gets a refusal.
        const speaker = occupantOf(room, me);
        if (speaker == null || speaker.role !== "moderator") {
            ctx.out.push(stanzaError("message", "forbidden", "auth", "", { from: roomJid(name) }));
            return;
        }
        if (subject.text.length > MAX_ROOM_SUBJECT_CHARS) {
            ctx.out.push(stanzaError("message", "not-acceptable", "modify", "", { from: roomJid(name) }));
            return;
        }
        room.subject = subject.text;
        // A leader handover: the subject names the new room leader, who becomes a moderator so it can publish next.
        const named = leaderOf(subject.text);
        const heir = named == null ? null : occupantOf(room, named);
        if (heir != null && heir.role !== "moderator") {
            heir.role = "moderator";
            heir.affiliation = "admin";
            for (const o of room.occupants) {
                deliver(ctx, o.userId, presenceOf(name, heir, o.userId, [], false));
            }
        }
        store.put("rooms", name, room);
        for (const o of room.occupants) {
            deliver(ctx, o.userId, subjectStanza(name, from, o.userId, subject.text));
        }
    }
    if (body != null && body.text.length <= MAX_ROOM_MESSAGE_CHARS && body.text !== "") {
        for (const o of room.occupants) {
            deliver(
                ctx,
                o.userId,
                element(
                    "message",
                    { xmlns: NS_CLIENT, type: "groupchat", from: from, to: jidOf(o.userId, "br-client") },
                    element("body", {}, escapeText(body.text))
                )
            );
        }
    }
}

// Queries sent to a room: the owner's instant-room request (the game sends it when a room is created) and a moderator's kick.
export function onRoomIq(ctx: Ctx, node: XmlNode, id: string, to: string): void {
    const parsed = roomOf(to);
    const room = parsed == null ? null : loadRoom(parsed[0]);
    const me = ctx.session.userId;
    const occ = room == null ? null : occupantOf(room, me);
    if (parsed == null || room == null || occ == null) {
        ctx.out.push(stanzaError("iq", "item-not-found", "cancel", id, { from: to }));
        return;
    }
    const type = node.attrs["type"];
    const owner = childNamed(node, "query", NS_MUC_OWNER);
    if (owner != null && type === "set") {
        if (occ.affiliation !== "owner") {
            ctx.out.push(stanzaError("iq", "forbidden", "auth", id, { from: to }));
            return;
        }
        ctx.out.push(element("iq", { xmlns: NS_CLIENT, type: "result", id: id, from: to }));
        return;
    }
    const admin = childNamed(node, "query", NS_MUC_ADMIN);
    const item = admin == null ? null : childNamed(admin, "item");
    if (item != null && type === "set") {
        const nick = item.attrs["nick"];
        if (
            occ.role !== "moderator" ||
            item.attrs["role"] !== "none" ||
            nick === undefined ||
            !/^[0-9]{1,16}$/.test(nick)
        ) {
            ctx.out.push(
                stanzaError("iq", occ.role !== "moderator" ? "forbidden" : "bad-request", "auth", id, { from: to })
            );
            return;
        }
        const target = Number(nick);
        if (occupantOf(room, target) == null) {
            ctx.out.push(stanzaError("iq", "item-not-found", "cancel", id, { from: to }));
            return;
        }
        leaveRoom(ctx, parsed[0], target, true, ["307"]);
        ctx.out.push(element("iq", { xmlns: NS_CLIENT, type: "result", id: id, from: to }));
        return;
    }
    ctx.out.push(stanzaError("iq", "service-unavailable", "cancel", id, { from: to }));
}
