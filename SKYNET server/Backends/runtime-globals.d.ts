// Host functions of the backend module runtime. Every `be*` name declared here must be registered by the server
// host with RegisterHostFunction("be", ...); tools/verify-host-functions.ps1 compares both lists.
//
// Value rules at the host boundary:
// - integers arrive as Int32 (or Int64 when they do not fit), fractions as Float64, absent values as null
// - byte arrays alias the host buffer and must be treated as read-only
// - invalid input data (malformed base64 or hex text, bytes that are not UTF-8, a key RSA cannot use, a request body
//   with a corrupt or unsupported Content-Encoding) makes a host function return null and nothing else, so the handler
//   can answer 400 itself. A failure of the environment (an I/O or database error) throws Error("Host function
//   failed") into the script, where try/catch can handle it; uncaught, the request is answered with HTTP 500. Any
//   other failure (an argument of the wrong type, a call in the wrong state) is a bug: the script cannot catch it
// - only framework/ may call these functions; modules use the framework API

declare global {
    // Standard runtime global: UTF-8 encoding of a string.
    class TextEncoder {
        encode(text?: string): Uint8Array;
    }

    // WHATWG URLSearchParams (query parsing). keys/values/entries return snapshot arrays, not live iterators.
    interface URLSearchParams {
        readonly size: number;
        append(name: string, value: string): void;
        delete(name: string, value?: string): void;
        get(name: string): string | null;
        getAll(name: string): string[];
        has(name: string, value?: string): boolean;
        set(name: string, value: string): void;
        sort(): void;
        toString(): string;
        forEach(callback: (value: string, key: string, parent: URLSearchParams) => void): void;
        keys(): string[];
        values(): string[];
        entries(): [string, string][];
    }
    const URLSearchParams: {
        new (init?: string | readonly (readonly [string, string])[] | URLSearchParams): URLSearchParams;
    };

    interface BeRequestInfo {
        method: string;
        host: string;
        path: string;
        query: string;
        headers: [string, string][];
        session: string;
        clientIp: string;
        pid: number;
        tls: boolean;
    }

    // The WebSocket event being handled (valid only inside handleWs).
    interface BeWsEvent {
        kind: string; // "open" | "message" | "close"
        connId: number;
        binary: boolean; // message: the frame was binary
        text: string | null; // message: text frame
        bytes: Uint8Array | null; // message: binary frame
        code: number; // close: received or assigned close code (1005 none, 1006 abnormal)
        reason: string; // close
        clean: boolean; // close: a Close frame exchange happened
    }

    interface BeDbRow {
        id: string;
        value: unknown;
    }

    // Exchange (valid only while a request is being handled)
    function beReq(): BeRequestInfo;
    function beReqBody(): Uint8Array;
    function beReqText(): string | null;

    // Decision (the last call wins; no call means the request is forwarded unchanged)
    function beRespond(status: number, headers: [string, string][], body: Uint8Array | null): void;
    function beFallthrough(): void;

    // WebSocket (valid only while a WebSocket event is handled). beWsAccept is the decision of an `open` event, next to
    // beRespond and beFallthrough (the last decision call wins). Frames are sent in call order after the handler returns;
    // beWsClose is queued after them and a send or close after it is a host fault.
    function beWsEvent(): BeWsEvent;
    function beWsAccept(): void;
    function beWsSend(text: string): void;
    function beWsSendBinary(bytes: Uint8Array): void;
    function beWsClose(code: number, reason: string): void;

    // Data
    function beUtf8Decode(bytes: Uint8Array): string | null;
    function beBase64Encode(bytes: Uint8Array, urlSafe: boolean): string;
    function beBase64Decode(text: string): Uint8Array | null;
    function beHexEncode(bytes: Uint8Array): string;
    function beHexDecode(text: string): Uint8Array | null;

    // Crypto
    function beSha256(bytes: Uint8Array): Uint8Array;
    function beHmacSha256(key: Uint8Array, data: Uint8Array): Uint8Array;
    function beRandomBytes(count: number): Uint8Array;
    function beRsaEncrypt(publicKeyPem: string, data: Uint8Array, padding: string): Uint8Array | null;

    // Steam identity. beSteamTicketsEnabled: the module's manifest sets encryptedAppTickets (the flag alone: with no readable key every
    // ticket is simply refused). beSteamTicket decodes a base64 encrypted app ticket for one of the module's apps with that key
    // (the module never sees it): null for anything invalid, damaged, expired, of another app, or without the opt-in.
    // steamId is the SteamID64 as decimal text (never a number); times are Unix seconds; ticketId is hex, stable for one ticket.
    function beSteamTicketsEnabled(): boolean;
    function beSteamTicket(
        appId: number,
        ticketBase64: string
    ): { steamId: string; appId: number; issuedAt: number; validUntil: number; ticketId: string } | null;
    // The display name of the SKYNET user that owns a SteamID64 (decimal text): the name only, null for an unknown user, an invalid id
    // or a module without the ticket opt-in.
    function beSteamUserName(steamId: string): string | null;

    // Storage (per module, durable)
    function beDbGet(collection: string, id: string): unknown;
    function beDbPut(collection: string, id: string, value: unknown): void;
    function beDbDelete(collection: string, id: string): boolean;
    function beDbList(collection: string, prefix: string, limit: number): BeDbRow[];

    // Fixtures (files under the module's fixtures folder)
    function beFixtureExists(path: string): boolean;
    function beFixtureBytes(path: string): Uint8Array;

    // Log
    function beLog(level: string, message: string): void;
}

export {};
