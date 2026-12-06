// What the chat files share: names and namespaces, the per-request context, stored connections, delivery of stanzas.
import { store } from "../../framework/backend";
import { MAX_CHAT_QUEUE, MAX_CHAT_QUEUE_BYTES } from "./limits";
import { ChatSessionDoc, Config } from "./types";
import { element } from "./xml";

export const CHAT_HOST = "chat2.battlerite.net";
export const DOMAIN = CHAT_HOST;
export const MUC_DOMAIN = "conference." + CHAT_HOST;
export const NS_CLIENT = "jabber:client";
export const NS_STANZAS = "urn:ietf:params:xml:ns:xmpp-stanzas";
export const NS_MUC = "http://jabber.org/protocol/muc";
export const NS_MUC_USER = "http://jabber.org/protocol/muc#user";
export const NS_MUC_OWNER = "http://jabber.org/protocol/muc#owner";
export const NS_MUC_ADMIN = "http://jabber.org/protocol/muc#admin";
export const NS_CONFERENCE = "jabber:x:conference";

// What a handler may do while one request is being processed: answer the sender, or queue stanzas for any account.
export interface Ctx {
    session: ChatSessionDoc;
    out: string[];
    // Stanzas for other accounts, written once per account when the request is done (see flush).
    pending: Record<string, string[]>;
    now: number;
    config: Config;
}

export function makeCtx(session: ChatSessionDoc, now: number, config: Config): Ctx {
    return { session: session, out: [], pending: {}, now: now, config: config };
}

export function loadSession(sid: string): ChatSessionDoc | null {
    return store.get("chat", sid);
}

export function saveSession(s: ChatSessionDoc): void {
    store.put("chat", s.sid, s);
}

// Full JID of an account's connection.
export function jidOf(userId: number, resource: string): string {
    return String(userId) + "@" + DOMAIN + "/" + resource;
}

// Queues a stanza for an account. The sender's own connection takes it into the current answer; any other account's
// stanzas are collected and written once by flush, so a request that reaches many accounts reads and writes each of
// them once.
export function deliver(ctx: Ctx, userId: number, xml: string): void {
    if (userId === ctx.session.userId) {
        ctx.out.push(xml);
        return;
    }
    const key = String(userId);
    const list = ctx.pending[key];
    if (list === undefined) {
        ctx.pending[key] = [xml];
    } else {
        list.push(xml);
    }
}

// Writes the collected stanzas into the queues of the accounts that are connected (the others get nothing: nothing is
// stored for an account that is not there). A connection that does not read is not allowed to grow without limit:
// what does not fit is dropped.
export function flush(ctx: Ctx): void {
    const pending = ctx.pending;
    ctx.pending = {};
    for (const key of Object.keys(pending)) {
        const of: { sid: string } | null = store.get("chatOf", key);
        const target = of == null ? null : loadSession(of.sid);
        if (target == null || !target.authed || ctx.now - target.lastSeen > ctx.config.chatSessionSeconds * 1000) {
            continue;
        }
        for (const xml of pending[key]) {
            if (target.queue.length >= MAX_CHAT_QUEUE || target.queueBytes + xml.length > MAX_CHAT_QUEUE_BYTES) {
                break;
            }
            target.queue.push(xml);
            target.queueBytes += xml.length;
        }
        saveSession(target);
    }
}

// An error stanza (tag: iq, message or presence) with one condition.
export function stanzaError(
    tag: string,
    kind: string,
    type: string,
    id: string,
    extra: Record<string, string> = {}
): string {
    const attrs: Record<string, string> = { xmlns: NS_CLIENT, type: "error" };
    if (id !== "") {
        attrs["id"] = id;
    }
    for (const k of Object.keys(extra)) {
        attrs[k] = extra[k];
    }
    const err = element("error", { type: type }, element(kind, { xmlns: NS_STANZAS }));
    return element(tag, attrs, err);
}
