// Route registration and dispatch. Matching works on path segments only (split("/")), no regular expressions.
import { failure, isFailure } from "./errors";
import { BackendRequest, Handler, HttpRequest, fallthrough, percentDecode, res } from "./http";

interface Route {
    method: string;
    segments: string[];
    handler: Handler;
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

function splitPath(path: string): string[] {
    const decoded: string[] = [];
    for (const part of trimTrailingSlash(path).split("/")) {
        decoded.push(percentDecode(part, false));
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
    private routes: Route[];
    private before: Before[];

    constructor() {
        this.routes = [];
        this.before = [];
    }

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
}

export function backend(): App {
    return new App();
}
