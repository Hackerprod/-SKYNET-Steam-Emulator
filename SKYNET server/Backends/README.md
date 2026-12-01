# Backend Modules

A backend module answers the web requests a game sends to its own online service, so the game keeps working when
that service is gone or unreachable. A module is a small TypeScript program that runs inside the server, in the same
embedded runtime the Game Coordinator scripts use. This folder holds the shared framework, the typings of the host
functions, the tooling, and one folder per module.

```text
Backends/
  framework/                 shared TypeScript framework, compiled into every module
  runtime-globals.d.ts       the be* host functions (typings only)
  tests/
    vm/                      test suites that run inside the real runtime (see Testing)
    contracts.ts             type-level contract of the module API
  tools/
    run-vm-tests.ps1         build and run the VM suites, compile every module
    verify-host-functions.ps1  drift check: .d.ts vs C# host vs test harness
    verify-backends-boundaries.ps1  modules may not call be* functions
    vm-harness/              console harness with an in-memory fake of the host functions
  package.json tsconfig.json eslint.config.js prettier.config.js
  _selftest/                 disabled sample module; compiled by every module check, never claims traffic
  <id>/                      one folder per module
    backend.json             manifest
    main.ts                  entry point
    modules/*.ts             optional extra source files
    fixtures/**              response bodies and other static files (any file type)
```

Folders whose name starts with `_` are ignored by the module catalog. `_selftest` is a small working example of a
module (routes, `store`, `fixture`, `jsonOrFail`): `tools/run-vm-tests.ps1` and `--verify-backends` compile it with the
real runtime, so the module compile check never skips. To try it as a module, copy it to `<id>`, set `id` and
`enabled: true` in its `backend.json`.

## How a request flows

1. The game connects through the relay (the network redirect of the game process). After the TLS handshake the relay
   knows the server name (SNI). If a module lists that name in `hosts`, the relay stops being a transparent pipe for
   that connection and parses each HTTP request.
2. The server runs the module's `handle()` with the request. The module either answers (`beRespond`) or does not
   (`beFallthrough`, or no route matched). A request that is not answered is forwarded to the real server unchanged.
3. Request and response are recorded in the capture session like any other flow, tagged with the module id and
   `emulated`, `forward` or `error`.

Limits worth knowing:

- Only TLS connections that send SNI are claimed. Plain `http://` and clients that connect to a bare IP are not.
- The relay only sees connections the game actually opens. If the game resolves the service domain itself and the
  domain no longer exists, there is no connection to claim.
- The relay redirects all public TCP traffic of the game while a module is active, not only claimed hosts. Unclaimed
  hosts stay byte-transparent.
- Upgrade requests (WebSocket) are always forwarded; modules never see them.
- A connection leaves the module path for good, and stays byte-transparent for the rest of that keep-alive connection,
  on an upgrade, CONNECT, HTTP/2, a request or response over 8 MiB, or an HTTP parse error. The capture still records
  the traffic in full, and every request and response recorded after the switch carries `backend.mode = "demoted"`
  (plus the module and the reason) instead of a module marker; the connection also gets a `backend-demoted` note.
- `beReqText` decodes at most 64 MiB: a compressed body that expands further is invalid input (it returns null).
- When the real server of a claimed host cannot be reached (connect or TLS handshake over 5 s), the client gets a 502
  and the exchange is recorded as `error`.
- Exactly one request runs in a module at a time (per-module lock). State kept in module-level variables is lost when
  the module files change (hot reload) or the server restarts; use `store` for anything that must survive.
- A compile error, an exception thrown by a handler (other than `failure`), a host-function fault (see Errors) or
  hitting the instruction/time budget answers HTTP 500 and the host stays claimed. The module keeps working on the next request.
- The live server runs from its build output: edit the copy under the output `Backends` folder to see changes without
  a rebuild. Files are re-checked on every request (path, size, modification time).

## backend.json

```json
{
    "id": "example-api",
    "name": "Example web backend",
    "enabled": true,
    "appIds": [480],
    "hosts": ["api.example.test", "auth.example.test", "*.wild.example.test"]
}
```

- `id` is the folder name, `[a-z0-9-]{1,40}`.
- `hosts` are exact names or `*.suffix` (any name with at least one extra label, not the suffix itself),
  case-insensitive, no ports. If two modules claim a host the smaller id wins.
- `appIds` select which games get the relay for this module.
- `enabled: false` switches the module off; the file is the only switch.

## Writing a module

`main.ts` registers routes and exports `handle`:

```ts
import { backend, res, store, time, fixture, failure, fallthrough } from "../framework/backend";

const app = backend();

app.get("/data/time/v1", () => res.json({ utcTime: time.isoNow() }));
app.get("/items/:id", (req) => res.json({ id: req.param("id"), page: req.queryParam("page") }));
app.post("/save/:slot", (req) => {
    const body = req.json();
    store.put("saves", req.param("slot"), body);
    return res.empty(204);
});
app.get("/config", () => res.json(fixture("config.json")));
app.get("/must-exist/:id", (req) => {
    const doc = store.get("docs", req.param("id"));
    if (doc == null) {
        throw failure(404, "unknown document");
    }
    return res.json(doc);
});
app.any("/*rest", () => fallthrough());

export async function handle(): Promise<boolean> {
    return await app.dispatch();
}
```

Import only from `../framework/backend`. Modules must not call `be*` functions directly (checked by
`tools/verify-backends-boundaries.ps1`). Extra source files go in `<id>/modules/` and are compiled with the module;
their exported names are shared with the module, so keep function names unique across files.

### Routing

- `app.route(method, pattern, handler)`, plus `get`, `post`, `put`, `del`, `head`, `any` (`"*"` matches every method).
- Patterns match the path only (not the query). Segments: literal (exact, case-sensitive), `:name` (one segment),
  `*name` or `*` (the rest of the path, may be empty, must be last). `req.param("name")` returns the percent-decoded
  value, `""` when absent. A trailing `/` is ignored.
- The first matching route in registration order wins. No match means forward to the real server.
- `app.use(fn)` runs before routing; a returned response or `fallthrough()` ends dispatch, `null`/`undefined`
  continues.
- A handler may be a plain function or `async`. It returns a response from `res`, `fallthrough()`, or nothing (which
  forwards). Any other return value answers 500 with a clear message.

### Request

`method`, `host`, `path` (still percent-encoded), `query` (without `?`), `session`, `clientIp`, `pid`, `tls`,
`body` (`Uint8Array`, as sent: still content-encoded, de-chunked), `header(name)` (case-insensitive, first value or
`null`), `headers()` (`string[][]`), `queryParam(name)` (decoded or `null`), `param(name)`, `text()` (body decoded per
`Content-Encoding` gzip/deflate/br as UTF-8; `null` when the encoding is unsupported or the data is corrupt),
`json()` (parsed body, `null` when the body is not valid JSON) and `jsonOrFail()`.

Invalid input is an ordinary value, not an error: `req.json()` of a body that is not JSON is `null`, and the handler
decides. `req.jsonOrFail()` is the one-line form: it throws `failure(400, "invalid JSON body")` when `json()` is
`null`.

```ts
app.post("/save", (req) => {
    const body = req.jsonOrFail(); // 400 {"error":"invalid JSON body"} when the body is not JSON
    return res.json({ saved: body.name });
});
```

### Responses

`res.json(body, status = 200, headers = [])`, `res.text(body, status = 200, contentType, headers)`,
`res.bytes(body, contentType, status = 200, headers)`, `res.empty(status = 204, headers)` (no body, no
Content-Type), `res.status(code, message)` (JSON `{"error": message}`), `res.notFound(message)`,
`res.withHeaders(response, extra)`. Headers are `string[][]` pairs such as `[["Etag", "x"]]`. A `Content-Type` you
pass wins over the default. `Date`, `Content-Length` and `Connection` are set by the relay.

`fallthrough()` hands the request to the real server.

### Errors

`class extends Error` does not work in the runtime. Use `throw failure(status, message)`: the dispatcher answers it
with `res.status(status, message)`. Anything else that is thrown ends in the host's HTTP 500 path (recorded as
`error`). `isFailure(value)` tests a caught value.

Host functions never throw into the script. Invalid input data (malformed JSON, base64 or hex text, bytes that are
not UTF-8, a key RSA cannot use, a request body with a corrupt or unsupported `Content-Encoding`) makes the helper
return `null` and nothing else: the request is not marked failed, so the module can answer 400 itself. Any other
host-function failure is a fault of the host or of the module (a bug, an I/O error such as a missing fixture file, an
argument of the wrong type): it is recorded, the helper returns `null`, the handler runs on and the request is answered
with HTTP 500 and the `error` marker after the handler returns.

### Helpers

- `store.get(collection, id)` (value or `null`), `store.put`, `store.delete` (boolean), `store.list(collection,
prefix = "", limit = 100)` (`[{ id, value }]` ordered by id). Per module, durable, values are JSON up to 4 MiB.
  There is no counter: read, add one, write back (the module lock makes it safe).
- `json.parse` (`null` for text that is not JSON), `json.stringify` (compact only), `json.keys`, `json.get(value, "a.b.0.c", fallback)`,
  `json.isObject`, `json.asString`, `json.asNumber`.
- `enc.utf8`, `enc.utf8Text` (`null` for bytes that are not UTF-8), `enc.base64`, `enc.fromBase64` (both alphabets,
  padding optional; `null` for text that is not base64), `enc.base64Url` (no padding), `enc.hex`, `enc.fromHex`
  (`null` for non-hex text).
- `crypto.sha256`, `crypto.hmacSha256`, `crypto.randomBytes`, `crypto.randomId(length)` (`[A-Za-z0-9]`),
  `crypto.uuid()` (v4 from random bytes), `crypto.rsaEncrypt(publicKeyPem, data, "pkcs1" | "oaep")` (OAEP is SHA-1; `null` for a key that is not a usable
  public key).
- `jwt.signHs256(claims, secretBytes)` (header `{"alg":"HS256","typ":"JWT"}`, claims in insertion order),
  `jwt.verifyHs256(token, secretBytes, checkExpiry = true)` (claims or `null`), `jwt.decode(token)`
  (`{ header, payload }` or `null`, no signature check).
- `time.nowMs()`, `time.nowSec()`, `time.iso(ms)`, `time.isoNow()` (`yyyy-MM-ddTHH:mm:ss.fffZ`).
- `log.info`, `log.warn`, `log.error` (shown in the backend console, cut at 8 KiB).
- `fixtures.exists`, `fixtures.bytes`, `fixtures.text`, `fixtures.json`, and `fixture(path)` (JSON files parsed,
  anything else as text). Paths are relative to `<id>/fixtures/`, use `/`, no `..`.

## Capture-derived fixtures

Captures (`Data\Captures\<session>\flows.jsonl` and the `bodies\` sidecar files) hold the real exchanges.
To emulate a service from a capture:

1. Pick the hosts that carry the service (not CDN or anti-cheat hosts) and list them in `backend.json`.
2. For each distinct `(method, path)` pair copy the recorded response body into `fixtures/` (keep the status and the
   headers worth keeping, such as `Content-Type` and `Etag`).
3. Add one route per pair that returns the fixture: `app.get("/path", () => res.json(fixture("name.json")))`.
4. Replace the parts that must change per request or per player (timestamps, ids, tokens, counters) with values
   from `time`, `crypto`, `jwt` and `store`. Fixtures are read-only; keep per-player state in `store`.
5. Anything not covered keeps being forwarded to the real server, so a first module can be partial.

When a response embeds another JSON document as a string, keep that inner document pretty-printed in its own fixture
file and wrap it at runtime with `res.json({ result: fixtures.text("inner.json") })`.

## Generating a module from a capture

`npm run gen` turns a captured relay session into a module skeleton, so a first module exists in one command:

```powershell
cd "SKYNET server\Backends"
npm run gen -- "..\Data\Captures\<session>" --id my-service --name "My service" --host-filter "api.example.test,*.auth.example.test"
```

| Argument               | Meaning                                                                                         |
| ---------------------- | ----------------------------------------------------------------------------------------------- |
| `<captureDir>`         | A capture session folder (its `flows.jsonl` and `bodies\`), or the path of a `flows.jsonl` file |
| `--id`, `--name`       | Module id (`[a-z0-9-]{1,40}`) and display name; both required                                   |
| `--host-filter <list>` | Comma separated names or `*.suffix` patterns to keep; a `!` prefix excludes. Default: all hosts |
| `--app-ids <list>`     | Comma separated AppIDs for `backend.json` (default: none)                                       |
| `--out <dir>`          | Folder that receives `<id>/` (default: this `Backends` folder)                                  |
| `--force`              | Replace `main.ts`, `backend.json` and `fixtures/` of an existing `<id>/`; other files stay      |

Without `--force` the tool refuses to touch an existing `<id>/` folder. It writes:

- `backend.json` with `enabled: false`, so the module never claims traffic until you switch it on, and `hosts` set to the
  server names of the answered exchanges. Hosts that only carried WebSocket upgrades, raw streams, plain HTTP or
  connections without a server name are not claimed.
- `fixtures/`: one file per distinct response body, named `<method>-<path>-<hash>.<ext>` (`.json`, `.txt`, `.html`,
  `.xml`, `.css` or `.bin`). Bodies are de-chunked and `Content-Encoding` is undone, byte for byte. A `.gitattributes` in
  the folder keeps git from normalising their line endings, and `.prettierignore` leaves them alone.
- `main.ts`: one route per distinct `(host, method, path)` that replays the recorded status, `Content-Type` and body
  bytes. Hop-by-hop headers, `Content-Length`, `Content-Encoding`, `Date`, CDN telemetry headers and `Set-Cookie` are not
  replayed. Routes are grouped by host (each group is its own `App`, guarded to that host, because routes match the path
  only), and each has a comment with the observed query, request headers, body size and answer. A `// customise:` comment
  inside every handler marks where to replace the replay with real behaviour. The header comment lists what is not
  emulated and stays forwarded: WebSocket upgrades, raw streams, plain HTTP, hosts without SNI, responses whose body was
  not captured in full.

Path segments that look like ids (a UUID, a run of digits, 16 or more hex digits) become `:id`, `:id2`, ... when the same
method and shape was seen with different values. When one route answered differently, the handler picks the recorded
answer by path parameter, query string and SHA-256 of the request body (only the attributes that differ), and replays the
most recent answer for anything else. `304` answers are ignored.

Then edit `backend.json` (set `enabled`, `appIds`) and read the comments in `main.ts`: values that must change per
request or player (timestamps, ids, tokens, counters) still replay as recorded until you change them (see
Capture-derived fixtures). `npm run gen:test` runs the generator tests, which check a generated module with tsc, eslint
and prettier and replay recorded requests in the VM harness.

## The TypeScript subset

The runtime compiles its own subset of TypeScript, not tsc. Several constructs fail to compile and a few compile but do
the wrong thing silently. `eslint` rejects most of them (`no-restricted-syntax` in `eslint.config.js`); the rest is
here. Everything below was observed with the pinned runtime and is covered by the VM tests where it matters.

Does not compile:

- tuple types (`[string, string][]`): use `string[][]`
- `enum`, `Record<>`, inline `{ [k: string]: T }` (an interface with an index signature works), `instanceof`,
  `class extends Error` (any `extends`), `declare`, `async function` declarations inside a function body
- getters/setters, object-literal method shorthand (`{ f() {} }`): use `f: () => ...`
- optional parameters on arrow functions (`(a, b?: X) =>`): use a default value (`b: X = []`)
- destructuring outside declarations (`for (const [k, v] of map)`, `([k, v]) => ...`), iterating generators
- `readonly` class fields assigned in the constructor, assigning `array.length`
- a union of `Promise` and plain return types for handlers: the framework types handlers as `(req) => any`
- an integer literal beyond 32 bits passed to a `number` parameter (`time.iso(1781918434515)`): use
  `Number("1781918434515")`
- an array literal mixing types (`[1, "a", null]`): declare it as `any[]` first
- narrowing of `T | null` class fields: copy to a local or keep a separate boolean flag
- missing members: `JSON.parse`, `Object.*`, `TextEncoder/TextDecoder`, `btoa`, `encodeURIComponent`, `Date.now`,
  `Date.parse`, `getUTC*`, `String.fromCharCode`, `codePointAt`, `at`, `substr`, `localeCompare`, `trimStart`,
  `Number#toString/toFixed`, `Number.isInteger`, `Array#flat`, `Uint8Array#fill/indexOf/buffer`, `Uint8Array.from`,
  `hasOwnProperty`, `Symbol`, `globalThis`, `structuredClone`, `setTimeout`, the `Promise` global (async functions work,
  `Promise.resolve` does not exist)

Compiles but misbehaves:

- regular expressions only support `RegExp.test`; `replace(/x/g, ...)` and `split(/re/)` silently do nothing. Use
  `replaceAll("x", ...)` and `split("x")` with strings.
- `+` where an operand is `any` (host results, parsed JSON) is a numeric add: `o.a + o.b` of two strings gives 0.
  Build strings with template literals or `String(...)`.
- `i++` on a module-level `let` does not update it; write `i = i + 1`. Class field initialisers (`class A { v = 3 }`)
  do not run; assign in the constructor. `indexOf(x, fromIndex)` ignores `fromIndex`.
- a missing property or `Map.get` miss is `null`; `=== undefined` is never true. Test with `== null`.
- numbers from the host are Int32 or Int64 for integers and Float64 for fractions. An Int32 never `===` a Float64 and a
  Float64 above 2^31 is not `===` an integer literal (`==` is). Host functions return integers as Int32/Int64.
- `JSON.stringify` is compact (the indent argument is ignored), writes non-ASCII as `é` and a quote inside a string
  as `"`: valid JSON, but not byte-identical to Node. `undefined` becomes `null`, a class instance serialises only
  its constructor-assigned fields.
- `s += x` is O(n^2); build large strings with `Array#join`. Per-byte loops over bodies are slow (about 3 us per
  `Uint8Array` access): use the host helpers (`enc`, `crypto`).
- `Uint8Array#subarray` aliases, `slice` copies; a byte array from the host aliases the host buffer.
- the instruction budget, time limit and memory limit are set by the host (currently 100 million instructions, 10 s,
  256 MB per call); recursion depth is limited to 256 frames. A TypeScript `throw` is catchable by TypeScript; host
  functions never throw (see Errors).
- Function names are shared by every source file of a module (renamed on conflict for private helpers, but exported
  names must be unique).
- Compile errors are reported for several files at once and cascade: when a library file fails to compile, every file
  importing it reports "Cannot return 'void'" style errors. Fix the first error in the list, usually a file other than
  the one you were editing.
- Inside the runtime a module's name is its folder path relative to the common root of all source files (`framework`,
  `<id>`, `tests/vm/<suite>`).

Works (checked): `async`/`await` (async arrows and functions, `await` on sync values), try/catch/rethrow with thrown
plain objects, closures, default and rest parameters, spread, optional chaining, `??`, template literals, classes at the
top level (constructor-assigned fields, `implements`), generics, interfaces and type aliases, `Map`, `Set`,
`for..in` over host objects, `for..of` over arrays and `Uint8Array`, `export type { }` re-exports, string
`split/slice/substring/indexOf/includes/startsWith/endsWith/charCodeAt/padStart/repeat/replaceAll(string)`, array
`map/filter/reduce/sort/find/some/every/concat/slice/splice/join/forEach`, `new Uint8Array(number[])`, `Math.*`,
`parseInt`, `Number()`.

## Host functions

Declared in `runtime-globals.d.ts`, implemented by the server host, called only by `framework/`. `be*` values
cross the boundary as: integers Int32 (Int64 when larger), fractions Float64, absent values `null`, byte arrays as
`Uint8Array`, nested arrays and objects as native values (no JSON text except the input of `beJsonParse`).

| Group    | Functions                                                                                                                       |
| -------- | ------------------------------------------------------------------------------------------------------------------------------- |
| Exchange | `beReq()`, `beReqBody()`, `beReqText()`                                                                                         |
| Decision | `beRespond(status, headers, body)`, `beFallthrough()` (the last call wins; none means forward)                                  |
| Data     | `beJsonParse`, `beUtf8Encode`, `beUtf8Decode`, `beBase64Encode(bytes, urlSafe)`, `beBase64Decode`, `beHexEncode`, `beHexDecode` |
| Crypto   | `beSha256`, `beHmacSha256`, `beRandomBytes(n <= 4096)`, `beRsaEncrypt(pem, data, "pkcs1" or "oaep")`                            |
| Storage  | `beDbGet`, `beDbPut`, `beDbDelete`, `beDbList(collection, prefix, limit)`                                                       |
| Fixtures | `beFixtureExists`, `beFixtureBytes`                                                                                             |
| Log      | `beLog(level, message)`                                                                                                         |

The `.d.ts`, the C# registration and the harness fake are three hand-kept copies of this list;
`tools/verify-host-functions.ps1` fails when they differ. Change all three together.

## Testing

```powershell
cd "SKYNET server\Backends"
npm install            # once
npm test               # typecheck, eslint, prettier, boundaries, host-function drift, VM suites
tools\run-vm-tests.ps1 # only the VM suites and the module compile check (needs the .NET SDK, no npm)
```

The VM suites (`tests/vm/<suite>/main.ts`) run inside the same embedded runtime as the server, against the in-memory
fake host of `tools/vm-harness`, so they catch subset problems that tsc cannot see. A suite exports
`async function run(): Promise<string>` and returns the report of `tests/vm/lib/check.ts` (`PASS`/`FAIL` lines).
`call(app, method, path, query, headers, body)` sends a request through an `App` and returns the host decision.
`tools/run-vm-tests.ps1` also compiles every `<id>/main.ts` (and `_selftest`) with the framework. The harness-only functions are the
`beTest*` ones declared in `tests/test-globals.d.ts`; they are never registered by the server.

Module authors can reuse the harness: put a suite under `tests/vm/<name>/` that imports the module's routes, and keep
fixtures in `tests/vm/<name>/fixtures/`.
