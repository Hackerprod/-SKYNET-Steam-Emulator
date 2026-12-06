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
    // Steam ticket identity of the fake host: setup(appId, key) turns it on for one app (null turns it off);
    // makeTicket builds a ticket from a decimal SteamID64 text, so the id never passes through a script number.
    // Names of the fake SKYNET users by decimal SteamID64 text (null removes one); visible to beSteamUserName only with the ticket opt-in on.
    function beTestSetPersona(steamId: string, name: string | null): void;
    function beTestTicketSetup(appId: number, key: Uint8Array | null, flagOn?: boolean): void;
    function beTestMakeTicket(
        steamId: string,
        appId: number,
        key: Uint8Array,
        issuedAt: number,
        validUntil: number,
        tagged?: boolean
    ): string;
    // The ticket the validation forged (see EncryptedAppTicketForgery): another SteamID cut out of a ticket with client user data.
    function beTestForgedTicket(
        victimSteamId: string,
        appId: number,
        key: Uint8Array,
        issuedAt: number,
        validUntil: number
    ): string;
    function beTestRsaKeyPair(bits?: number): { publicPem: string; privatePem: string };
    function beTestRsaDecrypt(privatePem: string, data: Uint8Array, padding: string): Uint8Array;
}

export {};
