// WebSocket connections of a module: the connection object handed to handlers, the registry that maps host events to
// it, and the delivery of message and close events. Routing of the upgrade request lives in router.ts.
import { enc } from "./crypto";
import { BackendRequest } from "./http";

export interface WsMessage {
    // The text of a text frame, null for a binary frame.
    readonly text: string | null;
    // The bytes of a binary frame, null for a text frame.
    readonly bytes: Uint8Array | null;
    readonly isText: boolean;
    // Payload size in bytes.
    readonly size: number;
}

export interface WsClose {
    // The close code received (1005 when the peer sent none, 1006 when the connection ended without a Close frame).
    readonly code: number;
    readonly reason: string;
    // A Close frame exchange happened.
    readonly clean: boolean;
}

// Handlers are properties holding functions (not methods) so that the runtime compiles object literals of this type.
//   open     return nothing to accept the connection; return res.* to answer the upgrade request with that HTTP response
//            (a thrown failure does the same); return fallthrough() to hand the connection to the real server
//   message  one call per complete message; the return value is ignored (async is allowed)
//   close    the connection ended (by either side); frames sent here are dropped
export interface WsHandlers {
    open?: (c: WsConn) => any;
    message?: (c: WsConn, m: WsMessage) => any;
    close?: (c: WsConn, info: WsClose) => any;
}

export class WsConn {
    // Unique for the lifetime of the server process.
    id: number;
    // The upgrade request: path, query, headers, route parameters, session, client address.
    req: BackendRequest;
    // Per-connection state; starts as {} and is dropped when the connection closes.
    data: any = {};
    handlers: WsHandlers;

    constructor(id: number, req: BackendRequest, handlers: WsHandlers) {
        this.id = id;
        this.req = req;
        this.handlers = handlers;
    }

    // Queued; frames are written in call order after the handler returns.
    send(text: string): void {
        beWsSend(text);
    }

    sendBinary(bytes: Uint8Array): void {
        beWsSendBinary(bytes);
    }

    // Queued after the frames sent so far; nothing may be sent after it in the same event.
    close(code: number = 1000, reason: string = ""): void {
        beWsClose(code, reason);
    }
}

const conns = new Map<number, WsConn>();

export function wsAttach(id: number, req: BackendRequest, handlers: WsHandlers): WsConn {
    const conn = new WsConn(id, req, handlers);
    conns.set(id, conn);
    return conn;
}

export function wsDetach(id: number): void {
    conns.delete(id);
}

// Delivers a message or close event to the connection it belongs to. Returns false for an unknown connection (state
// is lost when the module is rebuilt) and for other event kinds.
export async function wsDeliver(ev: any): Promise<boolean> {
    const conn = conns.get(ev.connId);
    if (conn == null) {
        return false;
    }
    if (ev.kind === "message") {
        const handler = conn.handlers.message;
        if (handler != null) {
            const text = ev.text;
            const bytes = ev.bytes;
            const message: WsMessage = {
                text: text,
                bytes: bytes,
                isText: text != null,
                size: text != null ? enc.utf8(text).length : bytes == null ? 0 : bytes.length
            };
            await handler(conn, message);
        }
        return true;
    }
    if (ev.kind === "close") {
        conns.delete(ev.connId);
        const handler = conn.handlers.close;
        if (handler != null) {
            const info: WsClose = { code: ev.code, reason: ev.reason, clean: ev.clean };
            await handler(conn, info);
        }
        return true;
    }
    return false;
}
