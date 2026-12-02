// Route registration and dispatch. Matching works on path segments only (split("/")), no regular expressions.
import { failure, isFailure } from "./errors";
import { BackendRequest, Handler, HttpRequest, fallthrough, res } from "./http";
import { WsHandlers, wsAttach, wsDeliver, wsDetach } from "./ws";

interface Route {
    method: string;
    segments: string[];
    handler: Handler;
}

interface WsRoute {
    segments: string[];
    handlers: WsHandlers;
}

type Before = (req: BackendRequest) => any;

function trimTrailingSlash(path: string): string {
    return path.length > 1 && path.endsWith("/") ? path.substring(0, path.length - 1) : path;
}

// Matches decoded path segments against a pattern. Returns the captured parameters or null.
//   ":name"  one segment          "*name" or "*"  the rest of the path (possibly empty), must be last
//   other    literal, exact (case-sensitive) match
export function matchSegments(pattern: string[], path: string[]): Map<string, string> | null {
    const params = new Map<string, string>();
    for (let i = 0; i < pattern.length; i++) {
        const seg = pattern[i];
        if (seg.startsWith("*")) {
            if (seg.length > 1) {
                params.set(seg.substring(1), path.slice(i).join("/"));
            }
            return params;
        }
        if (i >= path.length) {
            return null;
        }
        if (seg.startsWith(":")) {
            params.set(seg.substring(1), path[i]);
        } else if (seg !== path[i]) {
            return null;
        }
    }
    return pattern.length === path.length ? params : null;
}

// A malformed escape (a lone or truncated %, bytes that are not UTF-8) cannot be decoded: the request is a 400.
function decodeSegment(part: string): string {
    try {
        return decodeURIComponent(part);
    } catch (_e) {
        throw failure(400, "malformed percent-encoding in the path");
    }
}

function splitPath(path: string): string[] {
    const decoded: string[] = [];
    for (const part of trimTrailingSlash(path).split("/")) {
        decoded.push(decodeSegment(part));
    }
    return decoded;
}

// Turns a handler result into the single host decision. Returns true when a response was sent.
function applyResult(result: any): boolean {
    if (result == null || result.kind === "fallthrough") {
        beFallthrough();
        return false;
    }
    if (result.kind === "respond") {
        beRespond(result.status, result.headers, result.body);
        return true;
    }
    throw failure(500, "handler returned an unsupported value");
}

export class App {
    private routes: Route[] = [];
    private wsRoutes: WsRoute[] = [];
    private before: Before[] = [];

    // method "*" matches any method; pattern "/a/:id/b" or "/files/*rest".
    route(method: string, pattern: string, handler: Handler): App {
        this.routes.push({ method: method.toUpperCase(), segments: splitPath(pattern), handler: handler });
        return this;
    }

    get(pattern: string, handler: Handler): App {
        return this.route("GET", pattern, handler);
    }

    post(pattern: string, handler: Handler): App {
        return this.route("POST", pattern, handler);
    }

    put(pattern: string, handler: Handler): App {
        return this.route("PUT", pattern, handler);
    }

    del(pattern: string, handler: Handler): App {
        return this.route("DELETE", pattern, handler);
    }

    head(pattern: string, handler: Handler): App {
        return this.route("HEAD", pattern, handler);
    }

    any(pattern: string, handler: Handler): App {
        return this.route("*", pattern, handler);
    }

    // WebSocket route (the upgrade request is a GET); the pattern follows the same rules as the HTTP routes.
    ws(pattern: string, handlers: WsHandlers): App {
        this.wsRoutes.push({ segments: splitPath(pattern), handlers: handlers });
        return this;
    }

    // Runs before routing. A returned response (or fallthrough) ends dispatch; null/undefined continues.
    use(before: Before): App {
        this.before.push(before);
        return this;
    }

    // Answers the current exchange: first matching route in registration order; no match forwards the request.
    async dispatch(): Promise<boolean> {
        const req = new HttpRequest();
        try {
            for (const guard of this.before) {
                const early: any = await guard(req);
                if (early != null) {
                    return applyResult(early);
                }
            }
            const pathSegments = splitPath(req.path);
            const method = req.method.toUpperCase();
            for (const route of this.routes) {
                if (route.method !== "*" && route.method !== method) {
                    continue;
                }
                const params = matchSegments(route.segments, pathSegments);
                if (params == null) {
                    continue;
                }
                req.setParams(params);
                const result: any = await route.handler(req);
                return applyResult(result);
            }
            return applyResult(fallthrough());
        } catch (e) {
            if (isFailure(e)) {
                const f: any = e;
                return applyResult(res.status(f.status, f.message));
            }
            throw e;
        }
    }

    // Handles the current WebSocket event. An upgrade request runs the guards added with use() and takes the first
    // matching ws route; later messages and the close go to the connection that route accepted. Returns true when the
    // event was handled. An upgrade without a matching route is forwarded.
    async dispatchWs(): Promise<boolean> {
        const ev: any = beWsEvent();
        if (ev.kind !== "open") {
            return await wsDeliver(ev);
        }
        const req = new HttpRequest();
        try {
            for (const guard of this.before) {
                const early: any = await guard(req);
                if (early != null) {
                    return applyResult(early);
                }
            }
            const pathSegments = splitPath(req.path);
            for (const route of this.wsRoutes) {
                const params = matchSegments(route.segments, pathSegments);
                if (params == null) {
                    continue;
                }
                req.setParams(params);
                const conn = wsAttach(ev.connId, req, route.handlers);
                try {
                    const opener = route.handlers.open;
                    const result: any = opener == null ? null : await opener(conn);
                    if (result != null) {
                        wsDetach(ev.connId);
                        return applyResult(result);
                    }
                } catch (e) {
                    wsDetach(ev.connId);
                    throw e;
                }
                beWsAccept();
                return true;
            }
            return applyResult(fallthrough());
        } catch (e) {
            if (isFailure(e)) {
                const f: any = e;
                return applyResult(res.status(f.status, f.message));
            }
            throw e;
        }
    }
}

export function backend(): App {
    return new App();
}
