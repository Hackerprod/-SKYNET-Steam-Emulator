// Replay of a REAL capture against the Battlerite module. fixtures/shapes.json is derived (tools/battlerite-replay) from
// a redacted capture and holds structure only: for every captured request the suite sends a synthetic request and
// requires the module's answer to have the captured status, content type, header names, CR-separated document stream
// and EXACT field sets and value types (a missing or an extra field fails).
import { fixtures, json, store } from "../../../framework/backend";
import { handle } from "../../../battlerite/main";
import {
    bearer,
    expectError,
    expectUnauthorized,
    headerValue,
    login,
    send,
    ticketKey,
    useEntry
} from "../lib/battlerite";
import { check, eq, must, summarize } from "../lib/check";

interface Entry {
    method: string;
    host: string;
    path: string;
    status: number;
    contentType: string;
    requestHeaders: string[];
    responseHeaders: string[];
    request: any;
    response: any;
    stream?: boolean;
}

// Captured, answered with a different shape on purpose: the real queue answers a stream that ends in a match, which
// needs a game server this module does not have (see the services suite).
const NOT_YET = ["/matchmaking/queue/v1"];

const EXPIRES = /^[A-Z][a-z]{2}, [0-9]{2} [A-Z][a-z]{2} [0-9]{4} [0-9]{2}:[0-9]{2}:[0-9]{2} GMT$/;

function kindOf(value: any): string {
    if (value === null) {
        return "null";
    }
    if (Array.isArray(value)) {
        return "array";
    }
    return typeof value;
}

// Errors of a value against a captured shape: exact field sets, types, optional keys ("name?"), union "a|b", "any".
export function shapeErrors(shape: any, value: any, where: string): string[] {
    const errors: string[] = [];
    if (typeof shape === "string") {
        if (shape !== "any" && shape.split("|").indexOf(kindOf(value)) < 0) {
            errors.push(`${where}: expected ${shape}, got ${kindOf(value)}`);
        }
        return errors;
    }
    if (Array.isArray(shape)) {
        if (!Array.isArray(value)) {
            errors.push(`${where}: expected array, got ${kindOf(value)}`);
            return errors;
        }
        if (shape.length === 1) {
            for (let i = 0; i < value.length; i++) {
                for (const e of shapeErrors(shape[0], value[i], `${where}[${i}]`)) {
                    errors.push(e);
                }
            }
        }
        return errors;
    }
    if (kindOf(value) !== "object") {
        errors.push(`${where}: expected object, got ${kindOf(value)}`);
        return errors;
    }
    const declared: Record<string, boolean> = {};
    for (const key of Object.keys(shape)) {
        const optional = key.endsWith("?");
        const name = optional ? key.substring(0, key.length - 1) : key;
        declared[name] = true;
        if (value[name] === undefined) {
            if (!optional) {
                errors.push(`${where}.${name}: missing`);
            }
            continue;
        }
        for (const e of shapeErrors(shape[key], value[name], `${where}.${name}`)) {
            errors.push(e);
        }
    }
    for (const name of Object.keys(value)) {
        if (!declared[name]) {
            errors.push(`${where}.${name}: not in the captured shape`);
        }
    }
    return errors;
}

// A synthetic request document from a captured request shape (types only; ids point at the logged-in user).
function sample(shape: any, key: string, userId: number): any {
    if (typeof shape === "string") {
        if (shape === "number") {
            return key === "documentType" ? 1 : 1000;
        }
        if (shape === "boolean") {
            return false;
        }
        if (shape === "null") {
            return null;
        }
        return key === "language" ? "ES" : "synthetic";
    }
    if (Array.isArray(shape)) {
        if (shape.length === 0) {
            return [];
        }
        if (key === "users" || key === "userIds") {
            return [userId];
        }
        return [sample(shape[0], key, userId)];
    }
    const out: Record<string, any> = {};
    for (const k of Object.keys(shape)) {
        const name = k.endsWith("?") ? k.substring(0, k.length - 1) : k;
        out[name] = sample(shape[k], name, userId);
    }
    return out;
}

async function sendTo(host: string, method: string, path: string, headers: string[][], body: string): Promise<any> {
    beTestSetRequest(method, host, path, "", headers, new TextEncoder().encode(body));
    await handle();
    return beTestDecision();
}

export async function run(): Promise<string> {
    useEntry(handle);
    const doc = fixtures.json("replay/shapes.json") as { endpoints: Entry[] };
    check("the capture has endpoints", doc.endpoints.length > 40);

    // The checker itself.
    eq("checker: exact match", shapeErrors({ a: "number", "b?": "string" }, { a: 1 }, "x").length, 0);
    eq("checker: extra field", shapeErrors({ a: "number" }, { a: 1, z: 2 }, "x").length, 1);
    eq("checker: missing field", shapeErrors({ a: "number" }, {}, "x").length, 1);
    eq("checker: wrong type", shapeErrors({ a: "number" }, { a: "1" }, "x").length, 1);
    eq("checker: union", shapeErrors({ a: "number|null" }, { a: null }, "x").length, 0);
    eq("checker: element shape", shapeErrors([{ a: "number" }], [{ a: 1 }, { b: 2 }], "x").length, 2);

    const session = await login();
    const userId = session.userId;
    // Elements of account lists are only checked when present: give the account a few.
    const inventory = must(store.get("inventory", String(userId)));
    inventory.stackables = [
        { type: 2, amount: 1 },
        { type: 3, amount: 9 },
        { type: 1000, amount: 1 }
    ];
    store.put("inventory", String(userId), inventory);

    // The team the sample requests point at (team ids start at 1000, the sample season is 1000).
    await sendTo(
        "api.battlerite.net",
        "POST",
        "/ranking/teams/create",
        [["Authorization", "Bearer " + session.sessionId]],
        json.stringify({ members: [userId], season: 1000 })
    );

    // Landing page versions come from its meta document.
    const meta = json.parse(
        must(
            beUtf8Decode(
                must((await sendTo("landingpage.battlerite.net", "GET", "/steam/regions/steam/meta.json", [], "")).body)
            )
        )
    );

    let replayed = 0;
    for (const e of doc.endpoints) {
        if (e.host === "api.battlerite.net" && NOT_YET.indexOf(e.path) >= 0) {
            const gone = await sendTo(
                e.host,
                e.method,
                e.path,
                [["Authorization", "Bearer " + session.sessionId]],
                "{}"
            );
            eq(`${e.method} ${e.path} answers its own shape`, gone.status, 200);
            continue;
        }
        let path = e.path;
        const kind = /\/\{version\}\/([a-z]+)\//.exec(path);
        if (kind != null) {
            path = path.replace("{version}", meta[kind[1]].version);
        }
        path = path.replace("{file}", "sample.png");
        const name = `${e.method} ${e.host} ${e.path}`;
        const headers: string[][] = [];
        let body = "";
        if (e.method === "POST") {
            headers.push(["Content-Type", "application/json; charset=UTF-8"]);
            body = json.stringify(
                e.path === "/auth/steam-async/v1" ? { key: ticketKey() } : sample(e.request, "", userId)
            );
        }
        for (const h of e.requestHeaders) {
            headers.push(
                h === "Authorization"
                    ? ["Authorization", "Bearer " + session.sessionId]
                    : h === "GameId"
                      ? ["GameId", "1"]
                      : ["Client-Version", "Bloodgate=411,Gameplay=410"]
            );
        }
        const d = await sendTo(e.host, e.method, path, headers, body);
        replayed++;
        eq(`${name}: status`, d.status, e.status);
        eq(`${name}: content type`, headerValue(d, "Content-Type"), e.contentType);
        for (const h of e.responseHeaders) {
            const value = headerValue(d, h);
            check(`${name}: header ${h}`, value != null);
            if (h === "Cache-Control") {
                eq(`${name}: Cache-Control`, value, "max-age=0, no-cache, no-store");
            } else if (h === "Pragma") {
                eq(`${name}: Pragma`, value, "no-cache");
            } else if (h === "Expires") {
                check(`${name}: Expires is an HTTP date`, value != null && EXPIRES.test(value));
            }
        }
        if (e.response === "binary") {
            check(`${name}: body present`, d.body != null && d.body.length > 0);
            continue;
        }
        const raw = d.body == null ? "" : must(beUtf8Decode(d.body));
        if (e.stream) {
            check(`${name}: every document ends with CR`, raw.endsWith("\r"));
            const parts = raw.split("\r").filter((p: string) => p.length > 0);
            eq(`${name}: document count`, parts.length, e.response.length);
            for (let i = 0; i < parts.length; i++) {
                const errors = shapeErrors(e.response[i], json.parse(parts[i]), `doc${i}`);
                check(`${name}: document ${i} shape`, errors.length === 0, errors.join("; "));
            }
            continue;
        }
        const errors = shapeErrors(e.response, json.parse(raw), "response");
        check(`${name}: exact shape`, errors.length === 0, errors.join("; "));
    }
    check("endpoints were replayed", replayed > 25);

    // Every API call except the login needs a bearer.
    for (const e of doc.endpoints) {
        if (e.host === "api.battlerite.net" && e.path !== "/auth/steam-async/v1" && NOT_YET.indexOf(e.path) < 0) {
            expectUnauthorized(`${e.path} without a bearer`, await sendTo(e.host, e.method, e.path, [], "{}"));
        }
    }
    // Static hosts: an unknown object is the CDN's AccessDenied, a wrong version folder too.
    const denied = await sendTo(
        "landingpage.battlerite.net",
        "GET",
        "/steam/regions/steam/000000000000000000000009/news/es/entries.json",
        [],
        ""
    );
    eq("unknown news version", denied.status, 403);
    eq(
        "unknown landing path",
        (await sendTo("client-files.battlerite.net", "GET", "/live/Settings.ini", [], "")).status,
        403
    );

    // Hosts: static documents exist only on their own host; API paths do not exist on the static hosts.
    for (const p of [
        "/live/Regions.def.json",
        "/live/AccountVanity/Pictures/a.png",
        "/steam/regions/steam/meta.json",
        "/steam/images/a.png"
    ]) {
        const wrongHost = await sendTo("api.battlerite.net", "GET", p, [], "");
        eq(`${p} on the API host is the 404 page`, wrongHost.status, 404);
        eq(`${p} on the API host: html`, must(beUtf8Decode(must(wrongHost.body))), "404 - File not found");
    }
    eq(
        "client-files path on landingpage",
        (await sendTo("landingpage.battlerite.net", "GET", "/live/Regions.def.json", [], "")).status,
        403
    );
    eq(
        "API path on a static host",
        (
            await sendTo(
                "client-files.battlerite.net",
                "GET",
                "/account/steam-info",
                [["Authorization", "Bearer " + session.sessionId]],
                ""
            )
        ).status,
        403
    );

    // OPTIONS lists the methods of a known path; HEAD is GET without a body.
    const options = await send("OPTIONS", "/account/steam-info");
    eq("OPTIONS status", options.status, 200);
    eq("OPTIONS body", must(beUtf8Decode(must(options.body))), "HEAD, GET, OPTIONS");
    eq("OPTIONS content type", headerValue(options, "Content-Type"), "text/plain");
    eq("OPTIONS on an unknown path", (await send("OPTIONS", "/nope")).status, 404);
    const head = await send("HEAD", "/account/steam-info", bearer(session.sessionId));
    eq("HEAD status", head.status, 200);
    eq("HEAD has no body", head.body == null || head.body.length === 0, true);
    eq("HEAD has the content type", headerValue(head, "Content-Type"), "application/json");
    eq("HEAD without a bearer", (await send("HEAD", "/account/steam-info")).status, 401);

    // Real error shapes (live findings): 405 is JSON {code, message} with exactly these words.
    const wrong = await send("POST", "/auth/current-game-version/v1", bearer(session.sessionId));
    expectError("wrong method", wrong, 405);
    eq("405 body text", must(beUtf8Decode(must(wrong.body))), '{"code":405,"message":"HTTP 405 Method Not Allowed"}');
    eq("405 content type", headerValue(wrong, "Content-Type"), "application/json");
    return summarize();
}
