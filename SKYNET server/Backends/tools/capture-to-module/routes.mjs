// Turns captured exchanges into routes: one per distinct (host, method, path template), with path parameters for
// segments that look like ids, and a list of response variants when the same route answered differently.
import { createHash } from "node:crypto";
import { TextDecoder } from "node:util";
import { headerValue } from "./capture.mjs";

const HOP_BY_HOP = new Set([
    "connection",
    "keep-alive",
    "proxy-authenticate",
    "proxy-authorization",
    "proxy-connection",
    "te",
    "trailer",
    "transfer-encoding",
    "upgrade"
]);

// Set by the relay, or describing an encoding that was undone when the fixture was written.
const RELAY_SET = new Set(["date", "content-length"]);

// Credentials of the captured session: never replayed.
const SESSION_HEADERS = new Set(["set-cookie", "set-cookie2"]);

// CDN and edge telemetry that carries no behaviour.
const EDGE_NOISE = new Set([
    "age",
    "alt-svc",
    "cf-cache-status",
    "cf-ray",
    "nel",
    "report-to",
    "server",
    "server-timing",
    "via",
    "x-cache",
    "x-amz-cf-id",
    "x-amz-cf-pop",
    "x-request-id"
]);

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const NUMERIC = /^\d+$/;
const LONG_HEX = /^[0-9a-f]{16,}$/i;

export const MAX_VARIANTS = 24;

export function sha256Hex(data) {
    return createHash("sha256").update(data).digest("hex");
}

function isIdLike(segment) {
    return UUID.test(segment) || NUMERIC.test(segment) || LONG_HEX.test(segment);
}

function trimSlash(p) {
    return p.length > 1 && p.endsWith("/") ? p.substring(0, p.length - 1) : p;
}

// Host pattern list: "a.example,*.cdn.example,!skip.example". Exact names or "*.suffix" (at least one extra label).
export function hostMatcher(spec) {
    if (spec == null || spec.trim() === "") {
        return () => true;
    }
    const include = [];
    const exclude = [];
    for (const raw of spec.split(",")) {
        const item = raw.trim().toLowerCase();
        if (item === "") {
            continue;
        }
        (item.startsWith("!") ? exclude : include).push(item.startsWith("!") ? item.substring(1) : item);
    }
    const matches = (pattern, host) =>
        pattern.startsWith("*.")
            ? host.endsWith(pattern.substring(1)) && host.length > pattern.length - 1
            : host === pattern;
    return (host) =>
        (include.length === 0 || include.some((p) => matches(p, host))) && !exclude.some((p) => matches(p, host));
}

// Headers to replay: returns { content type, other headers, dropped names }.
export function replayHeaders(headers, keepContentEncoding) {
    let contentType = "";
    const kept = [];
    const dropped = [];
    for (const pair of headers) {
        const name = pair[0];
        const lower = name.toLowerCase();
        if (lower === "content-type") {
            if (contentType === "") {
                contentType = pair[1];
            }
            continue;
        }
        if (lower === "content-encoding" && keepContentEncoding) {
            kept.push([name, pair[1]]);
            continue;
        }
        if (lower === "content-encoding" || HOP_BY_HOP.has(lower) || RELAY_SET.has(lower) || EDGE_NOISE.has(lower)) {
            continue;
        }
        if (SESSION_HEADERS.has(lower)) {
            dropped.push(name);
            continue;
        }
        kept.push([name, pair[1]]);
    }
    return { contentType, headers: kept, dropped };
}

function safeDecode(segment) {
    try {
        return decodeURIComponent(segment);
    } catch {
        return segment;
    }
}

// Builds the path templates of one host+method group. Returns Map(path -> { template, params: { name: value } }).
function templatesFor(paths) {
    const shapes = new Map();
    for (const p of paths) {
        const segments = trimSlash(p).split("/");
        const shape = segments.map((s) => (isIdLike(s) ? "\0" : s)).join("/");
        let entry = shapes.get(shape);
        if (entry == null) {
            entry = [];
            shapes.set(shape, entry);
        }
        entry.push({ path: p, segments });
    }
    const out = new Map();
    for (const group of shapes.values()) {
        const count = group[0].segments.length;
        const varying = [];
        for (let i = 0; i < count; i++) {
            if (isIdLike(group[0].segments[i]) && new Set(group.map((g) => g.segments[i])).size > 1) {
                varying.push(i);
            }
        }
        for (const member of group) {
            const params = {};
            const segments = member.segments.slice();
            varying.forEach((position, index) => {
                const name = index === 0 ? "id" : `id${index + 1}`;
                params[name] = safeDecode(member.segments[position]);
                segments[position] = `:${name}`;
            });
            out.set(member.path, { template: segments.join("/"), params });
        }
    }
    return out;
}

function fixtureExtension(contentType, data) {
    const type = contentType.split(";")[0].trim().toLowerCase();
    let utf8 = true;
    try {
        new TextDecoder("utf-8", { fatal: true }).decode(data);
    } catch {
        utf8 = false;
    }
    if (!utf8) {
        return "bin";
    }
    if (type === "application/json" || type.endsWith("+json")) {
        return "json";
    }
    if (type === "text/html") {
        return "html";
    }
    if (type === "text/css") {
        return "css";
    }
    if (type.endsWith("/xml") || type.endsWith("+xml")) {
        return "xml";
    }
    return type.startsWith("text/") || type.includes("javascript") || type.includes("yaml") ? "txt" : "bin";
}

function slugOf(method, template) {
    const words = template
        .toLowerCase()
        .split("/")
        .filter((s) => s !== "" && !s.startsWith(":"))
        .join("-")
        .replace(/[^a-z0-9]+/g, "-")
        .replace(/^-+|-+$/g, "")
        .substring(0, 48)
        .replace(/-+$/g, "");
    return `${method.toLowerCase()}-${words === "" ? "root" : words}`;
}

// Returns { hosts, routes, skipped }.
//   routes: [{ host, method, template, observed, variants: [Variant], dimensions, last, ... }]
export function buildRoutes(exchanges, { hostFilter } = {}) {
    const wanted = hostMatcher(hostFilter);
    const skipped = [];
    const usable = [];
    for (const ex of exchanges) {
        if (!wanted(ex.host)) {
            skipped.push({ kind: "filtered", host: ex.host, detail: `${ex.method} ${ex.path} (host not selected)` });
            continue;
        }
        if (ex.status === 304) {
            continue;
        }
        if (!ex.resBodyComplete) {
            skipped.push({
                kind: "truncated",
                host: ex.host,
                detail: `${ex.method} ${ex.path} (response body was not captured in full)`
            });
            continue;
        }
        const path = trimSlash(ex.path === "" ? "/" : ex.path);
        const segments = path.split("/");
        if (segments.some((s) => s.startsWith(":") || s.startsWith("*"))) {
            skipped.push({
                kind: "unroutable",
                host: ex.host,
                detail: `${ex.method} ${ex.path} (segment starts with ':' or '*')`
            });
            continue;
        }
        usable.push({ ...ex, path });
    }

    const groups = new Map();
    for (const ex of usable) {
        const key = `${ex.host}\n${ex.method}`;
        let list = groups.get(key);
        if (list == null) {
            list = [];
            groups.set(key, list);
        }
        list.push(ex);
    }

    const fixtures = new Map(); // file name -> bytes
    const routes = [];
    for (const list of groups.values()) {
        const templates = templatesFor([...new Set(list.map((e) => e.path))]);
        const byTemplate = new Map();
        for (const ex of list) {
            const t = templates.get(ex.path);
            let route = byTemplate.get(t.template);
            if (route == null) {
                route = { host: ex.host, method: ex.method, template: t.template, observations: [] };
                byTemplate.set(t.template, route);
                routes.push(route);
            }
            const keepEncoding = !ex.resBodyDecoded;
            const rh = replayHeaders(ex.resHeaders, keepEncoding);
            route.observations.push({ ex, params: t.params, replay: rh });
        }
    }

    for (const route of routes) {
        finishRoute(route, fixtures);
    }
    routes.sort(compareRoutes);
    const hosts = [...new Set(routes.map((r) => r.host))].sort();
    return { hosts, routes, fixtures, skipped };
}

function isLiteral(template) {
    return !template.split("/").some((s) => s.startsWith(":"));
}

// Literal routes first (registration order decides the winner), then more specific templates, then by path.
function compareRoutes(a, b) {
    if (a.host !== b.host) {
        return a.host < b.host ? -1 : 1;
    }
    const la = isLiteral(a.template) ? 0 : 1;
    const lb = isLiteral(b.template) ? 0 : 1;
    if (la !== lb) {
        return la - lb;
    }
    if (a.template !== b.template) {
        return a.template < b.template ? -1 : 1;
    }
    return a.method < b.method ? -1 : a.method > b.method ? 1 : 0;
}

function finishRoute(route, fixtures) {
    const slug = slugOf(route.method, route.template);
    const responses = new Map(); // identity -> response
    const describe = ({ ex, replay }) => {
        const body = ex.resBody != null && ex.resBody.length > 0 ? ex.resBody : null;
        let file = "";
        if (body != null) {
            const ext = fixtureExtension(replay.contentType, body);
            file = `${slug}-${sha256Hex(body).substring(0, 10)}.${ext}`;
            fixtures.set(file, body);
        }
        const identity = JSON.stringify([ex.status, replay.contentType, replay.headers, file]);
        if (!responses.has(identity)) {
            responses.set(identity, {
                status: ex.status,
                contentType: replay.contentType,
                headers: replay.headers,
                file,
                size: body == null ? 0 : body.length,
                dropped: replay.dropped
            });
        }
        return identity;
    };

    const rows = route.observations.map((o) => {
        const sentBody = o.ex.reqBody;
        return {
            o,
            identity: describe(o),
            query: o.ex.query,
            bodyHash: sentBody == null ? null : sha256Hex(sentBody),
            params: o.params
        };
    });
    const last = rows[rows.length - 1];
    route.observed = rows.length;
    route.distinctResponses = new Set(rows.map((r) => r.identity)).size;
    route.last = responses.get(last.identity);
    route.sample = last.o.ex;
    route.paramNames = Object.keys(last.params);
    route.variants = [];
    route.dimensions = [];
    route.capped = false;
    route.responseOf = (identity) => responses.get(identity);
    route.rows = rows;

    if (route.distinctResponses === 1) {
        return;
    }
    // Which request attributes tell the observed answers apart.
    const dims = [];
    for (const name of route.paramNames) {
        if (new Set(rows.map((r) => r.params[name])).size > 1) {
            dims.push({ kind: "param", name });
        }
    }
    if (new Set(rows.map((r) => r.query)).size > 1) {
        dims.push({ kind: "query" });
    }
    if (rows.every((r) => r.bodyHash != null) && new Set(rows.map((r) => r.bodyHash)).size > 1) {
        dims.push({ kind: "body" });
    }
    route.dimensions = dims;
    if (dims.length === 0) {
        return;
    }
    const keyOf = (r) =>
        JSON.stringify(
            dims.map((d) => (d.kind === "param" ? r.params[d.name] : d.kind === "query" ? r.query : r.bodyHash))
        );
    const latest = new Map();
    for (const r of rows) {
        latest.delete(keyOf(r));
        latest.set(keyOf(r), r);
    }
    let variants = [...latest.values()];
    if (variants.length > MAX_VARIANTS) {
        variants = variants.slice(variants.length - MAX_VARIANTS);
        route.capped = true;
    }
    route.variants = variants.map((r) => ({
        params: r.params,
        query: r.query,
        bodyHash: r.bodyHash,
        response: responses.get(r.identity)
    }));
}

// Plain description of the request side of the last observation, for comments.
export function describeRequest(ex) {
    const ct = headerValue(ex.reqHeaders, "Content-Type");
    const accept = headerValue(ex.reqHeaders, "Accept");
    const lines = [];
    const params = [];
    for (const part of ex.query.split("&")) {
        if (part === "") {
            continue;
        }
        const eq = part.indexOf("=");
        const key = eq < 0 ? part : part.substring(0, eq);
        const value = eq < 0 ? "" : part.substring(eq + 1);
        params.push(value === "" ? key : `${key}=${value.length > 24 ? `${value.substring(0, 24)}...` : value}`);
    }
    lines.push(
        `query: ${params.length === 0 ? "(none)" : params.slice(0, 6).join(", ") + (params.length > 6 ? ", ..." : "")}`
    );
    const headerBits = [];
    if (ct != null) {
        headerBits.push(`Content-Type: ${ct}`);
    }
    if (accept != null) {
        headerBits.push(`Accept: ${accept}`);
    }
    for (const secret of ["Authorization", "Cookie"]) {
        if (headerValue(ex.reqHeaders, secret) != null) {
            headerBits.push(`${secret}: (present, not recorded here)`);
        }
    }
    const custom = ex.reqHeaders
        .map((p) => p[0])
        .filter((n) => /^x-/i.test(n))
        .slice(0, 6);
    if (custom.length > 0) {
        headerBits.push(`custom: ${custom.join(", ")}`);
    }
    lines.push(`request headers: ${headerBits.length === 0 ? "(none of note)" : headerBits.join("; ")}`);
    lines.push(`request body: ${ex.reqBodyLen} bytes`);
    return lines;
}
