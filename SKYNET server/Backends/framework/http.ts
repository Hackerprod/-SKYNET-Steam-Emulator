// Request and response types, the request wrapper over the host exchange, and the response helpers.

import { failure } from "./errors";

export type HeaderPairs = string[][];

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
    // Percent-decoded value of a query parameter, null when absent.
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

// Sync or async arrow/function returning BackendResponse | Fallthrough | undefined.
export type Handler = (req: BackendRequest) => any;

const HEX_DIGITS = "0123456789abcdef";

function hexValue(c: string): number {
    return HEX_DIGITS.indexOf(c.toLowerCase());
}

// Percent-decoding without regular expressions or decodeURIComponent; malformed escapes stay literal.
export function percentDecode(text: string, plusAsSpace: boolean): string {
    if (!text.includes("%") && !(plusAsSpace && text.includes("+"))) {
        return text;
    }
    const bytes: number[] = [];
    let i = 0;
    while (i < text.length) {
        const c = text.charAt(i);
        if (
            c === "%" &&
            i + 2 < text.length &&
            hexValue(text.charAt(i + 1)) >= 0 &&
            hexValue(text.charAt(i + 2)) >= 0
        ) {
            bytes.push(hexValue(text.charAt(i + 1)) * 16 + hexValue(text.charAt(i + 2)));
            i = i + 3;
        } else if (c === "+" && plusAsSpace) {
            bytes.push(32);
            i = i + 1;
        } else {
            const code = text.charCodeAt(i);
            if (code < 128) {
                bytes.push(code);
            } else {
                for (const b of beUtf8Encode(c)) {
                    bytes.push(b);
                }
            }
            i = i + 1;
        }
    }
    const decoded = beUtf8Decode(new Uint8Array(bytes));
    return decoded == null ? text : decoded;
}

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
    private routeParams: Map<string, string>;
    private textCache: string | null;
    private textLoaded: boolean;
    private queryList: string[][];
    private queryParsed: boolean;

    constructor() {
        const info = beReq();
        this.method = info.method;
        this.host = info.host;
        this.path = info.path;
        this.query = info.query;
        this.session = info.session;
        this.clientIp = info.clientIp;
        this.pid = info.pid;
        this.tls = info.tls;
        this.headerList = info.headers;
        this.body = beReqBody();
        this.routeParams = new Map<string, string>();
        this.textCache = "";
        this.textLoaded = false;
        this.queryList = [];
        this.queryParsed = false;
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
        if (!this.queryParsed) {
            const list: string[][] = [];
            if (this.query.length > 0) {
                for (const part of this.query.split("&")) {
                    if (part.length === 0) {
                        continue;
                    }
                    const eq = part.indexOf("=");
                    if (eq < 0) {
                        list.push([percentDecode(part, true), ""]);
                    } else {
                        list.push([
                            percentDecode(part.substring(0, eq), true),
                            percentDecode(part.substring(eq + 1), true)
                        ]);
                    }
                }
            }
            this.queryList = list;
            this.queryParsed = true;
        }
        for (const pair of this.queryList) {
            if (pair[0] === name) {
                return pair[1];
            }
        }
        return null;
    }

    param(name: string): string {
        const value = this.routeParams.get(name);
        return value == null ? "" : value;
    }

    setParams(params: Map<string, string>): void {
        this.routeParams = params;
    }

    text(): string | null {
        if (!this.textLoaded) {
            this.textCache = beReqText();
            this.textLoaded = true;
        }
        return this.textCache;
    }

    json(): any {
        const text = this.text();
        return text == null ? null : beJsonParse(text);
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
    return hasHeader(headers, "content-type") ? headers : [["Content-Type", contentType]].concat(headers);
}

function respond(status: number, headers: HeaderPairs, body: Uint8Array | null): BackendResponse {
    return { kind: "respond", status: status, headers: headers, body: body };
}

// Response helpers. Date, Content-Length and Connection are set by the relay.
export const res = {
    json: (body: any, status: number = 200, headers: HeaderPairs = []): BackendResponse =>
        respond(
            status,
            withContentType(headers, "application/json; charset=utf-8"),
            beUtf8Encode(JSON.stringify(body))
        ),
    text: (
        body: string,
        status: number = 200,
        contentType: string = "text/plain; charset=utf-8",
        headers: HeaderPairs = []
    ): BackendResponse => respond(status, withContentType(headers, contentType), beUtf8Encode(body)),
    bytes: (body: Uint8Array, contentType: string, status: number = 200, headers: HeaderPairs = []): BackendResponse =>
        respond(status, withContentType(headers, contentType), body),
    // No body and no Content-Type.
    empty: (status: number = 204, headers: HeaderPairs = []): BackendResponse => respond(status, headers, null),
    // Status code with a JSON {"error": message} body.
    status: (status: number, message: string = ""): BackendResponse =>
        respond(
            status,
            [["Content-Type", "application/json; charset=utf-8"]],
            beUtf8Encode(JSON.stringify({ error: message }))
        ),
    notFound: (message: string = "not found"): BackendResponse =>
        respond(
            404,
            [["Content-Type", "application/json; charset=utf-8"]],
            beUtf8Encode(JSON.stringify({ error: message }))
        ),
    // Copy of a response with extra headers appended.
    withHeaders: (response: BackendResponse, extra: HeaderPairs): BackendResponse =>
        respond(response.status, response.headers.concat(extra), response.body)
};

// Hands the request to the real server unchanged.
export function fallthrough(): Fallthrough {
    return { kind: "fallthrough" };
}
