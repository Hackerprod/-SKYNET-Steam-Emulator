// Tests of the capture-to-module generator. Run with: npm run gen:test
//
// The generated module is checked three ways: its files directly, the project checks (tsc, eslint, prettier) on a
// temporary copy of the Backends tree, and the embedded runtime (VM harness) answering the recorded requests.
import assert from "node:assert/strict";
import { Buffer } from "node:buffer";
import console from "node:console";
import { createHash } from "node:crypto";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import process from "node:process";
import test, { after, before } from "node:test";
import { fileURLToPath } from "node:url";
import zlib from "node:zlib";
import { generate, parseArgs } from "../gen.mjs";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const BACKENDS = path.resolve(HERE, "..", "..", "..");
const REAL_CAPTURE = path.resolve(BACKENDS, "..", "Data", "Captures", "20261130-185123-TaskBarHero");
const HARNESS = path.join(os.tmpdir(), "skynet-vm-harness", "bin", "Release", "net8.0", "VmHarness.exe");

const sha = (data) => createHash("sha256").update(data).digest("hex");
const UUID_A = "3f2b8c1e-5d4a-4b7e-9c10-0a1b2c3d4e5f";
const UUID_B = "9a8b7c6d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";

// ---- synthetic capture -----------------------------------------------------------------------------------------

function buildCapture(dir) {
    fs.mkdirSync(path.join(dir, "bodies"), { recursive: true });
    const lines = [];
    let clock = 0;
    const add = (rec) => {
        clock = clock + 1;
        lines.push(JSON.stringify({ t: `2026-01-01T00:00:${String(clock).padStart(2, "0")}.000Z`, ...rec }));
    };
    const open = (flow, sni, extra = {}) =>
        add({
            flow,
            seq: 1,
            kind: "open",
            client: "c",
            pid: 1,
            dest: "1.2.3.4:443",
            host: null,
            sni,
            tls: true,
            ...extra
        });
    const exchange = (flow, seq, req, res) => {
        add({
            flow,
            seq,
            kind: "req",
            version: "HTTP/1.1",
            bodyLen: 0,
            ...req,
            host: (req.headers.find((h) => h[0] === "Host") ?? [null, "x"])[1]
        });
        add({ flow, seq: seq + 1, kind: "res", reqSeq: seq, reason: "", version: "HTTP/1.1", bodyLen: 0, ...res });
    };
    const textRes = (status, headers, body) => ({
        status,
        headers,
        bodyLen: Buffer.byteLength(body),
        body,
        bodyEnc: "identity",
        truncated: false
    });

    // host one: ids, query variants, gzip sidecar, cookies, binary, empty and conditional answers
    open("f1", "one.test");
    exchange(
        "f1",
        2,
        { method: "GET", url: `/items/${UUID_A}`, headers: [["Host", "one.test"]] },
        textRes(
            200,
            [
                ["Content-Type", "application/json"],
                ["Date", "x"]
            ],
            '{ "id": "a",  "n": 1 }'
        )
    );
    exchange(
        "f1",
        4,
        { method: "GET", url: `/items/${UUID_B}`, headers: [["Host", "one.test"]] },
        textRes(200, [["Content-Type", "application/json"]], '{"id":"b"}')
    );
    exchange(
        "f1",
        6,
        { method: "GET", url: "/users/7/profile", headers: [["Host", "one.test"]] },
        textRes(200, [["Content-Type", "text/plain"]], "seven")
    );
    exchange(
        "f1",
        8,
        { method: "GET", url: "/users/8/profile", headers: [["Host", "one.test"]] },
        textRes(200, [["Content-Type", "text/plain"]], "eight")
    );
    exchange(
        "f1",
        10,
        { method: "GET", url: "/q?a=1", headers: [["Host", "one.test"]] },
        textRes(200, [["Content-Type", "text/plain"]], "first")
    );
    exchange(
        "f1",
        12,
        { method: "GET", url: "/q?a=2", headers: [["Host", "one.test"]] },
        textRes(200, [["Content-Type", "text/plain"]], "second")
    );
    const big = Buffer.from(
        JSON.stringify({ rows: Array.from({ length: 4000 }, (_, i) => `row-${i}`) }) + "\r\n",
        "utf8"
    );
    fs.writeFileSync(path.join(dir, "bodies", "f1-14-res.bin"), zlib.gzipSync(big));
    exchange(
        "f1",
        13,
        { method: "GET", url: "/big/", headers: [["Host", "one.test"]] },
        {
            status: 200,
            headers: [
                ["Content-Type", "application/json"],
                ["Transfer-Encoding", "chunked"],
                ["Connection", "keep-alive"],
                ["Content-Encoding", "gzip"],
                ["Set-Cookie", "session=secret-token; Path=/"],
                ["ETag", '"abc"'],
                ["Report-To", "{}"]
            ],
            bodyLen: 99,
            body: big.subarray(0, 100).toString("utf8"),
            bodyEnc: "chunked+gzip",
            truncated: true,
            bodyFile: "bodies/f1-14-res.bin"
        }
    );
    const binary = Buffer.from([0, 1, 2, 255, 254, 128, 0, 10, 13]);
    exchange(
        "f1",
        15,
        { method: "GET", url: "/blob", headers: [["Host", "one.test"]] },
        {
            status: 200,
            headers: [["Content-Type", "application/octet-stream"]],
            bodyLen: binary.length,
            bodyB64: binary.toString("base64"),
            bodyEnc: "identity",
            truncated: false
        }
    );
    exchange(
        "f1",
        17,
        {
            method: "POST",
            url: "/save",
            headers: [
                ["Host", "one.test"],
                ["Content-Type", "application/json"],
                ["Authorization", "Bearer hunter2"]
            ],
            bodyLen: 8,
            body: '{"x":  1}'
        },
        { status: 204, headers: [["X-Saved", "yes"]], bodyLen: 0 }
    );
    exchange(
        "f1",
        19,
        { method: "GET", url: "/cached", headers: [["Host", "one.test"]] },
        { status: 304, headers: [], bodyLen: 0 }
    );
    exchange(
        "f1",
        21,
        { method: "GET", url: "/cut", headers: [["Host", "one.test"]] },
        {
            status: 200,
            headers: [["Content-Type", "text/plain"]],
            bodyLen: 500000,
            body: "partial",
            bodyEnc: "identity",
            truncated: true
        }
    );
    add({
        flow: "f1",
        seq: 23,
        kind: "req",
        method: "GET",
        url: "/never-answered",
        version: "HTTP/1.1",
        host: "one.test",
        headers: [],
        bodyLen: 0
    });

    // host two: same path as host one with another answer
    open("f2", "two.test");
    exchange(
        "f2",
        2,
        { method: "GET", url: "/q?a=1", headers: [["Host", "two.test"]] },
        textRes(200, [["Content-Type", "text/plain"]], "two-first")
    );

    // not emulated: websocket, raw stream, plain http, bare IP
    open("f3", "ws.test");
    exchange(
        "f3",
        2,
        {
            method: "GET",
            url: "/socket?t=1",
            headers: [
                ["Host", "ws.test"],
                ["Connection", "Upgrade"]
            ]
        },
        { status: 101, headers: [], bodyLen: 0 }
    );
    open("f4", "raw.test");
    add({ flow: "f4", seq: 2, kind: "raw", dir: "c2s", size: 3, b64: "AQID" });
    add({ flow: "f4", seq: 3, kind: "raw", dir: "s2c", size: 2, b64: "BAU=" });
    open("f5", null, { tls: false, host: "plain.test" });
    exchange("f5", 2, { method: "GET", url: "/p", headers: [["Host", "plain.test"]] }, textRes(200, [], "plain"));
    open("f6", null, { dest: "9.9.9.9:443" });
    exchange("f6", 2, { method: "GET", url: "/ip", headers: [["Host", "9.9.9.9"]] }, textRes(200, [], "ip"));
    add({ flow: "f6", seq: 9, kind: "close", c2sBytes: 1, s2cBytes: 1 });
    lines.push("not json at all");
    fs.writeFileSync(path.join(dir, "flows.jsonl"), lines.join("\n") + "\n");
    return { big, binary };
}

// ---- helpers ----------------------------------------------------------------------------------------------------

let work;
let captureDir;
let bodies;
let outDir;

before(async () => {
    work = fs.mkdtempSync(path.join(os.tmpdir(), "capture-to-module-test-"));
    captureDir = path.join(work, "capture");
    fs.mkdirSync(captureDir);
    bodies = buildCapture(captureDir);
    outDir = path.join(work, "out");
    fs.mkdirSync(outDir);
});

after(() => {
    fs.rmSync(work, { recursive: true, force: true });
});

const options = (extra = {}) => ({
    ...parseArgs([captureDir, "--id", "syn", "--name", "Synthetic", "--out", outDir]),
    ...extra
});
const read = (...parts) => fs.readFileSync(path.join(outDir, ...parts));
const text = (...parts) => read(...parts).toString("utf8");

// ---- generated files ------------------------------------------------------------------------------------------

test("manifest, fixtures and routes are generated", async () => {
    const result = await generate(options());
    const manifest = JSON.parse(text("syn", "backend.json"));
    assert.equal(manifest.id, "syn");
    assert.equal(manifest.name, "Synthetic");
    assert.equal(manifest.enabled, false);
    assert.deepEqual(manifest.appIds, []);
    assert.deepEqual(manifest.hosts, ["one.test", "two.test"]);
    assert.match(text("syn", "backend.json"), /\r\n/);
    assert.equal(result.hosts.length, 2);

    const main = text("syn", "main.ts");
    assert.match(main, /\r\n/);
    assert.doesNotMatch(main, /TODO/i);
    assert.match(main, /customise:/);
    // grouped by host, id segments turned into parameters, trailing slash dropped
    assert.match(main, /\/items\/:id"/);
    assert.match(main, /\/users\/:id\/profile"/);
    assert.match(main, /"\/big"/);
    assert.doesNotMatch(main, /"\/items\/3f2b8c1e/);
    assert.match(main, /req\.param\("id"\) === "3f2b8c1e/);
    assert.match(main, /path parameters: :id/);
    // not emulated list
    assert.match(main, /ws\.test: GET \/socket\?t=1 \(HTTP upgrade/);
    assert.match(main, /raw\.test: raw stream, 3 bytes sent, 2 bytes received/);
    assert.match(main, /plain\.test: GET \/p \(plain HTTP/);
    assert.match(main, /\/cut \(response body was not captured in full\)/);
    assert.doesNotMatch(main, /never-answered/);
    assert.equal(manifest.hosts.includes("ws.test"), false);
});

test("response headers: hop-by-hop, relay-set and session headers are dropped, content type kept", async () => {
    const main = text("syn", "main.ts");
    for (const dropped of [
        "Transfer-Encoding",
        "Connection",
        "keep-alive",
        "Content-Length",
        "Date",
        "secret-token",
        "Report-To",
        "Content-Encoding",
        "hunter2"
    ]) {
        assert.equal(main.toLowerCase().includes(dropped.toLowerCase()), false, `${dropped} must not appear`);
    }
    assert.match(main, /not replayed: Set-Cookie/);
    assert.match(main, /Authorization: \(present, not recorded here\)/);
    assert.match(main, /"application\/json"/);
    assert.match(main, /\["ETag", "\\"abc\\""\]|\["ETag", '"abc"'\]/);
    assert.match(main, /res\.empty\(204, \[\["X-Saved", "yes"\]\]\)/);
});

test("fixtures are byte-exact, decoded, one per distinct body", async () => {
    const files = fs.readdirSync(path.join(outDir, "syn", "fixtures")).filter((f) => f !== ".gitattributes");
    const byContent = new Map(files.map((f) => [sha(read("syn", "fixtures", f)), f]));
    assert.equal(byContent.size, files.length);
    const expected = {
        gunzipped: bodies.big,
        binary: bodies.binary,
        compact: Buffer.from('{ "id": "a",  "n": 1 }'),
        text: Buffer.from("seven")
    };
    for (const [label, bytes] of Object.entries(expected)) {
        assert.ok(byContent.has(sha(bytes)), `fixture for ${label}`);
    }
    assert.match(byContent.get(sha(bodies.big)), /\.json$/);
    assert.match(byContent.get(sha(bodies.binary)), /\.bin$/);
    assert.match(byContent.get(sha(Buffer.from("seven"))), /\.txt$/);
    assert.equal(text("syn", "fixtures", ".gitattributes").trim(), "* -text");
});

test("same path on another host and query variants are kept apart", async () => {
    const main = text("syn", "main.ts");
    assert.match(main, /forHost\("one\.test"\)/);
    assert.match(main, /forHost\("two\.test"\)/);
    assert.match(main, /req\.query === "a=1"/);
    assert.match(main, /req\.query === "a=2"/);
    assert.match(main, /req\.param\("id"\) === "7"/);
    assert.match(main, /selected by the query/);
});

test("an existing module folder is only replaced with --force", async () => {
    await assert.rejects(() => generate(options()), /already exists/);
    fs.writeFileSync(path.join(outDir, "syn", "fixtures", "stale.txt"), "stale");
    fs.mkdirSync(path.join(outDir, "syn", "modules"));
    fs.writeFileSync(path.join(outDir, "syn", "modules", "keep.ts"), "// mine\n");
    await generate(options({ force: true }));
    assert.equal(fs.existsSync(path.join(outDir, "syn", "fixtures", "stale.txt")), false);
    assert.equal(fs.existsSync(path.join(outDir, "syn", "modules", "keep.ts")), true);
});

test("host filter selects and excludes hosts", async () => {
    await generate(options({ id: "only-two", hostFilter: "two.test" }));
    assert.deepEqual(JSON.parse(text("only-two", "backend.json")).hosts, ["two.test"]);
    const single = text("only-two", "main.ts");
    assert.doesNotMatch(single, /forHost/);
    assert.match(single, /exchanges on hosts outside the host selection/);

    await generate(options({ id: "not-two", hostFilter: "*.test,!two.test" }));
    assert.deepEqual(JSON.parse(text("not-two", "backend.json")).hosts, ["one.test"]);
});

test("argument errors", () => {
    assert.throws(() => parseArgs([captureDir, "--name", "x"]), /--id/);
    assert.throws(() => parseArgs([captureDir, "--id", "Bad_Id", "--name", "x"]), /--id/);
    assert.throws(() => parseArgs([captureDir, "--id", "ok"]), /--name/);
    assert.throws(() => parseArgs(["--id", "ok", "--name", "x"]), /capture/);
    assert.throws(() => parseArgs([captureDir, "--id", "ok", "--name", "x", "--bogus"]), /unknown option/);
    assert.deepEqual(
        parseArgs([captureDir, "--id", "ok", "--name", "x", "--app-ids", "480, 3678970"]).appIds,
        [480, 3678970]
    );
});

// ---- project checks and the embedded runtime on a temporary Backends tree ------------------------------------------

function makeTree(parent) {
    const root = path.join(parent, "tree");
    fs.mkdirSync(root);
    for (const entry of [
        "framework",
        "tests/contracts.ts",
        "tests/test-globals.d.ts",
        "tests/vm/lib",
        "runtime-globals.d.ts",
        "tsconfig.json",
        "eslint.config.js",
        "prettier.config.js",
        ".prettierignore"
    ]) {
        fs.cpSync(path.join(BACKENDS, entry), path.join(root, entry), { recursive: true });
    }
    fs.writeFileSync(path.join(root, "package.json"), '{ "type": "module" }\n');
    fs.appendFileSync(path.join(root, ".prettierignore"), "package.json\n");
    fs.symlinkSync(path.join(BACKENDS, "node_modules"), path.join(root, "node_modules"), "junction");
    return root;
}

function removeTree(root) {
    fs.rmdirSync(path.join(root, "node_modules"));
    fs.rmSync(root, { recursive: true, force: true });
}

function run(root, script, args) {
    return spawnSync(process.execPath, [path.join(root, "node_modules", ...script), ...args], {
        cwd: root,
        encoding: "utf8"
    });
}

// Generates `capture` into a fresh tree, runs tsc, eslint and prettier, then the VM suite with `expectations`.
async function verifyInTree(name, capture, expectations) {
    const parent = fs.mkdtempSync(path.join(os.tmpdir(), "capture-to-module-tree-"));
    const root = makeTree(parent);
    try {
        await generate({ ...parseArgs([capture, "--id", name, "--name", name, "--out", root]) });
        const tsc = run(root, ["typescript", "bin", "tsc"], ["--noEmit"]);
        assert.equal(tsc.status, 0, `tsc: ${tsc.stdout}${tsc.stderr}`);
        const lint = run(root, ["eslint", "bin", "eslint.js"], ["."]);
        assert.equal(lint.status, 0, `eslint: ${lint.stdout}${lint.stderr}`);
        const pretty = run(root, ["prettier", "bin", "prettier.cjs"], ["--check", name]);
        assert.equal(pretty.status, 0, `prettier: ${pretty.stdout}${pretty.stderr}`);

        if (!fs.existsSync(HARNESS)) {
            return "no-harness";
        }
        const suite = path.join(root, "tests", "vm", "gentest");
        fs.mkdirSync(path.join(suite, "fixtures"), { recursive: true });
        fs.cpSync(path.join(root, name, "fixtures"), path.join(suite, "fixtures"), { recursive: true });
        fs.writeFileSync(path.join(suite, "fixtures", "expect.json"), JSON.stringify(expectations));
        const moduleSource = fs.readFileSync(path.join(root, name, "main.ts"), "utf8");
        assert.ok(moduleSource.includes('"../framework/backend"'));
        fs.writeFileSync(
            path.join(suite, "module.ts"),
            moduleSource.replace('"../framework/backend"', '"../../../framework/backend"')
        );
        fs.copyFileSync(path.join(HERE, "vm-suite.ts.txt"), path.join(suite, "main.ts"));
        const compile = spawnSync(HARNESS, ["compile", root], { encoding: "utf8" });
        assert.equal(compile.status, 0, `compile: ${compile.stdout}${compile.stderr}`);
        assert.match(compile.stdout, new RegExp(`PASS compile ${name}`));
        const vm = spawnSync(HARNESS, ["test", root, "gentest"], { encoding: "utf8" });
        assert.equal(vm.status, 0, `vm: ${vm.stdout}${vm.stderr}`);
        assert.doesNotMatch(vm.stdout, /FAIL/);
        const passed = Number(/passed (\d+)/.exec(vm.stdout)[1]);
        assert.ok(passed >= expectations.length * 4, `expected ${expectations.length * 4} checks, ran ${passed}`);
        const tail = (out, n) =>
            out
                .trim()
                .split("\n")
                .slice(-n)
                .map((l) => l.trim())
                .join(" | ");
        console.log(`VM ${name}: ${tail(vm.stdout, 1)}; ${tail(compile.stdout, 2)}`);
        return "vm";
    } finally {
        removeTree(root);
        fs.rmSync(parent, { recursive: true, force: true });
    }
}

function expectation(name, host, method, url, reqBody, status, resBody, contentType) {
    const [p, q = ""] = url.split("?");
    return {
        name,
        kind: "respond",
        host,
        method,
        path: p,
        query: q,
        bodyB64: Buffer.from(reqBody ?? "").toString("base64"),
        status,
        bodyLen: resBody.length,
        bodySha256: resBody.length === 0 ? "" : sha(resBody),
        contentType
    };
}

test("generated module passes tsc, eslint, prettier, compiles and replays identically in the VM (synthetic capture)", async () => {
    const expectations = [
        expectation(
            "item a",
            "one.test",
            "GET",
            `/items/${UUID_A}`,
            "",
            200,
            Buffer.from('{ "id": "a",  "n": 1 }'),
            "application/json"
        ),
        expectation(
            "item b",
            "one.test",
            "GET",
            `/items/${UUID_B}`,
            "",
            200,
            Buffer.from('{"id":"b"}'),
            "application/json"
        ),
        expectation("user 7", "one.test", "GET", "/users/7/profile", "", 200, Buffer.from("seven"), "text/plain"),
        expectation("user 8", "one.test", "GET", "/users/8/profile", "", 200, Buffer.from("eight"), "text/plain"),
        expectation("query 1", "one.test", "GET", "/q?a=1", "", 200, Buffer.from("first"), "text/plain"),
        expectation("query 2", "one.test", "GET", "/q?a=2", "", 200, Buffer.from("second"), "text/plain"),
        expectation("other host", "two.test", "GET", "/q?a=1", "", 200, Buffer.from("two-first"), "text/plain"),
        expectation("big gzip", "one.test", "GET", "/big", "", 200, bodies.big, "application/json"),
        expectation(
            "big trailing slash, mixed case host",
            "ONE.test",
            "GET",
            "/big/",
            "",
            200,
            bodies.big,
            "application/json"
        ),
        expectation("binary", "one.test", "GET", "/blob", "", 200, bodies.binary, "application/octet-stream"),
        expectation("empty 204", "one.test", "POST", "/save", '{"x":  1}', 204, Buffer.alloc(0), null),
        {
            name: "unknown path",
            kind: "fallthrough",
            host: "one.test",
            method: "GET",
            path: "/nope",
            query: "",
            bodyB64: ""
        },
        {
            name: "unknown host",
            kind: "fallthrough",
            host: "elsewhere.test",
            method: "GET",
            path: "/big",
            query: "",
            bodyB64: ""
        },
        {
            name: "wrong method",
            kind: "fallthrough",
            host: "one.test",
            method: "DELETE",
            path: "/big",
            query: "",
            bodyB64: ""
        }
    ];
    const mode = await verifyInTree("gen-syn", captureDir, expectations);
    if (mode === "no-harness") {
        console.warn("VM harness not built: skipped the runtime part");
    }
});

test(
    "generated module replays a real capture identically",
    { skip: !fs.existsSync(path.join(REAL_CAPTURE, "flows.jsonl")) },
    async () => {
        const expectations = [];
        const flows = new Map();
        for (const line of fs.readFileSync(path.join(REAL_CAPTURE, "flows.jsonl"), "utf8").split("\n")) {
            if (line.trim() === "") {
                continue;
            }
            const rec = JSON.parse(line);
            const flow = flows.get(rec.flow) ?? { reqs: new Map() };
            flows.set(rec.flow, flow);
            if (rec.kind === "open") {
                flow.sni = rec.sni;
            } else if (rec.kind === "req") {
                flow.reqs.set(rec.seq, rec);
            } else if (
                rec.kind === "res" &&
                rec.status >= 200 &&
                rec.status !== 304 &&
                flow.reqs.has(rec.reqSeq) &&
                flow.sni
            ) {
                const req = flow.reqs.get(rec.reqSeq);
                const [p, q = ""] = req.url.split("?");
                const body =
                    rec.body != null
                        ? Buffer.from(rec.body, "utf8")
                        : rec.bodyB64 != null
                          ? Buffer.from(rec.bodyB64, "base64")
                          : Buffer.alloc(0);
                const ct = (rec.headers.find((h) => h[0].toLowerCase() === "content-type") ?? [null, null])[1];
                const e = expectation(
                    `${req.method} ${flow.sni}${req.url} #${expectations.length}`,
                    flow.sni,
                    req.method,
                    req.url,
                    req.body ?? "",
                    rec.status,
                    body,
                    ct
                );
                e.path = p.length > 1 && p.endsWith("/") ? p.substring(0, p.length - 1) : p;
                e.query = q;
                expectations.push(e);
            }
        }
        assert.ok(expectations.length > 10);
        const mode = await verifyInTree("gen-sample", REAL_CAPTURE, expectations);
        if (mode === "no-harness") {
            console.warn("VM harness not built: skipped the runtime part");
        }
    }
);
