// Reads a captured relay session (flows.jsonl plus the bodies sidecar folder) into a list of HTTP exchanges.
//
// Body semantics of the recorder: the inline "body" / "bodyB64" is a display copy that is already decoded per
// Content-Encoding (up to 64 KiB); the sidecar file ("bodyFile") holds the complete body de-chunked but still
// content-encoded. A response body is therefore taken from the sidecar when there is one (decoded here) and from the
// inline copy otherwise.
import { Buffer } from "node:buffer";
import fs from "node:fs";
import path from "node:path";
import zlib from "node:zlib";

// Resolves "<dir>", "<dir>/flows.jsonl" or any "<file>.jsonl" to the file and the folder that holds bodies/.
export function locateCapture(input) {
    const stat = fs.statSync(input);
    if (stat.isDirectory()) {
        return { flowsFile: path.join(input, "flows.jsonl"), baseDir: input };
    }
    return { flowsFile: input, baseDir: path.dirname(input) };
}

function applyEncoding(name, data) {
    switch (name) {
        case "gzip":
        case "x-gzip":
            return zlib.gunzipSync(data);
        case "deflate":
            try {
                return zlib.inflateSync(data);
            } catch {
                return zlib.inflateRawSync(data);
            }
        case "br":
            return zlib.brotliDecompressSync(data);
        case "identity":
        case "":
            return data;
        default:
            throw new Error(`unsupported content encoding '${name}'`);
    }
}

// Undoes Content-Encoding (the last listed encoding was applied last). Returns { data, decoded }.
export function decodeContent(data, encodingHeader) {
    const names = (encodingHeader ?? "")
        .split(",")
        .map((n) => n.trim().toLowerCase())
        .filter((n) => n.length > 0 && n !== "identity");
    if (names.length === 0) {
        return { data, decoded: true };
    }
    try {
        let current = data;
        for (const name of names.reverse()) {
            current = applyEncoding(name, current);
        }
        return { data: current, decoded: true };
    } catch {
        return { data, decoded: false };
    }
}

export function headerValue(headers, name) {
    const wanted = name.toLowerCase();
    for (const pair of headers ?? []) {
        if (pair[0].toLowerCase() === wanted) {
            return pair[1];
        }
    }
    return null;
}

// Bytes of one recorded body. as: "sent" = exactly as on the wire after de-chunking (request hash), "decoded" = content
// decoding undone (response replay). Returns { data, complete, decoded } with data null when no bytes are available.
function bodyBytes(rec, baseDir, as) {
    if (!rec.bodyLen) {
        return { data: Buffer.alloc(0), complete: true, decoded: true };
    }
    const encodingHeader = headerValue(rec.headers, "Content-Encoding");
    const hasEncoding = (encodingHeader ?? "").trim().length > 0 && encodingHeader.trim().toLowerCase() !== "identity";
    if (rec.bodyFile) {
        const file = path.join(baseDir, rec.bodyFile);
        if (fs.existsSync(file)) {
            const raw = fs.readFileSync(file);
            if (as === "sent") {
                return { data: raw, complete: true, decoded: true };
            }
            const out = decodeContent(raw, encodingHeader);
            return { data: out.data, complete: true, decoded: out.decoded };
        }
    }
    if (rec.truncated) {
        return { data: null, complete: false, decoded: true };
    }
    let inline = null;
    if (typeof rec.body === "string") {
        inline = Buffer.from(rec.body, "utf8");
    } else if (typeof rec.bodyB64 === "string") {
        inline = Buffer.from(rec.bodyB64, "base64");
    }
    if (inline == null) {
        return { data: null, complete: false, decoded: true };
    }
    if (as === "sent" && hasEncoding && rec.bodyEnc !== "undecodable") {
        // The inline copy is already decoded: the bytes as sent are not available.
        return { data: null, complete: false, decoded: true };
    }
    return { data: inline, complete: true, decoded: true };
}

export function normalizeHost(value) {
    if (value == null) {
        return "";
    }
    let host = String(value).trim().toLowerCase();
    if (host.startsWith("[")) {
        return host.substring(0, host.indexOf("]") + 1);
    }
    const colon = host.lastIndexOf(":");
    if (colon > 0 && host.indexOf(":") === colon) {
        host = host.substring(0, colon);
    }
    return host.endsWith(".") ? host.substring(0, host.length - 1) : host;
}

export function isIpLiteral(host) {
    return host.startsWith("[") || /^\d{1,3}(\.\d{1,3}){3}$/.test(host);
}

// Returns { exchanges, opaque, stats }.
//   exchanges: complete request/response pairs of ordinary HTTP
//   opaque:    { kind, host, detail } entries for traffic a module cannot or will not answer
export function readCapture(input) {
    const { flowsFile, baseDir } = locateCapture(input);
    const text = fs.readFileSync(flowsFile, "utf8");
    const flows = new Map();
    let badLines = 0;
    for (const line of text.split("\n")) {
        if (line.trim().length === 0) {
            continue;
        }
        let rec;
        try {
            rec = JSON.parse(line);
        } catch {
            badLines = badLines + 1;
            continue;
        }
        if (typeof rec.flow !== "string") {
            continue;
        }
        let flow = flows.get(rec.flow);
        if (flow == null) {
            flow = { id: rec.flow, open: null, reqs: new Map(), ress: [], raw: { c2s: 0, s2c: 0, chunks: 0 } };
            flows.set(rec.flow, flow);
        }
        if (rec.kind === "open") {
            flow.open = rec;
        } else if (rec.kind === "req") {
            flow.reqs.set(rec.seq, rec);
        } else if (rec.kind === "res") {
            flow.ress.push(rec);
        } else if (rec.kind === "raw") {
            flow.raw.chunks = flow.raw.chunks + 1;
            if (rec.dir === "c2s") {
                flow.raw.c2s = flow.raw.c2s + (rec.size ?? 0);
            } else {
                flow.raw.s2c = flow.raw.s2c + (rec.size ?? 0);
            }
        }
    }

    const exchanges = [];
    const opaque = [];
    const stats = { flows: flows.size, badLines, unanswered: 0, truncated: 0, undecodable: 0 };
    let order = 0;
    for (const flow of flows.values()) {
        const open = flow.open;
        const tls = open?.tls === true;
        const sni = normalizeHost(open?.sni);
        const answered = new Set();
        for (const res of flow.ress) {
            const req = flow.reqs.get(res.reqSeq);
            if (req == null) {
                continue;
            }
            answered.add(req.seq);
            const host = sni !== "" ? sni : normalizeHost(req.host);
            const url = String(req.url ?? "/");
            const upgrade = res.status === 101 || /\bupgrade\b/i.test(headerValue(req.headers, "Connection") ?? "");
            if (upgrade) {
                opaque.push({
                    kind: "upgrade",
                    host,
                    detail: `${req.method} ${url} (HTTP upgrade, modules never see it)`
                });
                continue;
            }
            if (res.status < 200) {
                continue;
            }
            if (!tls) {
                opaque.push({
                    kind: "plain",
                    host,
                    detail: `${req.method} ${url} (plain HTTP, modules only claim TLS with SNI)`
                });
                continue;
            }
            if (host === "" || isIpLiteral(host)) {
                opaque.push({
                    kind: "no-sni",
                    host: host || "(none)",
                    detail: `${req.method} ${url} (no server name, cannot be claimed)`
                });
                continue;
            }
            const qm = url.indexOf("?");
            const reqBody = bodyBytes(req, baseDir, "sent");
            const resBody = bodyBytes(res, baseDir, "decoded");
            if (!resBody.complete) {
                stats.truncated = stats.truncated + 1;
            }
            if (!resBody.decoded) {
                stats.undecodable = stats.undecodable + 1;
            }
            order = order + 1;
            exchanges.push({
                order,
                host,
                method: String(req.method).toUpperCase(),
                path: qm < 0 ? url : url.substring(0, qm),
                query: qm < 0 ? "" : url.substring(qm + 1),
                reqHeaders: req.headers ?? [],
                reqBodyLen: req.bodyLen ?? 0,
                reqBody: reqBody.data,
                status: res.status,
                resHeaders: res.headers ?? [],
                resBody: resBody.data,
                resBodyComplete: resBody.complete,
                resBodyDecoded: resBody.decoded
            });
        }
        for (const req of flow.reqs.values()) {
            if (!answered.has(req.seq)) {
                stats.unanswered = stats.unanswered + 1;
            }
        }
        if (flow.reqs.size === 0 && flow.raw.chunks > 0) {
            const host = sni !== "" ? sni : normalizeHost(open?.host ?? open?.dest);
            opaque.push({
                kind: "raw",
                host: host || "(unknown)",
                detail: `raw stream, ${flow.raw.c2s} bytes sent, ${flow.raw.s2c} bytes received${tls ? "" : " (not TLS)"}`
            });
        }
    }
    return { exchanges, opaque, stats };
}
