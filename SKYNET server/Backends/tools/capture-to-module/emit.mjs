// Writes the module source (main.ts) and manifest (backend.json) for a set of routes.
import { createRequire } from "node:module";
import { describeRequest } from "./routes.mjs";

const NOT_EMULATED_LIMIT = 40;

const str = (value) => JSON.stringify(value);

// One line of comment text: no control characters, bounded length.
function oneLine(text, max = 160) {
    const clean = String(text).replace(/\p{Cc}+/gu, " ");
    return clean.length > max ? `${clean.substring(0, max)}...` : clean;
}

function identifierOf(host, used) {
    const parts = host.split(/[^a-z0-9]+/).filter((p) => p !== "");
    let name = parts.map((p, i) => (i === 0 ? p : p.charAt(0).toUpperCase() + p.substring(1))).join("");
    if (name === "" || /^\d/.test(name)) {
        name = `host${name}`;
    }
    let candidate = name;
    let n = 2;
    while (used.has(candidate)) {
        candidate = `${name}${n}`;
        n = n + 1;
    }
    used.add(candidate);
    return candidate;
}

function methodCall(method) {
    switch (method) {
        case "GET":
            return ["get", ""];
        case "POST":
            return ["post", ""];
        case "PUT":
            return ["put", ""];
        case "DELETE":
            return ["del", ""];
        case "HEAD":
            return ["head", ""];
        default:
            return ["route", `${str(method)}, `];
    }
}

function headerPairs(pairs) {
    return `[${pairs.map((p) => `[${str(p[0])}, ${str(p[1])}]`).join(", ")}]`;
}

function responseExpression(response) {
    if (response.file === "") {
        const all =
            response.contentType === ""
                ? response.headers
                : [["Content-Type", response.contentType], ...response.headers];
        return `res.empty(${response.status}, ${headerPairs(all)})`;
    }
    return `replay(${str(response.file)}, ${response.status}, ${str(response.contentType)}, ${headerPairs(response.headers)})`;
}

function conditionOf(variant, dims) {
    return dims
        .map((d) => {
            if (d.kind === "param") {
                return `req.param(${str(d.name)}) === ${str(variant.params[d.name])}`;
            }
            return d.kind === "query" ? `req.query === ${str(variant.query)}` : `bodyHash === ${str(variant.bodyHash)}`;
        })
        .join(" && ");
}

function routeSource(route, appName) {
    const out = [];
    const sample = route.sample;
    const last = route.last;
    const answer = `${last.status}${last.contentType === "" ? "" : ` ${oneLine(last.contentType, 60)}`}, ${last.size} bytes`;
    out.push(`// ${route.method} ${oneLine(route.template, 200)} -> ${answer} (observed ${route.observed}x)`);
    for (const line of describeRequest(sample)) {
        out.push(`//   ${oneLine(line)}`);
    }
    if (route.paramNames.length > 0) {
        out.push(
            `//   path parameters: ${route.paramNames.map((n) => `:${n}`).join(", ")} (ids that varied between requests)`
        );
    }
    if (last.dropped.length > 0) {
        out.push(`//   not replayed: ${last.dropped.join(", ")} (credentials of the captured session)`);
    }
    if (route.distinctResponses > 1) {
        const tail =
            route.variants.length > 0
                ? `${route.variants.length} are selected by ${route.dimensions.map((d) => (d.kind === "param" ? `:${d.name}` : d.kind === "query" ? "the query" : "the request body hash")).join(" and ")}`
                : "none could be told apart by the request, so the most recent one is replayed";
        out.push(
            `//   ${route.distinctResponses} different answers were observed; ${tail}${route.capped ? " (older ones left out)" : ""}.`
        );
    }
    const [call, methodArg] = methodCall(route.method);
    const needsBody = route.variants.some((v) => v.bodyHash != null) && route.dimensions.some((d) => d.kind === "body");
    const usesReq = route.variants.length > 0;
    out.push(`${appName}.${call}(${methodArg}${str(route.template)}, (${usesReq ? "req" : "_req"}) => {`);
    out.push(
        "    // customise: read the request or use store/time/crypto here to build the answer instead of replaying it."
    );
    if (needsBody) {
        out.push("    const bodyHash = enc.hex(crypto.sha256(req.body));");
    }
    if (route.variants.length > 0) {
        for (const variant of route.variants) {
            out.push(`    if (${conditionOf(variant, route.dimensions)}) {`);
            out.push(`        return ${responseExpression(variant.response)};`);
            out.push("    }");
        }
        out.push("    // Any other request gets the most recent recorded answer.");
    }
    out.push(`    return ${responseExpression(last)};`);
    out.push("});");
    return { lines: out, needsBody };
}

export function mainSource({ id, routes, hosts, skipped, opaque, stats, frameworkImport, filteredCount }) {
    const multiHost = hosts.length > 1;
    const body = [];
    const used = new Set();
    const apps = [];
    let usesReplay = false;
    let usesBodyHash = false;
    let usesEmpty = false;

    for (const host of hosts) {
        const appName = identifierOf(host, used);
        apps.push(appName);
        body.push(`// ---- ${host} ----`);
        body.push(`const ${appName} = backend();`);
        if (multiHost) {
            body.push(`${appName}.use(forHost(${str(host)}));`);
        }
        body.push("");
        for (const route of routes.filter((r) => r.host === host)) {
            const emitted = routeSource(route, appName);
            body.push(...emitted.lines, "");
            usesBodyHash = usesBodyHash || emitted.needsBody;
            const all = [route.last, ...route.variants.map((v) => v.response)];
            usesReplay = usesReplay || all.some((r) => r.file !== "");
            usesEmpty = usesEmpty || all.some((r) => r.file === "");
        }
    }

    const imports = ["backend"];
    if (usesBodyHash) {
        imports.push("crypto", "enc");
    }
    if (usesReplay) {
        imports.push("fixtures");
    }
    if (multiHost) {
        imports.push("fallthrough");
    }
    if (usesReplay || usesEmpty) {
        imports.push("res");
    }
    const types = [];
    if (usesReplay) {
        types.push("BackendResponse", "HeaderPairs");
    }
    if (multiHost) {
        types.push("Handler");
    }

    const head = [];
    head.push(`// Replays the answers recorded in a captured session (module "${id}").`);
    head.push(
        `// ${routes.length} routes on ${hosts.length} host${hosts.length === 1 ? "" : "s"}, built from ${stats.exchanges} recorded exchanges.`
    );
    head.push(
        "// Every route answers with the recorded status, headers and body bytes (fixtures/); a request that matches no"
    );
    head.push("// route is forwarded to the real server. Edit the routes to turn a replay into real behaviour.");
    const notes = notEmulatedLines(opaque, skipped, filteredCount);
    if (notes.length > 0) {
        head.push("//");
        head.push("// Not emulated (forwarded to the real server):");
        head.push(...notes);
    }
    const lines = [...head, ""];
    lines.push(`import { ${[...imports, ...types].join(", ")} } from ${str(frameworkImport)};`, "");

    if (usesReplay) {
        lines.push(
            "// Answers with the recorded status, headers and body bytes of a fixture file.",
            "function replay(file: string, status: number, contentType: string, headers: HeaderPairs): BackendResponse {",
            "    const body = fixtures.bytes(file);",
            "    if (contentType.length > 0) {",
            "        return res.bytes(body, contentType, status, headers);",
            "    }",
            '    return { kind: "respond", status: status, headers: headers, body: body };',
            "}",
            ""
        );
    }
    if (multiHost) {
        lines.push(
            "// Routes match the path only; this guard keeps each route group on the host it was recorded on.",
            "function forHost(host: string): Handler {",
            "    return (req) => {",
            "        const name = req.host.toLowerCase();",
            "        return name === host || name.startsWith(`${host}:`) ? null : fallthrough();",
            "    };",
            "}",
            ""
        );
    }
    lines.push(...body);
    if (multiHost) {
        lines.push(`const hostApps = [${apps.join(", ")}];`, "");
        lines.push(
            "export async function handle(): Promise<boolean> {",
            "    for (const app of hostApps) {",
            "        if (await app.dispatch()) {",
            "            return true;",
            "        }",
            "    }",
            "    return false;",
            "}"
        );
    } else {
        lines.push(
            "export async function handle(): Promise<boolean> {",
            `    return await ${apps[0]}.dispatch();`,
            "}"
        );
    }
    return lines.join("\n") + "\n";
}

function notEmulatedLines(opaque, skipped, filteredCount) {
    const counts = new Map();
    for (const item of [...opaque, ...skipped.filter((s) => s.kind !== "filtered")]) {
        const text = `${item.host}: ${oneLine(item.detail, 140)}`;
        counts.set(text, (counts.get(text) ?? 0) + 1);
    }
    const entries = [...counts.entries()].sort((a, b) => (a[0] < b[0] ? -1 : 1));
    const lines = entries.slice(0, NOT_EMULATED_LIMIT).map(([text, n]) => `//   ${text}${n > 1 ? ` (${n}x)` : ""}`);
    if (entries.length > NOT_EMULATED_LIMIT) {
        lines.push(`//   ... and ${entries.length - NOT_EMULATED_LIMIT} more`);
    }
    if (filteredCount > 0) {
        lines.push(`//   ${filteredCount} exchanges on hosts outside the host selection`);
    }
    return lines;
}

const BACKEND_JSON_WIDTH = 120;

// Same layout prettier gives the file: expanded object, short string arrays on one line.
export function backendJson({ id, name, appIds, hosts }) {
    const array = (key, items, render) => {
        const inline = `    ${str(key)}: [${items.map(render).join(", ")}]`;
        if (inline.length + 1 <= BACKEND_JSON_WIDTH) {
            return inline;
        }
        return `    ${str(key)}: [\n${items.map((i) => `        ${render(i)}`).join(",\n")}\n    ]`;
    };
    return (
        [
            "{",
            `    "id": ${str(id)},`,
            `    "name": ${str(name)},`,
            '    "enabled": false,',
            `${array("appIds", appIds, String)},`,
            `${array("hosts", hosts, str)}`,
            "}"
        ].join("\n") + "\n"
    );
}

// Formats with the project's prettier when it is installed; the output is valid either way.
export async function formatTypeScript(source, configFile) {
    let prettier;
    try {
        prettier = createRequire(import.meta.url)("prettier");
    } catch {
        return source.replace(/\n/g, "\r\n");
    }
    const options = (await prettier.resolveConfig(configFile)) ?? {};
    return await prettier.format(source, { ...options, parser: "typescript" });
}
