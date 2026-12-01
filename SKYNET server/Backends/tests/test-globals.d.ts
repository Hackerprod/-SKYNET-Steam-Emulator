// Host functions that exist only in tools/vm-harness (never registered by the server).
declare global {
    function beTestSetRequest(
        method: string,
        host: string,
        path: string,
        query: string,
        headers: string[][],
        body: Uint8Array
    ): void;
    function beTestDecision(): { kind: string; status: number; headers: string[][]; body: Uint8Array | null };
    function beTestLogs(): string[];
    function beTestSetWsEvent(
        kind: string,
        connId: number,
        binary?: boolean,
        text?: string | null,
        bytes?: Uint8Array | null,
        code?: number,
        reason?: string,
        clean?: boolean
    ): void;
    function beTestWsEnd(): void;
    function beTestWsResult(): {
        decision: string;
        sends: { binary: boolean; text: string | null; bytes: Uint8Array | null }[];
        closeCode: number | null;
        closeReason: string;
        faults: string[];
    };
    function beTestRsaKeyPair(bits?: number): { publicPem: string; privatePem: string };
    function beTestRsaDecrypt(privatePem: string, data: Uint8Array, padding: string): Uint8Array;
}

export {};
