// Derives the replay shapes of the Battlerite suite from a REDACTED real capture (the relay's flows.jsonl plus bodies/).
//
//   node tools/battlerite-replay/derive-shapes.mjs <redactedCaptureDir> <out.json>
//
// The output holds structure only: JSON field names and value types, status codes, content types, header names. No value
// of the capture is copied (strings, numbers and ids become the words "string", "number", ...). A key that is absent from
// some records of the same endpoint is marked with a trailing "?". Run it on a redacted copy, never on the raw capture.
import console from "node:console";
import fs from "node:fs";
import path from "node:path";
import process from "node:process";

// Response headers whose NAME and (except Expires) value are part of the contract; everything else is the edge's.
const RESPONSE_HEADERS = ["Content-Type", "Cache-Control", "Pragma", "Expires", "WWW-Authenticate"];
const REQUEST_HEADERS = ["Authorization", "Client-Version", "GameId"];
const API_HOST = "api.battlerite.net";
const STATIC_HOSTS = ["client-files.battlerite.net", "landingpage.battlerite.net"];

// Redaction markers that stand for numbers in unquoted position.
function parseJson(text) {
    const repaired = text.replace(/([:[,]\s*)(ID\d+|<id>)(?=\s*[,}\]])/g, "$10");
    try {
        return { ok: true, value: JSON.parse(repaired) };
    } catch {
        return { ok: false };
    }
}

function typeOf(value) {
    if (value === null) return "null";
    if (typeof value === "number") return "number";
    if (typeof value === "string") return "string";
    if (typeof value === "boolean") return "boolean";
    return null;
}

function shapeOf(value) {
    const scalar = typeOf(value);
    if (scalar != null) return scalar;
    if (Array.isArray(value)) {
        let element = null;
        for (const item of value) element = unify(element, shapeOf(item));
        return element == null ? [] : [element];
    }
    const out = {};
    for (const key of Object.keys(value)) out[key] = shapeOf(value[key]);
    return out;
}

function isObject(x) {
    return x != null && typeof x === "object" && !Array.isArray(x);
}

function scalarSet(x) {
    return typeof x === "string" ? x.split("|") : null;
}

// Merges two shapes of the same position (null = nothing seen yet).
function unify(a, b) {
    if (a == null) return b;
    if (b == null) return a;
    if (isObject(a) && isObject(b)) {
        const out = {};
        const names = new Set([...Object.keys(a), ...Object.keys(b)].map((k) => k.replace(/\?$/, "")));
        for (const name of [...names].sort()) {
            const inA = name in a || name + "?" in a;
            const inB = name in b || name + "?" in b;
            const sa = name in a ? a[name] : a[name + "?"];
            const sb = name in b ? b[name] : b[name + "?"];
            const optional = !inA || !inB || name + "?" in a || name + "?" in b;
            out[optional ? name + "?" : name] = unify(inA ? sa : null, inB ? sb : null);
        }
        return out;
    }
    if (Array.isArray(a) && Array.isArray(b)) {
        if (a.length === 0) return b;
        if (b.length === 0) return a;
        return [unify(a[0], b[0])];
    }
    const sa = scalarSet(a);
    const sb = scalarSet(b);
    if (sa && sb) return [...new Set([...sa, ...sb])].sort().join("|");
    return "any";
}

// The path the suite requests: version and file segments are placeholders.
function normalize(urlPath) {
    return urlPath
        .replace(/^(\/steam\/regions\/steam\/)[0-9a-f]{24}(\/)/, "$1{version}$2")
        .replace(/^(\/steam\/images\/).+$/, "$1{file}")
        .replace(/^(\/live\/AccountVanity\/Pictures\/).+$/, "$1{file}");
}

function headerValue(headers, name) {
    const found = headers.find((h) => h[0].toLowerCase() === name.toLowerCase());
    return found ? found[1] : null;
}

function main() {
    const [dir, out] = process.argv.slice(2);
    if (!dir || !out) {
        console.error("usage: node derive-shapes.mjs <redactedCaptureDir> <out.json>");
        process.exit(2);
    }
    const rows = fs
        .readFileSync(path.join(dir, "flows.jsonl"), "utf8")
        .split("\n")
        .filter((l) => l.trim() !== "")
        .map((l) => JSON.parse(l));
    const requests = new Map();
    for (const r of rows) if (r.kind === "req") requests.set(r.flow + "#" + r.seq, r);
    const endpoints = new Map();
    for (const r of rows) {
        if (r.kind !== "res") continue;
        const q = requests.get(r.flow + "#" + r.reqSeq);
        if (!q || (q.host !== API_HOST && !STATIC_HOSTS.includes(q.host))) continue;
        const urlPath = normalize(q.url.split("?")[0]);
        const key = q.method + " " + q.host + " " + urlPath;
        let text = r.body ?? "";
        if (r.bodyFile) text = fs.readFileSync(path.join(dir, r.bodyFile)).toString("utf8");
        const contentType = headerValue(r.headers, "Content-Type");
        const entry = endpoints.get(key) ?? {
            method: q.method,
            host: q.host,
            path: urlPath,
            status: r.status,
            contentType: contentType,
            requestHeaders: REQUEST_HEADERS.filter((n) => headerValue(q.headers, n) != null),
            responseHeaders: RESPONSE_HEADERS.filter((n) => headerValue(r.headers, n) != null),
            request: null,
            response: null
        };
        const requestText = q.body ?? "";
        if (requestText.trim().startsWith("{")) {
            const parsed = parseJson(requestText);
            if (parsed.ok) entry.request = unify(entry.request, shapeOf(parsed.value));
        }
        if (/json/.test(contentType ?? "") || urlPath.endsWith(".json")) {
            // The login answer is a stream of CR-terminated documents; every other answer is one document.
            const parts = text.includes("\r") ? text.split("\r").filter((p) => p !== "") : [text];
            const shapes = parts.map((p) => {
                const parsed = parseJson(p);
                return parsed.ok ? shapeOf(parsed.value) : "unparsed";
            });
            if (parts.length > 1) {
                entry.stream = true;
                entry.response = shapes;
            } else {
                entry.response = unify(entry.response, shapes[0]);
            }
        } else {
            entry.response = "binary";
        }
        endpoints.set(key, entry);
    }
    const list = [...endpoints.values()].sort((a, b) =>
        (a.host + a.path + a.method).localeCompare(b.host + b.path + b.method)
    );
    const doc = {
        note: "Structure only, derived from a redacted real capture by tools/battlerite-replay/derive-shapes.mjs. Types are the words string, number, boolean, null; a key ending in ? is optional.",
        endpoints: list
    };
    const lines = ['{"note":' + JSON.stringify(doc.note) + ',"endpoints":['];
    list.forEach((e, i) => lines.push("  " + JSON.stringify(e) + (i < list.length - 1 ? "," : "")));
    lines.push("]}");
    fs.writeFileSync(out, lines.join("\n") + "\n");
    console.log(`${list.length} endpoints written to ${out}`);
}

main();
