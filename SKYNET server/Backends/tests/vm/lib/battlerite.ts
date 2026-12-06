// Shared helpers of the Battlerite suites: requests through the module's handle(), schema checks, logins.
import { crypto, enc, json } from "../../../framework/backend";
import { check, eq, must } from "./check";
import type { Decision } from "./check";
import { baseResponseErrors, requestErrors, responseErrors } from "./schema";

export const API = "api.battlerite.net";

// The module's handle(), given by the suite (this file is compiled into every suite, the module is not).
let entry: () => Promise<boolean> = async () => false;

export function useEntry(handle: () => Promise<boolean>): void {
    entry = handle;
}

export async function send(
    method: string,
    path: string,
    headers: string[][] = [],
    body: string = "",
    query: string = ""
): Promise<Decision> {
    beTestSetRequest(method, API, path, query, headers, new TextEncoder().encode(body));
    await entry();
    return beTestDecision();
}

export function parsed(d: Decision): any {
    return json.parse(must(beUtf8Decode(must(d.body))));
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
    const doc = parsed(d);
    if (verify) {
        const errors = responseErrors("POST", "/auth/steam-async/v1", doc);
        check("login response conforms to SteamAuthResponse", errors.length === 0, errors.join("; "));
    }
    return { userId: doc.userID, sessionId: doc.sessionID, refreshToken: doc.refreshToken };
}

export function expectError(name: string, d: Decision, status: number): void {
    eq(`${name}: HTTP status`, d.status, status);
    const doc = d.body == null ? null : json.parse(must(beUtf8Decode(d.body)));
    const errors = baseResponseErrors(doc);
    check(`${name}: BaseResponse-shaped body`, errors.length === 0, errors.join("; "));
    if (doc != null) {
        eq(`${name}: status in body`, doc.status, status);
    }
}

export function sha256Hex(text: string): string {
    return enc.hex(crypto.sha256(enc.utf8(text)));
}
