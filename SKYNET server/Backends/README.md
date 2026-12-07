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
    verify-battlerite-hygiene.ps1  tracked files of battlerite/: size caps, no game data file types
    battlerite-schema/       generates and verifies the Battlerite web protocol schema
    battlerite-replay/       derives the replay shapes (structure only) from a redacted real capture
    verify-publish-gamedata.ps1    build-publish.cmd: no game data in the published tree or the zip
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

`battlerite` (app 504370) answers the web service of the game: login, boot reads, legal terms (accounts start with them
accepted), names, follow lists, lootboxes, ranked teams, public lobbies, the matchmaking queue and cloud files, plus the
RealTimeMessaging socket and the chat service (XMPP over BOSH on `chat2`: login with the API session, rooms for private
lobbies, group and direct messages, invitations; no friend list or presence). An account starts with the name of the
SKYNET user that owns its Steam id (host function `beSteamUserName`, name only) until the player picks a name, and with
a few starter chests; a chest pays one row of the synthetic table `chestRewards` in `fixtures/config.json`. Success bodies
hold only the payload, as in a real capture; state lives in the module store with fixed caps and inventory changes are
deltas with a new version. Everything is synthetic: no match is ever found (the queue answers "no server in the
region"), and shops, other platforms, posting, uploads and game-server sessions answer `501`. The manifest
claims the API, realtime proxy and chat hosts; the static hosts stay on the real services. The module cannot hold a request
open, so the chat answers every poll at once (the game polls about twice a second); the relay records a run of idle polls
once and counts the rest, and stops recording a connection after 16 MiB. In every run observed the game never opened
the realtime socket (its log says it found no server address for it, and no proxy flow appears in the capture), so the
`/connect` handler is only exercised by the suites. Its manifest switches it on
(`enabled`). Login identity is the Steam account proven by the encrypted app ticket
(`encryptedAppTickets`; without it, one guest account per client address). Operator values come only from
`battlerite/fixtures/config.json`.
Game data of the service never belongs in the repository or the package: the build, `build-publish.cmd` and
`npm test` fail when it appears (`fixtures/gamedata` is only filled in a deployed module).

## How a request flows

1. The game connects through the relay (the network redirect of the game process). After the TLS handshake the relay
   knows the server name (SNI). If a module lists that name in `hosts`, the relay stops being a transparent pipe for
   that connection and parses each HTTP request.
2. The server runs the module's `handle()` with the request. The module either answers (`beRespond`) or does not
   (`beFallthrough`, or no route matched). A request that is not answered is forwarded to the real server unchanged.
3. Request and response are recorded in the capture session like any other flow, tagged with the module id and
   `emulated`, `forward` or `error`. A module may mark an answer that carried nothing (an empty poll) with the header
   `X-Skynet-Idle`: the relay removes it, records the first of a run of such exchanges and writes one note with the count.

Limits worth knowing:

- Only TLS connections that send SNI are claimed. Plain `http://` and clients that connect to a bare IP are not.
- The relay only sees connections the game actually opens. If the game resolves the service domain itself and the
  domain no longer exists, there is no connection to claim.
- The launcher redirects only the hosts the module lists (the hook matches the names the game resolved against the
  `hosts` patterns) while a module is active; a host the game reaches by a literal address, or that was resolved
  asynchronously through an API the hook does not see, is not redirected and not claimed. The network capture
  redirects everything; its unclaimed hosts stay byte-transparent.
  The launcher decides on its own, per launch, from `GET /api/backends/for-app/{appId}`; the player sees nothing.
- A WebSocket upgrade request is shown to the module only when it has a `ws` route for the path (see WebSockets); any
  other upgrade request is forwarded and recorded as raw frames, as before.
- A connection leaves the module path for good, and stays byte-transparent for the rest of that keep-alive connection,
  on an upgrade the module does not accept, CONNECT, HTTP/2, a request or response over 8 MiB, or an HTTP parse error. The capture still records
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
- `encryptedAppTickets: true` (boolean, default false) opts the module in to Steam ticket identity. The server then creates a
  ticket key for each of the module's apps if the ini has none (at startup and before a ticket is issued), so the game's
  `RequestEncryptedAppTicket` succeeds without an operator edit (a published sample key such as Spacewar's is replaced). Tickets of
  these apps ignore client user data and carry a keyed tag. Without the flag nothing changes: no key, `AccessDenied`.
- `entryVersion` (integer, optional, absent means 1) is the layout version of the module. A server that does not know the number
  lists the module with an error instead of running it.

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
files may declare and export functions with the same name (`handle` in two files): the runtime links each call to the
function of the file that declares it. Exported class names must be unique across files (see "The TypeScript subset").

### Routing

- `app.route(method, pattern, handler)`, plus `get`, `post`, `put`, `del`, `head`, `any` (`"*"` matches every method).
- Patterns match the path only (not the query). Segments: literal (exact, case-sensitive), `:name` (one segment),
  `*name` or `*` (the rest of the path, may be empty, must be last). `req.param("name")` returns the percent-decoded
  value, `""` when absent. A trailing `/` is ignored. A path segment with a malformed escape (a `%` not followed by two
  hex digits, bytes that are not UTF-8) answers `400 {"error":"malformed percent-encoding in the path"}`; `use()` guards
  run before this check.
- The first matching route in registration order wins. No match means forward to the real server.
- `app.use(fn)` runs before routing; a returned response or `fallthrough()` ends dispatch, `null`/`undefined`
  continues (type `Guard`).
- A handler (type `Handler`) may be a plain function or `async` and returns a response from `res` or `fallthrough()`.
  The type does not admit `null`, `undefined` or any other value; one that arrives anyway (an untyped handler) forwards
  for `null`/`undefined` and answers 500 with a clear message otherwise.

### Request

`method`, `host`, `path` (still percent-encoded), `query` (without `?`), `session`, `clientIp`, `pid`, `tls`,
`body` (`Uint8Array`, as sent: still content-encoded, de-chunked), `header(name)` (case-insensitive, first value or
`null`), `headers()` (`[string, string][]`), `queryParam(name)` (first value, decoded as a form: `+` is a space, a malformed `%` escape stays literal, bytes that are not UTF-8 become U+FFFD; `null` when absent), `param(name)`, `text()` (body decoded per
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
`res.withHeaders(response, extra)`. Headers are `[string, string][]` pairs such as `[["Etag", "x"]]`. A `Content-Type` you
pass wins over the default. `Date`, `Content-Length` and `Connection` are set by the relay.

`fallthrough()` hands the request to the real server.

### Errors

`Failure` is a class that extends `Error` with a `status` field. Use
`throw failure(status, message)` (the same as `throw new Failure(status, message)`): the dispatcher tests it with
`instanceof Failure` and answers it with `res.status(status, message)`. Anything else that is thrown ends in the host's HTTP 500
path (recorded as `error`). `isFailure(value)` is `value instanceof Failure`; a module may use `instanceof` itself.

Invalid input data (malformed base64 or hex text, bytes that are not UTF-8, a key RSA cannot use, a request body
with a corrupt or unsupported `Content-Encoding`) makes the helper return `null` and nothing else: the request is not
marked failed, so the module can answer 400 itself. `json.parse` of text that is not JSON is `null` too. A malformed
escape in a request path is the framework's own 400; a module that calls `decodeURIComponent` on its own data must
catch the `URIError` itself (see "The TypeScript subset").

A failure of the environment (an I/O error such as a missing fixture file, a database error) is thrown to the script as
`Error("Host function failed")`: a `try/catch` can handle it, and uncaught it ends the handler in the host's HTTP 500
path (recorded as `error`, with the cause in the backend log and trace). Any other host-function failure is a bug of
the host or of the module (an argument of the wrong type, a call in the wrong state): the script cannot catch it, the
handler ends and the request is answered with HTTP 500.

### Helpers

- `store.get(collection, id)` (value or `null`), `store.put`, `store.delete` (boolean), `store.list(collection,
prefix = "", limit = 100)` (`[{ id, value }]` ordered by id, at most 1000 rows per call). Per module, durable, values are JSON up to 4 MiB.
  There is no counter: read, add one, write back (the module lock makes it safe).
- `json.parse` (`null` for text that is not JSON), `json.stringify` (compact only), `json.keys`, `json.get(value, "a.b.0.c", fallback)`,
  `json.isObject`, `json.asString`, `json.asNumber`.
- `enc.utf8`, `enc.utf8Text` (`null` for bytes that are not UTF-8), `enc.base64`, `enc.fromBase64` (both alphabets,
  padding optional; `null` for text that is not base64), `enc.base64Url` (no padding), `enc.hex`, `enc.fromHex`
  (`null` for non-hex text).
- `crypto.sha256`, `crypto.hmacSha256`, `crypto.randomBytes`, `crypto.randomId(length)` (`[A-Za-z0-9]`),
  `crypto.uuid()` (v4 from random bytes), `crypto.rsaEncrypt(publicKeyPem, data, "pkcs1" | "oaep")` (OAEP is SHA-1; `null` for a key that is not a usable
  public key).
- `steam.ticketsEnabled()` and `steam.decodeTicket(appId, ticketBase64)`: the owner of an encrypted app ticket of one of
  the module's apps (`null` when invalid, expired, of another app or without the manifest opt-in). Keep `steamId` as text.
- `jwt.signHs256(claims, secretBytes)` (header `{"alg":"HS256","typ":"JWT"}`, claims in insertion order),
  `jwt.verifyHs256(token, secretBytes, checkExpiry = true)` (claims or `null`), `jwt.decode(token)`
  (`{ header, payload }` or `null`, no signature check).
- `time.nowMs()`, `time.nowSec()`, `time.iso(ms)`, `time.isoNow()` (`yyyy-MM-ddTHH:mm:ss.fffZ`).
- `log.info`, `log.warn`, `log.error` (shown in the backend console, cut at 8 KiB).
- `fixtures.exists`, `fixtures.bytes`, `fixtures.text`, `fixtures.json`, and `fixture(path)` (JSON files parsed,
  anything else as text). Paths are relative to `<id>/fixtures/`, use `/`, no `..`.

## WebSockets

A module answers a WebSocket connection itself when it registers a `ws` route and exports `handleWs`. The relay does
the protocol work (handshake, framing, masking, fragmentation, ping/pong, the Close handshake); the module sees whole
messages. Only TLS connections reach a module, so the scheme is `wss://`.

```ts
import { backend, log, res } from "../framework/backend";

const app = backend();

app.ws("/room/:name", {
    open(c) {
        if (c.req.queryParam("token") == null) {
            return res.status(401, "token required"); // answers the upgrade request with this HTTP response
        }
        c.data.room = c.req.param("name"); // per-connection state, starts as {}
        c.send("welcome");
    },
    message(c, m) {
        if (m.text === "bye") {
            c.close(1000, "bye");
        } else if (m.isText) {
            c.send(`${c.data.room}: ${m.text}`);
        } else if (m.bytes != null) {
            c.sendBinary(m.bytes);
        }
    },
    close(c, info) {
        log.info(`closed ${c.id} code ${info.code} clean ${info.clean}`);
    }
});

export async function handleWs(): Promise<boolean> {
    return await app.dispatchWs();
}
```

- `app.ws(pattern, handlers)`: patterns work as for HTTP routes (the path only; first match wins). Guards added with
  `app.use(fn)` run before the route match on the upgrade request; a response or `fallthrough()` they return decides.
  A host guard works as for HTTP routes (compare `req.host`).
- `handlers.open(c)`: runs on the upgrade request before the handshake answer. Returning nothing accepts the
  connection (the relay answers 101). Returning `res.*` or throwing `failure(status, message)` answers the upgrade
  request with that HTTP response and the connection stays an ordinary HTTP connection. Returning `fallthrough()` (or
  having no matching route) forwards the connection to the real server. Frames sent in an `open` that does not accept
  are discarded.
- `handlers.message(c, m)`: one call per complete message (fragments are joined). `m.text` is set for a text frame and
  `m.bytes` for a binary frame (`null` for the other), `m.isText`, `m.size` (payload bytes). The return value is
  ignored; an exception closes the connection with 1011.
- `handlers.close(c, info)`: the connection ended. `info.code` (1005: the peer sent none, 1006: the connection ended
  without a Close frame), `info.reason`, `info.clean`. Frames sent here are dropped. No `close` call arrives for a
  connection that was cut by a module reload.
- `c.id` is unique per server run; `c.req` is the upgrade request (`host`, `path`, `query`, `header()`, `queryParam()`,
  `param()`, `session`, `clientIp`); `c.data` is a free-form object dropped when the connection closes (`{}` at open).
- `c.send(text)` and `c.sendBinary(bytes)` are queued and written in call order after the handler returns, before the
  next client frame is read. `c.close(code = 1000, reason = "")` is queued after them; sending or closing again in the
  same event is a host fault and is dropped. The relay answers the client's pings itself and echoes its Close frame.
- Handlers are function-valued properties (`open: (c) => ...`), not methods.
- Frames can only be sent from inside a handler, as a reaction to an event: there are no timers, so the module cannot
  push a frame on its own or ping the client (a protocol where the server pings does not fit). A module that is rebuilt
  (file change, unload, failed build) closes its open connections; clients reconnect and `open` runs again.
  Per-connection state lives in module memory, so keep anything durable in `store`.
- Limits are set by the host (message size, connections per module, idle time). Control frames, fragmentation,
  UTF-8 checking of text frames and protocol errors are handled by the relay and never reach the module.
- Not supported: WebSocket subprotocols and extensions (none is ever negotiated), HTTP/2 WebSockets, plain `ws://`.
- A reply built from an array literal of mixed element types needs a typed array first (`const a: any[] = [...]`),
  and modules may not write `any`: build the text from `JSON.stringify` of the parts instead, as
  `tbh/modules/notification.ts` does.

Test a `ws` route in a VM suite with `wsOpen`, `wsText`, `wsBinary` and `wsClosed` from `tests/vm/lib/ws.ts` (see
Testing).

### WebSocket (server side)

| Aspect        | Behaviour                                                                                                                                                                                                                             |
| ------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Route rule    | An upgrade request on a claimed host reaches the module's optional `handleWs` entry point. The connection is answered by the module only when a `ws` route matches and `open` accepts; otherwise it is forwarded.                     |
| Plain `ws://` | Plain-HTTP websockets (port 80) are not claimed: they stay byte-transparent, only TLS connections reach a module.                                                                                                                     |
| Reload        | When the module is rebuilt, fails to rebuild or is disabled, its open sockets are closed with 1012 `service restart` and no `close` event runs for the replaced runtime.                                                              |
| Limits        | A message or frame over 8 MiB ends the connection; a connection that sent no frame for 120 s is closed with 1001 `idle timeout`; a module holds at most 256 connections, the next upgrade is answered 503.                            |
| Captures      | The upgrade request and its 101 are recorded as a request and response (`ws: true`); every frame in either direction is a `ws` record (`dir`, `op`, `size`, `src` client or module, `text` or the start of the bytes) in `/captures`. |
| Admin trace   | The module's page under `/backends` shows the WS counters: connections open now, connections opened and frames handled.                                                                                                               |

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
here. Everything below applies to the pinned runtime; the VM tests (`tests/vm`) cover it.

### Null and undefined

The host keeps the runtime option `ThrowOnNullishMemberRead` on (the default; the builder call is not changed), so access
through `null` or `undefined` behaves as in JavaScript. Every one of these is an ordinary `TypeError` that a
`try/catch` catches (`e instanceof TypeError`, `e.name === "TypeError"`); the text is what `tests/vm/nullish` locks:

- a read: `null.y`, `undefined.y`, `o.a.b` with `a` absent, `n[k]`, a row that is absent (`table["none"]["r"]`):
  "Cannot read properties of null (reading 'y')" (or `undefined`); also a compound write (`o.a.b += 1`, `o.a.b++`,
  `o.a.b ??= 1`), which reads first
- a write: `n.x = 1`, `n[k] = 1`, `o.a.b = 1`: "Cannot set properties of null (setting 'x')"
- a call: `n.f()` and `o.a.f()` give the read text for `f`, `o.f()` with `f` absent is "f is not a function", `n()` is
  "null is not a function"; a typed receiver `c!.m()` and `a!.map(...)` behave the same
- `delete n.x`: "Cannot convert undefined or null to object"
- destructuring `const { a } = n`: "Cannot read properties of null (reading 'a')"; `const [a] = n` reads `'0'`; a rest
  (`const { ...r } = n`, `const [...r] = u`) is a `TypeError` too

An array or call spread, a rest in a destructuring and `for (const x of ...)` over `null`, `undefined`, a number, `true`, an
object or a bigint throw a catchable `TypeError`, and `"x" in v` throws for `null`, `undefined`, a number, a boolean and a
string (`tests/vm/iterables`). Strings, `Set`, `Map` and generators work in an array spread, a call spread, a rest and
`Array.from`; `for (const x of generator)` runs lazily and closes the generator on `break`, `return` and `throw`. An array
pattern reads in iteration order when `x` is a `Set`, a `Map` or a string of static type. Still different from JavaScript:
the same pattern over an `any`, a union or a generator source, as the property of an object pattern or inside a `for...of`
head is read by index (`undefined` for a `Set` or a generator), and `push`, `splice` and `unshift` with a spread iterable
are a host error. What does not throw: `?.`, `??`, `== null` (true for `null` and `undefined`), `{ ...n }` (empty) and the
read of an absent member of a present object (`undefined`). The option stays on: guard a read that can meet `null` with
`== null`, `?.` or `??`. A decoded protobuf sub-message that was not sent is `null`, so a read through it needs `== null`,
not `=== undefined` (see below).

Does not compile:

- `enum` other than a simple numeric enum read as `Enum.Member`, inline `{ [k: string]: T }` (an interface with an index signature works), `declare`,
  `async function` declarations inside a function body
- `const ok: boolean = s && s.length > 0` (the result of `a && b` is a union of the operands, here `"" | boolean`, as in
  tsc: write `s.length > 0` or `s !== "" && s.length > 0`) and `if (both)` after `const both = u && v` over `int32`/`float64`
  operands ("Condition has type 'int32', expected 'bool'"; the runtime reports it under its own code TS2016, a generic code its binder also
  uses for `break` outside a loop, not a tsc error number; `if (u && v)` itself is accepted). Two function bodies
  with one name in one scope (TS2393), and an overload signature without an implementation in the scope (TS2391)
- getters, setters and generators in object literals (`{ get x() {} }`, `{ *g() {} }`; one diagnostic each), `this` inside an
  object-literal method or an arrow function in it (a compile error: the receiver is not passed yet; a class method
  is fine), `Record` with a number of type arguments other than two
- a rest element that is itself a pattern (`const [a, ...[b, c]] = list`: "Invalid destructuring binding target"), and
  several array-pattern declarators in one statement (`const [a] = x, [b] = y;`: "Unexpected token: Comma"); write one
  `const` per pattern. A nested pattern with its own rest (`const [a, [b, ...r]] = rows`) works.
- `for (const v of list)` with `list: any[]`, a string literal or a tuple is a compile error ("for...of requires an iterable
  value"); type the array (`string[]`) or use an index loop. `Uint8Array` is the only typed array: `new Int8Array`, `Int16Array`, `Uint16Array`, `Int32Array`, `Uint32Array`, `Float32Array`, `Float64Array`, `BigInt64Array` or `BigUint64Array` is a compile error
- `Error.captureStackTrace`, the members of `AggregateError`, `return a, b` and `throw a, b` do not exist or parse
- inheritance beyond a plain base: a derived class of a generic base (`class IntBox extends Box<number> {}`: the base
  members are not found, `super(...)` in it is rejected) and a class that extends `Map` or `Array` (their members are not found). A derived
  class without a constructor of its own forwards its arguments to the base constructor, but a base constructor with a
  rest parameter needs an explicit constructor in the derived class ("Class 'D' needs an explicit constructor: the
  base constructor has a rest parameter"), and two derived classes of the same name
  without a constructor in different modules are rejected when the modules are linked
- `readonly` class fields assigned in the constructor, assigning `array.length`
- assigning anything that is not an `int32` to an integer member or element of an object or array literal: the integer
  literal widens to `int32`, not to `number`, so `const o = { n: 9 }; o.n = 2.5`, `o.n = Date.now()`,
  `o.n = Math.floor(x)`, `o.n /= 2` and `const a = [9]; a[0] %= 4` are errors ("Cannot assign 'number' to variable of
  type 'int32'") and a sum that leaves the Int32 range wraps. Declare the type (`const o: { n: number } = { n: 9 }`,
  `const a: number[] = [9]`) or truncate with `| 0`. Strings, booleans, bigints and fractions widen to their base type;
  `as const` keeps the literals and makes the members readonly (`tests/vm/widening`)
- `const a: uint32 = 7` and `const a: float32 = 1` (an integer literal is only assignable to `int32`/`int64`)
- an integer literal of 2^63 or more (`f(9223372036854775808)`): write `1e20` or use a bigint
- a literal with a spread, an `enum` or a sized number (`uint32`, `float32`, ...) in its expected type, an operand of `concat`, `map` or
  `flatMap` results, `Array.of` and `as` get no expected type, so a wrong literal there is not checked
- `yield*`, `yield` as an expression and generator methods in classes or object literals are not supported
- `import "./x"` (side effects only), `new m.Class()` and `m` as a value or assignment target with `import * as m`,
  and `export default <expression>` (only `export default name;` works)
- an array literal mixing types (`[1, "a", null]`): declare it as `any[]` first
- narrowing covers a local, a parameter, `this.x` and `a.b.c` paths tested with `!== null`, `!= null`, truthiness,
  `typeof` and an early exit (`tests/vm/narrowing`), and stops where a write could change the value: these do not
  narrow and the use is a compile error ("Cannot return 'number?' ..."): a write to the value inside a loop that reads
  it, a closure that reads a narrowed `this.x` (even without a write) or a local that is reassigned later, a local that
  shadows the tested name, `if (!this.x) { this.x = new X(); } this.x.m` (an assignment does not re-narrow), and
  `!== undefined` alone on a type that also holds `null`. Copy to a local (`const x = this.x`) first
- `Object.keys` of a `Map` throws a TypeError ("requires a supported ordinary value"); `Object.is` does not exist
- missing members: `TextDecoder`, `btoa`, `substr`,
  `localeCompare`, `Number#toString/toFixed`, `Uint8Array#buffer`,
  `hasOwnProperty`, `Symbol`, `globalThis`, `structuredClone`, `setTimeout`, the `Promise` global (async functions work;
  only a direct `await Promise.resolve(x)` exists)

Compiles but misbehaves:

- a property, key or element that was never written reads `undefined` (an object literal, a `JSON.parse` or `json.parse`
  result, a `store` row, a class field declared without an initialiser, an optional member, an array index out of range,
  a `Map.get` miss, `Array#find` without a match); an explicit `null` stays `null`. `== null` is true for both and is the
  test the modules use; `=== null` on a member that can be absent is false. `typeof` of an absent member is
  `"undefined"`, `"" + absent` is `"undefined"`, `JSON.stringify` leaves an `undefined` member out of an object and
  writes `null` for an array element. A class field with no initialiser is not on the instance (`"f" in obj` is false);
  tsc requires `f: T | undefined` or `f!: T` for it. A decoded Game Coordinator protobuf message has every field: an unset scalar is
  its default and an unset sub-message is `null` (`=== undefined` on it is false: test `== null`). Locked by
  `tests/vm/absent`.
- all integers and fractions are one class (`typeof` is `"number"`): Int32, Int64 and Float64 compare by value with
  `===`, `indexOf`, `includes`, `switch` and as `Map`/`Set` keys. A `ulong`/`BigInt` is a `bigint`, a different class:
  `5n === 5` is false (`==` is true), so compare ids as `BigInt(x) === id`. Host integers arrive as Int32 (Int64 when
  larger), fractions as Float64. `JSON.parse` gives Float64 for every number except an integer token beyond +-2^53 that
  fits a 64-bit long, which is an exact Int64 (`9007199254740993` round-trips); beyond the long range it rounds like
  JavaScript. `JSON.stringify` writes a `bigint` as a quoted string (`5n` gives `"5"`) and an Int64 as digits.
- `/` and `%` follow JavaScript for every operand except `bigint` and `uint64`: `7 / 2` is 3.5, `[1, 2, 3].length / 2` is
  1.5, `x / 0` is Infinity or -Infinity, `0 / 0` and `x % 0` are NaN, `-4 % 2` is -0 (it prints "0" and equals 0) and an
  exact quotient is the integer (`6 / 3 === 2`, it finds the `Map` key 2). Whole-number division is explicit:
  `Math.floor(a / b)`, `Math.trunc(a / b)` for negative operands, or `(a / b) | 0`. Pass whole numbers to host
  functions: `BackendArgs.Int` (the one number reader of the Backends host) truncates a fraction toward zero and throws
  on NaN, Infinity and values outside the Int32 range. `%` stays exact for any 64-bit integer. `bigint` and `uint64`
  divide as integers.
- bitwise operators and shifts on numbers wrap to 32 bits as in JavaScript when an operand is typed `number`
  (`const b: number = 3000000000; b | 0` is -1294967296, `3e10 | 0` is -64771072). A literal or constant above 2^31 and
  an `any` operand keep 64 bits: `3000000000 | 0` is 3000000000, and `json.parse("3000000000") | 0` is 3000000000
  (`json.parse` returns `any`; JavaScript gives -1294967296): type the value `number` first when 32-bit wrapping matters.
- an array index that is not a non-negative whole number: a read gives `undefined` (`items[-1]`, `items[1.5]`,
  `items[NaN]`), a write throws a `TypeError` ("Cannot set non-index property '-1' on an array"), so `a[i / 2]`
  and `a[list.indexOf(x)]` with a miss throw on a write; `tests/vm/conversions`
- a write to an inner row of a `Record` that does not exist throws a `TypeError` ("Cannot set properties of undefined
  (setting 'w')"): create the row first, `n["q"] ??= {}` (or `const row = n["q"] ?? (n["q"] = {})`), then write
  `n["q"]["w"]`; see "Null and undefined" below
- a division of `bigint` by zero known at compile time (`7n / 0n` on two typed locals) is not catchable: it ends the
  call with `Division by zero`; a `bigint` through `any` throws a catchable error
- arithmetic on `any` follows JavaScript only for `any` operands that are not bigint: mixing a bigint with a number on
  `any` returns a bigint (`7n + 5` gives `12n`; JavaScript would throw).
- `JSON.parse` accepts at most 1 Mi characters and 64 nesting levels and throws a `RangeError` above that;
  `json.parse` answers `null` for it like for malformed text (the limit is fixed).
- `JSON.stringify` is compact (the indent argument is ignored). An `undefined` object member is left out, an `undefined`
  array element is `null`.
- `s += x` is O(n^2); build large strings with `Array#join`. Per-byte loops over bodies are slow: use the host
  helpers (`enc`, `crypto`).
- `Uint8Array#subarray` aliases, `slice` copies; a byte array from the host aliases the host buffer.
- `Uint8Array.of(...)` and `Uint8Array.from(source, mapFn?)` (arrays, `Uint8Array`, `Set`, `Map`, strings by code point, generators,
  array-likes) exist on `Uint8Array` and on its `const` aliases only: not through `let`, a parameter, a property or an
  imported alias. A function as the source gives an empty result, spread arguments are materialized without the memory
  quotas, and `Uint8ClampedArray` is `Uint8Array` modulo 256.
- class `get`/`set` accessors run on a receiver typed with the class, on one typed with an interface the class
  implements, and as a static accessor through the class name. A class with accessors cannot share its name with another
  class nor be named `Object` or like a builtin `Error`, and an accessor cannot share a name with a field or a method.
- a call by name (`x.m()` with `x` typed `any`, an interface or a union) runs the method of the receiver's class or the
  nearest inherited one; an instance without `m` (or with only a static `m`) throws a `TypeError`, as in JavaScript.
  The lookup is incomplete, and a call may run another class's method, when a class name is declared twice, a base is
  generic with arguments or a class expression is anonymous. `new` through an alias or a subclass of another typed array
  still compiles.
- methods are virtual: a call typed with a class (`const b: Base = new Derived(); b.m()`, `this.m()` in a base method,
  a tagged template) runs the override of the object's class. Only objects created with `new` in the script are
  redirected (a host object runs the declared method), and the lookup stops at a class name declared twice, a generic
  base with arguments or an anonymous class expression, where the declared method runs.
- a field can redeclare an inherited method (`run = (): string => "x"` over `run(): string`): typed calls run the field.
  Declaring a method over an inherited field is a compile error, except in a module where a class has the name of an
  import. A field does not implement an interface method or an `abstract` method (a compile error), a field does not
  receive the object as `this`, and an assignment through a class type to a method (`this.m = f`) is ignored.
- a method read as a value (`const f = x.m`, `x["m"]`, `const { m } = x`, through a class, an interface or `any`) is the
  method of the object's class: two reads are `===`, `"m" in x` is true, `f.name` is `"m"` (reading `name` on a typed
  function value is a compile error: go through `any`), `JSON.stringify` and `Object.keys` leave methods out, and a
  typed read on `null` throws a `TypeError`. The value has no receiver: called bare, `this` is `undefined` (`.map(this.m)`
  and `router.get(path, this.m)` lose `this`: pass `(x) => this.m(x)`). `x.m?.()` and `x.m(...xs)` run on `x`. An own
  function field wins over the method.
- `super.m(...)` and `super["m"](...)` work in methods, accessors, constructors, arrows and field initialisers of a
  derived class, and `super(...xs)` forwards a spread; `super` only calls methods that have a body (reading a member as a
  value, `super.m?.()`, an assignment through `super` and calling an abstract method are compile errors) and static
  members have no `super`.
- in a derived class the parameter properties and then the field initialisers run right after `super()` (the order
  tsc emits for ES2020; with native class fields in node the fields are initialised first, before the parameter properties), so a derived class with
  initialised fields or parameter properties needs exactly one `super()` written as a statement of its own constructor
  body with no `return` before it, or it does not compile. Using `this` before `super()` is not detected. A `number`
  member that is declared but not assigned reads as `0` in arithmetic through an override called from the base
  constructor (node: `NaN`); a plain read gives `undefined`. `e.constructor === Failure` is false and `String(e)` ignores
  the `toString` override of a subclass of `Error`.
- the instruction budget, time limit and memory limit are set by the host (currently 100 million instructions, 10 s,
  256 MB per call). A recursion deeper than the host limit (10 000 frames) throws a catchable `RangeError` ("Maximum call
  stack size exceeded"); recursion through callbacks, constructors and generators is limited more tightly, by the
  thread stack. A TypeScript `throw` is catchable by TypeScript; a host function throws only `Error("Host function
failed")` (see Errors).
- two source files that declare a class with the same name and members fail to build with `Class 'X' is declared in
both 'a.ts' and 'b.ts'`; rename one (classes of the same name with different base classes fail to build as well; empty classes are exempt, but not a derived class without a constructor; per-module class identity is not supported).
  Functions, constants, interfaces and types may repeat.
- `keys()`, `values()` and `entries()` of a `URLSearchParams` and `for..of` over it give snapshot arrays;
  `for (const [k, v] of params)` does not parse (use `e[0]`, `e[1]`), `JSON.stringify(params)` is `{}`.
- An uncaught `URIError` that leaves the function the host calls reaches C# as
  `InvalidOperationException("URI malformed")` and the request answers 500 like any uncaught throw. A user
  `class URIError` or `class URLSearchParams` shares the global class namespace, and a user function named like a
  builtin (`parseFloat`, `parseInt`, `isNaN`) is ignored in favour of the builtin.
- Compile errors are reported for several files at once and cascade: when a library file fails to compile, every file
  importing it reports "Cannot return 'void'" style errors. Fix the first error in the list, usually a file other than
  the one you were editing.
- top-level statements (`if`, `for`, `while`, `try`, `switch`, blocks) run in order at module load; declarations inside
  a block are local to it; `export let a = 1, b = 2` and destructuring declarations work; `return` at the top level is
  a compile error
- a class instance is not assignable to an interface-typed parameter it only matches structurally.
- an optional interface method (`open?(c: X): any`) that the object literal leaves out reads `undefined`: test it with
  `!= null` before the call (`!== null` is true for it and the call fails).
- Inside the runtime a module's name is its folder path relative to the common root of all source files (`framework`,
  `<id>`, `tests/vm/<suite>`).

Works: an array or object literal where the type is a union (`f([9])` against `number[] | null`, a narrowed ternary),
discriminated unions picked by `kind` and tuple unions (`[T]` is a one-element tuple, not `T[]`; `tests/vm/unions`), a fresh
literal in `push`, `unshift`, `splice`, `fill`, `with`, `includes`, `indexOf`, `yield` of an annotated generator,
`new Set<T>([...])`, `new C<A>(...)` and `satisfies`, checked against the expected type (`tests/vm/literals`); fresh literals
in object and array literals widen (integers are `int32`, see the int32 limit above); iterable spread, rest and
`Array.from`; `||` and `&&` typed as their operands, `||=`, `&&=`, `??`, `??=`; a function with local overload signatures
(one implementation runs); module folders and functions named with `-`, `/` or `.`; `async`/`await` (`await` on sync
values); try/catch/rethrow with thrown plain objects; `finally` on `return`, `break` and `continue`; closures, default and
rest parameters (`f(undefined)` takes the default), spread, optional chaining (the rest of the chain is not evaluated once a
`?.` meets `null` or `undefined`; `tests/vm/optionalchain`), template literals; `Error` and `class X extends Error` with
`instanceof` across files (`new Error("m")` has `name` "Error", `String(e)` is "Error: m", `JSON.stringify(e)` shows the own
fields only; a `JSON.parse` failure is a `SyntaxError` or, above the limits, a `RangeError`; `tests/vm/errors`);
`Object.keys/values/entries/assign` on plain objects, parsed JSON and host-returned objects; destructuring defaults
(applied to `undefined` only), elision in array patterns; a derived class without a constructor that forwards its
arguments, also across files; a `let` arrow function used before its initialiser throws a catchable `ReferenceError`;
regular expression literals that start with `=` or hold a double quote; nested `Record` writes to an existing row, `Record`
keys named `constructor` or `toString`; per-iteration `let` bindings, reassigned or recursive `let` arrows and same-named
local functions; classes at the top level, generics, interfaces and type aliases, `Map`, `Set`, `for..in` over host
objects, `for..of` over arrays and `Uint8Array`, tuple types, `Date.now()`/`Date.parse`, `JSON.parse`,
`new TextEncoder().encode(string)`, `BigInt` (negative literals, `Map`/`Set` keys), `Record<K, V>` with function values,
method shorthand in object literals, `interface B extends A, C<T>`, `Promise<Promise<T>>`, `export type { }` re-exports,
integer literals up to 2^63-1 (larger ones do not compile: write `1e20` or use a bigint); modules start in dependency order
(a file after every file it imports; a cycle is a compile error); functions passed as values across files;
`import * as m` with `m.f(1)`, `m.f` and `m.value`; `export default name;`; `export { x } from`; string
`split/slice/substring/indexOf/includes/startsWith/endsWith/charCodeAt/padStart/repeat/replaceAll(string)`; array
`map/filter/reduce/sort/find/some/every/concat/slice/splice/join/forEach`; `new Uint8Array(number[])`; `Math.*`, `parseInt`,
`Number()`; `/` and `%` with JavaScript results; number to text as ECMAScript `Number::toString` whatever the host culture;
`decodeURIComponent`, `decodeURI`, `encodeURIComponent`, `encodeURI` (a malformed input throws a `URIError` with
`e.message === "URI malformed"`, readable only through `catch (e: any)`, which the lint allows in `framework/` and tests
only) and `URLSearchParams` (WHATWG: `get`, `getAll`, `has`, `set`, `append`, `delete`, `sort`, `toString`, `size`;
parsing never throws).

## Host functions

Declared in `runtime-globals.d.ts`, implemented by the server host, called only by `framework/`. `be*` values
cross the boundary as: integers Int32 (Int64 when larger), fractions Float64, a missing value `null` (a host function returns an explicit `null`), byte arrays as
`Uint8Array`, nested arrays and objects as native values.

| Group     | Functions                                                                                                                                                                                                                                                                                                                                                                                     |
| --------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Exchange  | `beReq()`, `beReqBody()`, `beReqText()`                                                                                                                                                                                                                                                                                                                                                       |
| Decision  | `beRespond(status, headers, body)`, `beFallthrough()` (the last call wins; none means forward)                                                                                                                                                                                                                                                                                                |
| Data      | `beUtf8Decode`, `beBase64Encode(bytes, urlSafe)`, `beBase64Decode`, `beHexEncode`, `beHexDecode`                                                                                                                                                                                                                                                                                              |
| Crypto    | `beSha256`, `beHmacSha256`, `beRandomBytes(n <= 4096)`, `beRsaEncrypt(pem, data, "pkcs1" or "oaep")`                                                                                                                                                                                                                                                                                          |
| Steam     | `beSteamTicketsEnabled()`, `beSteamTicket(appId, ticketBase64)` (`{ steamId, appId, issuedAt, validUntil, ticketId }` or `null`; `ticketId` is a stable hex id for replay records; `steamId` is decimal text, never a number; the module never sees the key), `beSteamUserName(steamId)` (the SKYNET user name of a Steam id as text, or `null`; only for modules with `encryptedAppTickets`) |
| Storage   | `beDbGet`, `beDbPut`, `beDbDelete`, `beDbList(collection, prefix, limit)`                                                                                                                                                                                                                                                                                                                     |
| Fixtures  | `beFixtureExists`, `beFixtureBytes`                                                                                                                                                                                                                                                                                                                                                           |
| Log       | `beLog(level, message)`                                                                                                                                                                                                                                                                                                                                                                       |
| WebSocket | `beWsEvent()` (kind `open`/`message`/`close`, `connId`, `binary`, `text`, `bytes`, `code`, `reason`, `clean`), `beWsAccept()` (decision of `open`, next to `beRespond` and `beFallthrough`), `beWsSend(text)`, `beWsSendBinary(bytes)`, `beWsClose(code, reason)`                                                                                                                             |

The `.d.ts`, the C# registration and the harness fake are three hand-kept copies of this list;
`tools/verify-host-functions.ps1` fails when they differ. Change all three together. The data, crypto and storage groups are
implemented in `Services/HostApi`, shared with the Game Coordinators; the script scans that folder too.

### Storage shared with Game Coordinators

A coordinator whose `gc.json` lists the host service `storage` gets `gcDbGet`, `gcDbPut`, `gcDbDelete` and `gcDbList` with the
same semantics, limits and error contract as `beDb*`, over the same `backends.db` table. Its documents are keyed
`gc:<appId>` (set by the server, never by the script); a backend id cannot contain `:`, so the keys never collide. The admin
Backends page lists and deletes backend modules only, so it does not show or remove `gc:<appId>` documents. A write is not
transactional with the Dota stores.

## Export and import

The Backends page imports a module from a zip, and the module page exports it as `backend-<id>.zip` and rolls back to the previous
version. The zip holds one top folder named like the module id with its `.ts`, `.json` and `.md` files and the `.txt` bodies under
`fixtures/`; `fixtures/gamedata` (imported game data) is never exported, a zip with entries there is refused, and no `.dll` is
accepted. `tests/` is not exported. An import keeps the live `enabled` value of `backend.json` (a new module takes the zip's) and
leaves `fixtures/gamedata` in place. The shared `Backends/framework` is
not part of a module: it belongs to the server build, so keep it compatible (`entryVersion` in `backend.json` marks the module layout).

An import goes through the same checks and swap as a Game Coordinator (see `GC/README.md`, "Export and import"): hardened zip
reading, path, size and ratio rules, `backend.json` through the catalog loader, the syntax of every `.ts` file, then the old folder is
renamed aside and the new one in, the newest 3 old versions are kept under `Data\Plugins\previous`, and `node_modules`, `bin`, `obj`
and `Data` stay with the live folder.

Limits:

- The catalog reloads the module by itself when its files change; there is a moment between the two renames (milliseconds) in which
  a request for its hosts is not claimed and is forwarded to the real service.
- Nothing is built or type-checked on import; a compile error shows as the module's error row and Rollback undoes the import.
- Files the zip cannot carry (a fixture that is not `.txt`, lint configs, scripts, `tests/` of a development folder) are not exported,
  and an import removes them from the folder (they stay in the previous version; a rollback is the way back).
- An imported module that claims a host already claimed by another module loses it by the usual catalog rule (the first id in sort
  order wins) and shows the conflict.
- A crash in the middle of a rollback can lose the previous version being restored (its staging copy is deleted at the next start).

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
`wsOpen(entry, connId, path, query, headers, host)`, `wsText`, `wsBinary` and `wsClosed` in `tests/vm/lib/ws.ts` play one
WebSocket event through `entry` (`() => app.dispatchWs()`, or a module's `handleWs`) and return what the module did:
`decision` (`accept`, `respond`, `fallthrough`), `status`, the queued `sends`, `closeCode`, `closeReason` and the host
`faults`.
`tools/run-vm-tests.ps1` also compiles every `<id>/main.ts` (and `_selftest`) with the framework. The harness-only functions are the
`beTest*` ones declared in `tests/test-globals.d.ts`; they are never registered by the server.

Module authors can reuse the harness: put a suite under `tests/vm/<name>/` that imports the module's routes, and keep
fixtures in `tests/vm/<name>/fixtures/`.
