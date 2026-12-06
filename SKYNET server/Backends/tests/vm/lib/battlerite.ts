// Shared helpers of the Battlerite suites: requests through the module's handle(), schema checks, logins.
import { crypto, enc, json } from "../../../framework/backend";
import { check, eq, must } from "./check";
import type { Decision } from "./check";
import { requestErrors, responseErrors } from "./schema";

export const API = "api.battlerite.net";

// The module's handle(), given by the suite (this file is compiled into every suite, the module is not).
let entry: () => Promise<boolean> = async () => false;

export function useEntry(handle: () => Promise<boolean>): void {
    entry = handle;
}

// A request to any host the module claims.
export async function sendTo(
    host: string,
    method: string,
    path: string,
    headers: string[][] = [],
    body: string = "",
    query: string = ""
): Promise<Decision> {
    beTestSetRequest(method, host, path, query, headers, new TextEncoder().encode(body));
    await entry();
    return beTestDecision();
}

export async function send(
    method: string,
    path: string,
    headers: string[][] = [],
    body: string = "",
    query: string = ""
): Promise<Decision> {
    return sendTo(API, method, path, headers, body, query);
}

export function parsed(d: Decision): any {
    return json.parse(must(beUtf8Decode(must(d.body))));
}

// The documents of a CR-terminated stream (the login answer).
export function parsedStream(d: Decision): any[] {
    const text = must(beUtf8Decode(must(d.body)));
    const docs: any[] = [];
    for (const part of text.split("\r")) {
        if (part.length > 0) {
            docs.push(json.parse(part));
        }
    }
    return docs;
}

export function headerValue(d: Decision, name: string): string | null {
    const wanted = name.toLowerCase();
    for (const pair of d.headers) {
        if (pair[0].toLowerCase() === wanted) {
            return pair[1];
        }
    }
    return null;
}

export function bearer(token: string): string[][] {
    return [["Authorization", "Bearer " + token]];
}

// The ticket key: base64 of random bytes (the module checks its shape only).
export function ticketKey(bytes: number = 24): string {
    return enc.base64(crypto.randomBytes(bytes));
}

export interface LoggedIn {
    userId: number;
    sessionId: string;
    refreshToken: string;
}

export function loginBody(key: string = ticketKey()): string {
    return json.stringify({ key: key });
}

// A login as the game does it; checks request and response against the schema when `verify` is set.
export async function login(
    extraHeaders: string[][] = [],
    verify: boolean = false,
    key: string = ticketKey()
): Promise<LoggedIn> {
    const body = loginBody(key);
    if (verify) {
        const reqErrors = requestErrors("POST", "/auth/steam-async/v1", json.parse(body));
        check("login request conforms to SteamAuthRequest", reqErrors.length === 0, reqErrors.join("; "));
    }
    const d = await send("POST", "/auth/steam-async/v1", extraHeaders, body);
    eq("login status", d.status, 200);
    const docs = parsedStream(d);
    eq("login answer is two documents", docs.length, 2);
    const doc = docs[1];
    if (verify) {
        const errors = responseErrors("POST", "/auth/steam-async/v1", { ...docs[0], ...doc });
        check("login response conforms to SteamAuthResponse", errors.length === 0, errors.join("; "));
    }
    return { userId: doc.userId, sessionId: doc.sessionID, refreshToken: doc.refreshToken };
}

// An application error: JSON {code, message} with code = the HTTP status.
export function expectError(name: string, d: Decision, status: number): void {
    eq(`${name}: HTTP status`, d.status, status);
    const doc = d.body == null ? null : json.parse(must(beUtf8Decode(d.body)));
    check(`${name}: {code, message} body`, doc != null && Object.keys(doc).join(",") === "code,message");
    if (doc != null) {
        eq(`${name}: code in body`, doc.code, status);
    }
}

// The gateway's plain-text 401.
export function expectUnauthorized(name: string, d: Decision): void {
    eq(`${name}: HTTP status`, d.status, 401);
    eq(`${name}: text body`, must(beUtf8Decode(must(d.body))), "Credentials are required to access this resource.");
    eq(`${name}: content type`, headerValue(d, "Content-Type"), "text/plain");
    eq(`${name}: WWW-Authenticate`, headerValue(d, "WWW-Authenticate"), 'Token, Bearer realm="realm"');
}

export function expectNotFound(name: string, d: Decision): void {
    eq(`${name}: HTTP status`, d.status, 404);
    eq(`${name}: html body`, must(beUtf8Decode(must(d.body))), "404 - File not found");
    eq(`${name}: content type`, headerValue(d, "Content-Type"), "text/html");
}

export function sha256Hex(text: string): string {
    return enc.hex(crypto.sha256(enc.utf8(text)));
}
