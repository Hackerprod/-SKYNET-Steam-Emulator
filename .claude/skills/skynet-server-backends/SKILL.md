---
name: skynet-server-backends
description: Load when changing the SKYNET server (API, persistence, identity, first-run setup, Razor UI, captures, net relay, discovery) or when creating or editing a TypeScript backend module that answers a game's own online service.
---

# Server and backend modules

## Server map (`SKYNET server/`)

- `Program.cs`: startup, DI, the `--verify-*` self-checks. `appsettings.json`: `Urls` (default `http://0.0.0.0:27080`), `Server:AdvertisedIp/HttpPort`, `Discovery` (UDP 27081), `NetRelay:Port` (TCP 27082), `Data:Root` (default `SKYNET server/Data`, git-ignored), `Session`, `Presence`, `GameServers`, `Sdr` (UDP relay 28009), `GameCoordinator`.
- `Services/` holds the logic (state, discovery, SDR, captures, backends, GC host, updates, Workshop); `Persistence/` the SQLite contexts and migrations (`steam.db`, GC state, `backends.db`); `Pages/`, `wwwroot/` the Razor UI (CSS is committed; rebuild with `npm run css:build`, run inside `SKYNET server`, only when Tailwind classes change).
- The API (`/api/...`) is stateful: sessions, active users, lobby ownership, pending events and game-server claims affect responses. IDs are allocated only by the server: web accounts start at 1000 (range 1000-2147483647); a session never creates users; game servers keep a real server SteamID if no live endpoint holds it, otherwise get one from a per-type counter. `--verify-identity` checks this; do not bypass it.
- First run: a server without an administrator starts in setup mode, prints a one-time code (also `<data root>\setup-code.txt`) and serves `/setup`; every other page redirects there, `/api` and `/mcp` stay reachable. There is no default account. Limits: the setup credentials travel over plain `http`; wrong codes are rate limited per address. Checks: `--verify-setup`, `tools/verify-setup-http.mjs` and `tools/verify-setup-ui.mjs` (these two live in `tools/` at the repository root, not under `SKYNET server`; run them with `node` from `<repo>`).
- Schema changes need a migration in `Persistence/` and a round trip in `--verify-persistence`.

## Captures and the net relay

- Admin captures have three launcher toggles: Emulation, Game Coordinator capture, Network capture. Records are stored only on the server in `Captures\<session>\` (`gc.jsonl`, `net.jsonl`, `flows.jsonl`, `bodies\`); the launcher keeps no capture file. The hook's record queue is unbounded and never discards: a record stays in memory until the server acknowledges it and is retried while the server is down. Browse in `/captures` or via `GET /api/captures/<session>/calls/<flows|gc|net>[/<id>[/body]]`. Code: `Services/Captures/`, `Services/Networking/`, hook `Modules/Shared/NetRelay.cs`.
- The net relay terminates TLS with its own CA (`<Data root>\NetRelay\ca.pfx`, generated once), opens a new connection to the real destination (not validated) and records the exchange. `GET /api/netrelay/info` and `/api/netrelay/ca` expose status and the CA. Installing the CA into a user's trust store is done by the launcher with an OS confirmation; a game with its own trust store will not trust it.
- Checks: `--verify-netrelay`, `--verify-backends`; hook side `SkynetHookCheck selftest`.

## Backend modules (`SKYNET server/Backends/<id>/`)

A module answers the web requests of a game that does not use Steam's backend (HTTP API, CDN, notification WebSocket), so the game runs against the SKYNET server.

- Files: `backend.json` (`id`, `name`, `enabled`, `appIds`, `hosts` as exact names or `*.suffix`), `main.ts` (routes: `handle` for HTTP, `handleWs` for WebSocket), optional `modules/*.ts`, `fixtures/**` (captured bodies). Folders starting with `_` are ignored by the catalog. `_selftest` is a small working example of routes, `store`, `fixture`, `jsonOrFail`; `tbh` is a complete sample (signed login, RSA session key, socket.io WebSocket, CDN replay).
- Shared code is `Backends/framework/` (router, http, store, ws, jwt, crypto, fixtures, ...). The server exposes `be*` host functions typed in `Backends/runtime-globals.d.ts`; module code never calls `be*` directly, only the framework does (`Backends/tools/verify-backends-boundaries.ps1` enforces it). Adding a `be*` function means changing the `.d.ts`, the C# host (`Services/Backends/BackendHostFunctions.cs`) and the test harness (`Backends/tools/vm-harness`); `Backends/tools/verify-host-functions.ps1` detects drift.
- Flow: the launcher asks `GET /api/backends/for-app/<AppID>` (no login, 1 s timeout); if a module is enabled and the relay listens, it writes `[Capture] Session`, `RelayPort`, `Hosts` into `steam_api.ini`; the hook redirects only connections to those hosts (matched through names the game resolved) to the relay; the relay picks the module by TLS server name (SNI) and runs it per request. Unanswered requests are forwarded to the real service unchanged. The player sees no dialog.
- Limits: only TLS with SNI is claimed (plain `http://` and bare-IP connections are not); one request at a time per module; module-level variables are lost on hot reload or restart, so persist with `store`; a compile error or handler exception answers 500 and the host stays claimed; a connection becomes byte-transparent (`demoted`) on HTTP/2, CONNECT, bodies over 8 MiB or an unaccepted upgrade.
- Each module runs in its own TypeScript VM with its own storage; file changes reload it without a server restart. The server runs from its build output (the `Backends` folder is copied there, tests and tooling excluded): edit the copy in the output folder to try a change without rebuilding, and keep the deployed TypeScript identical to the source tree and compatible with the runtime build it ships with.
- Creating one from a real game: record with the Network capture toggle, then in `SKYNET server/Backends` run `npm run gen -- <capture> --id <id>` (`tools/capture-to-module`). It writes `backend.json`, a `main.ts` that replays the recorded responses, and fixtures; replace replays with real logic (login, signatures) where the game needs it. `npm run gen:test` tests the generator.
- Checks: `npm test` in `SKYNET server/Backends` (typecheck, eslint, prettier, boundaries, host-function drift, VM suites in `tests/vm` that run inside the real runtime) and `--verify-backends`. Fixture responses must stay byte-identical when you refactor helpers.

## TypeScript runtime

Modules are written as idiomatic TypeScript. The runtime is the submodule `external/Ts.NET-Runtime` (clone with `--recurse-submodules`, or `git submodule update --init --recursive`). If it fails or lacks a feature, do not add a workaround, a lint rule or a "subset" note: report input, expected and actual with a minimal repro, and open an issue in the runtime repository (URL in `.gitmodules`) if you have a git environment with a remote and permission; otherwise give the repro to the user. Moving the submodule pin is an explicit decision, only to a commit whose runtime tests are green.

## Packaging

`build-publish.cmd` publishes the self-contained server and the launcher to `Publish\SKYNET\SKYNET Server` and `...\SKYNET Client` and packs `Publish\SKYNET.zip` (needs the .NET 8 SDK and the .NET Framework 4.7.2 Developer Pack). It deletes and recreates `Publish\SKYNET`: confirm with the user before running it.
