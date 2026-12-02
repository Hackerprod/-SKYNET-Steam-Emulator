// Request and response types, the request wrapper over the host exchange, and the response helpers.

import { enc } from "./crypto";
import { failure } from "./errors";
import { json } from "./json";

export type HeaderPairs = [string, string][];

export interface BackendRequest {
    readonly method: string;
    readonly host: string;
    readonly path: string;
    readonly query: string;
    readonly session: string;
    readonly clientIp: string;
    readonly pid: number;
    readonly tls: boolean;
    // As sent: still content-encoded, de-chunked.
    readonly body: Uint8Array;
    // Case-insensitive lookup, first value, null when absent.
    header(name: string): string | null;
    headers(): HeaderPairs;
    // First value of a query parameter, decoded as application/x-www-form-urlencoded ('+' is a space, a malformed
    // escape stays literal, bytes that are not UTF-8 become U+FFFD); null when absent.
    queryParam(name: string): string | null;
    // Route parameter (":name" or "*name"), "" when absent.
    param(name: string): string;
    // Body decoded per Content-Encoding (gzip, deflate, br) as UTF-8; null when the encoding is unsupported or the data is corrupt.
    text(): string | null;
    // Parsed body; null when the body is not valid JSON (and for the JSON text "null").
    json(): any;
    // Parsed body; throws failure(400, "invalid JSON body") when json() is null, so a handler needs one line.
    jsonOrFail(): any;
}

export interface BackendResponse {
    kind: string; // "respond"
    status: number;
    headers: HeaderPairs;
    body: Uint8Array | null;
}

export interface Fallthrough {
    kind: string; // "fallthrough"
}

export type HandlerResult = BackendResponse | Fallthrough;

// Sync or async: a response, or fallthrough() to hand the request to the real server.
export type Handler = (req: BackendRequest) => HandlerResult | Promise<HandlerResult>;

// A guard runs before routing: a response or fallthrough() ends dispatch, null or undefined continues.
export type Guard = (
    req: BackendRequest
) => HandlerResult | null | undefined | Promise<HandlerResult | null | undefined>;

export class HttpRequest implements BackendRequest {
    method: string;
    host: string;
    path: string;
    query: string;
    session: string;
    clientIp: string;
    pid: number;
    tls: boolean;
    body: Uint8Array;
    private headerList: HeaderPairs;
    private routeParams: Map<string, string> = new Map<string, string>();
    // Absent until text() reads the body; null when the body cannot be decoded.
    private textCache: string | null | undefined;
    private params: URLSearchParams;

    constructor() {
        const info = beReq();
        this.method = info.method;
        this.host = info.host;
        this.path = info.path;
        this.query = info.query;
        this.params = new URLSearchParams(info.query);
        this.session = info.session;
        this.clientIp = info.clientIp;
        this.pid = info.pid;
        this.tls = info.tls;
        this.headerList = info.headers;
        this.body = beReqBody();
    }

    header(name: string): string | null {
        const wanted = name.toLowerCase();
        for (const pair of this.headerList) {
            if (pair[0].toLowerCase() === wanted) {
                return pair[1];
            }
        }
        return null;
    }

    headers(): HeaderPairs {
        return this.headerList;
    }

    queryParam(name: string): string | null {
        return this.params.get(name);
    }

    param(name: string): string {
        const value = this.routeParams.get(name);
        return value == null ? "" : value;
    }

    setParams(params: Map<string, string>): void {
        this.routeParams = params;
    }

    text(): string | null {
        const cached = this.textCache;
        if (cached !== undefined) {
            return cached;
        }
        const text = beReqText();
        this.textCache = text;
        return text;
    }

    json(): any {
        const text = this.text();
        return text == null ? null : json.parse(text);
    }

    jsonOrFail(): any {
        const value = this.json();
        if (value == null) {
            throw failure(400, "invalid JSON body");
        }
        return value;
    }
}

function hasHeader(headers: HeaderPairs, name: string): boolean {
    const wanted = name.toLowerCase();
    for (const pair of headers) {
        if (pair[0].toLowerCase() === wanted) {
            return true;
        }
    }
    return false;
}

// Adds a Content-Type unless the module already supplied one.
function withContentType(headers: HeaderPairs, contentType: string): HeaderPairs {
    if (hasHeader(headers, "content-type")) {
        return headers;
    }
    const withType: HeaderPairs = [["Content-Type", contentType]];
    return withType.concat(headers);
}

function respond(status: number, headers: HeaderPairs, body: Uint8Array | null): BackendResponse {
    return { kind: "respond", status: status, headers: headers, body: body };
}

// Response helpers. Date, Content-Length and Connection are set by the relay.
export const res = {
    json: (body: any, status: number = 200, headers: HeaderPairs = []): BackendResponse =>
        respond(status, withContentType(headers, "application/json; charset=utf-8"), enc.utf8(JSON.stringify(body))),
    text: (
        body: string,
        status: number = 200,
        contentType: string = "text/plain; charset=utf-8",
        headers: HeaderPairs = []
    ): BackendResponse => respond(status, withContentType(headers, contentType), enc.utf8(body)),
    bytes: (body: Uint8Array, contentType: string, status: number = 200, headers: HeaderPairs = []): BackendResponse =>
        respond(status, withContentType(headers, contentType), body),
    // No body and no Content-Type.
    empty: (status: number = 204, headers: HeaderPairs = []): BackendResponse => respond(status, headers, null),
    // Status code with a JSON {"error": message} body.
    status: (status: number, message: string = ""): BackendResponse =>
        respond(
            status,
            [["Content-Type", "application/json; charset=utf-8"]],
            enc.utf8(JSON.stringify({ error: message }))
        ),
    notFound: (message: string = "not found"): BackendResponse =>
        respond(
            404,
            [["Content-Type", "application/json; charset=utf-8"]],
            enc.utf8(JSON.stringify({ error: message }))
        ),
    // Copy of a response with extra headers appended.
    withHeaders: (response: BackendResponse, extra: HeaderPairs): BackendResponse =>
        respond(response.status, response.headers.concat(extra), response.body)
};

// Hands the request to the real server unchanged.
export function fallthrough(): Fallthrough {
    return { kind: "fallthrough" };
}
