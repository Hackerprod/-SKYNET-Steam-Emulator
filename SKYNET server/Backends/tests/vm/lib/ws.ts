// Drives WebSocket events through an App against the fake host and reports what the module did.
import { must } from "./check";

// The WebSocket entry point under test: () => app.dispatchWs(), or a module's handleWs.
export type WsEntry = () => Promise<boolean>;

export interface WsResult {
    // The value dispatchWs returned
    handled: boolean;
    // "accept", "respond", "fallthrough" or "none"
    decision: string;
    // Respond only
    status: number;
    sends: { binary: boolean; text: string | null; bytes: Uint8Array | null }[];
    closeCode: number | null;
    closeReason: string;
    faults: string[];
}

function result(handled: boolean): WsResult {
    const raw = beTestWsResult();
    const d = beTestDecision();
    return {
        handled: handled,
        decision: raw.decision,
        status: d.status,
        sends: raw.sends,
        closeCode: raw.closeCode,
        closeReason: raw.closeReason,
        faults: raw.faults
    };
}

// Upgrade request plus open event of connection connId.
export async function wsOpen(
    entry: WsEntry,
    connId: number,
    path: string,
    query: string = "",
    headers: string[][] = [],
    host: string = "ws.example.test"
): Promise<WsResult> {
    beTestSetRequest("GET", host, path, query, headers, new TextEncoder().encode(""));
    beTestSetWsEvent("open", connId);
    const handled = await entry();
    return result(handled);
}

export async function wsText(entry: WsEntry, connId: number, text: string): Promise<WsResult> {
    beTestSetWsEvent("message", connId, false, text);
    const handled = await entry();
    return result(handled);
}

export async function wsBinary(entry: WsEntry, connId: number, bytes: Uint8Array): Promise<WsResult> {
    beTestSetWsEvent("message", connId, true, null, bytes);
    const handled = await entry();
    return result(handled);
}

export async function wsClosed(
    entry: WsEntry,
    connId: number,
    code: number = 1000,
    reason: string = "",
    clean: boolean = true
): Promise<WsResult> {
    beTestSetWsEvent("close", connId, false, null, null, code, reason, clean);
    const handled = await entry();
    return result(handled);
}

// The text of the n-th frame the module sent.
export function sentText(r: WsResult, n: number): string {
    return must(r.sends[n].text);
}

export function sentTexts(r: WsResult): string[] {
    const all: string[] = [];
    for (const s of r.sends) {
        all.push(s.text == null ? "<binary>" : s.text);
    }
    return all;
}
