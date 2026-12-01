// Capture-to-module generator: turns a captured relay session into a backend module skeleton.
//
//   npm run gen -- <captureDir|flows.jsonl> --id <moduleId> --name <name> [--host-filter <patterns>] [--app-ids <ids>]
//                  [--out <dir>] [--force]
//
// Writes <out>/<id>/backend.json (enabled: false), main.ts and fixtures/. <out> defaults to the Backends folder.
import console from "node:console";
import fs from "node:fs";
import path from "node:path";
import process from "node:process";
import { fileURLToPath } from "node:url";
import { readCapture } from "./capture.mjs";
import { backendJson, formatTypeScript, mainSource } from "./emit.mjs";
import { buildRoutes } from "./routes.mjs";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const BACKENDS_ROOT = path.resolve(HERE, "..", "..");

const USAGE = `usage: npm run gen -- <captureDir|flows.jsonl> --id <moduleId> --name <name> [options]
  --host-filter <patterns>  comma separated host names or *.suffix patterns; prefix with ! to exclude
  --app-ids <ids>           comma separated AppIDs written to backend.json (default: none)
  --out <dir>               folder that receives <id>/ (default: the Backends folder)
  --force                   replace the generated files of an existing module folder`;

export function parseArgs(argv) {
    const options = {
        input: null,
        id: null,
        name: null,
        hostFilter: null,
        appIds: "",
        out: BACKENDS_ROOT,
        force: false
    };
    const valued = {
        "--id": "id",
        "--name": "name",
        "--host-filter": "hostFilter",
        "--app-ids": "appIds",
        "--out": "out"
    };
    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        if (arg === "--force") {
            options.force = true;
        } else if (Object.hasOwn(valued, arg)) {
            if (i + 1 >= argv.length) {
                throw new Error(`${arg} needs a value`);
            }
            i = i + 1;
            options[valued[arg]] = argv[i];
        } else if (arg.startsWith("--")) {
            throw new Error(`unknown option ${arg}`);
        } else if (options.input == null) {
            options.input = arg;
        } else {
            throw new Error(`unexpected argument ${arg}`);
        }
    }
    if (options.input == null) {
        throw new Error("a capture folder or flows.jsonl is required");
    }
    if (options.id == null || !/^[a-z0-9-]{1,40}$/.test(options.id)) {
        throw new Error("--id is required and must match [a-z0-9-]{1,40}");
    }
    if (options.name == null || options.name.trim() === "") {
        throw new Error("--name is required");
    }
    const ids = options.appIds
        .split(",")
        .map((s) => s.trim())
        .filter((s) => s !== "");
    if (ids.some((s) => !/^\d+$/.test(s))) {
        throw new Error("--app-ids must be a comma separated list of numbers");
    }
    options.appIds = ids.map(Number);
    options.out = path.resolve(options.out);
    return options;
}

// Import path of the framework as seen from <out>/<id>/main.ts.
function frameworkImport(out, id) {
    const local = path.join(out, "framework", "backend.ts");
    const target = fs.existsSync(local) ? local : path.join(BACKENDS_ROOT, "framework", "backend");
    const relative = path.relative(path.join(out, id), target).split(path.sep).join("/");
    return relative.replace(/\.ts$/, "");
}

export async function generate(options) {
    const moduleDir = path.join(options.out, options.id);
    if (fs.existsSync(moduleDir) && !options.force) {
        throw new Error(`${moduleDir} already exists; pass --force to replace its generated files`);
    }
    const capture = readCapture(options.input);
    const built = buildRoutes(capture.exchanges, { hostFilter: options.hostFilter });
    if (built.routes.length === 0) {
        throw new Error("the capture holds no replayable HTTP exchange for the selected hosts");
    }
    const filteredCount = built.skipped.filter((s) => s.kind === "filtered").length;
    const stats = { ...capture.stats, exchanges: capture.exchanges.length - filteredCount };
    const source = mainSource({
        id: options.id,
        routes: built.routes,
        hosts: built.hosts,
        skipped: built.skipped,
        opaque: capture.opaque,
        stats,
        frameworkImport: frameworkImport(options.out, options.id),
        filteredCount
    });
    const formatted = await formatTypeScript(source, path.join(BACKENDS_ROOT, "main.ts"));
    const manifest = backendJson({
        id: options.id,
        name: options.name.trim(),
        appIds: options.appIds,
        hosts: built.hosts
    });

    const fixturesDir = path.join(moduleDir, "fixtures");
    fs.rmSync(fixturesDir, { recursive: true, force: true });
    fs.mkdirSync(fixturesDir, { recursive: true });
    for (const [file, data] of built.fixtures) {
        fs.writeFileSync(path.join(fixturesDir, file), data);
    }
    // Fixtures are byte-exact copies: keep git from normalising their line endings.
    fs.writeFileSync(path.join(fixturesDir, ".gitattributes"), "* -text\n");
    fs.writeFileSync(path.join(moduleDir, "main.ts"), formatted);
    fs.writeFileSync(path.join(moduleDir, "backend.json"), manifest.replace(/\n/g, "\r\n"));
    return {
        moduleDir,
        routes: built.routes.length,
        hosts: built.hosts,
        fixtures: built.fixtures.size,
        capture,
        skipped: built.skipped
    };
}

async function main() {
    let options;
    try {
        options = parseArgs(process.argv.slice(2));
    } catch (error) {
        console.error(`error: ${error.message}\n${USAGE}`);
        return 2;
    }
    try {
        const result = await generate(options);
        console.log(
            `module ${options.id}: ${result.routes} routes, ${result.fixtures} fixtures, ${result.hosts.length} hosts -> ${result.moduleDir}`
        );
        console.log(`hosts: ${result.hosts.join(", ")}`);
        console.log(
            "backend.json has enabled: false; set it to true (and fill appIds) when the module should claim traffic."
        );
        return 0;
    } catch (error) {
        console.error(`error: ${error.message}`);
        return 1;
    }
}

if (process.argv[1] != null && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    process.exitCode = await main();
}
