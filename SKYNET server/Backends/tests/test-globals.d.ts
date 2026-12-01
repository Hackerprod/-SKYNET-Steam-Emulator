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
    function beTestRsaKeyPair(bits?: number): { publicPem: string; privatePem: string };
    function beTestRsaDecrypt(privatePem: string, data: Uint8Array, padding: string): Uint8Array;
}

export {};
