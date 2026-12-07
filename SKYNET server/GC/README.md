# Game Coordinator Scripts

Game Coordinator behavior is AppID-aware. Each app owns its own folder under
`GC/<appId>/` and declares its runtime contract in `gc.json`. The native server
bridge is generic: it discovers the app by AppID, loads that app manifest,
compiles that app's TypeScript entry point, and exposes only the host-service
surface requested by the manifest.

```text
GC/
  tools/
    generate-contracts.ps1
    update-contracts.ps1
    GcTsContractGenerator/
    DotaContracts/
  <appId>/
    gc.json
    main.ts
    framework/
    modules/
    contracts/
      routes.json
      extra-message-ids.json
    generated/
    runtime-globals.d.ts
    package.json
    tsconfig.json
```

`GC/570` is the Dota 2 coordinator implementation. Use it as an app-specific
example, not as a server-wide assumption.

## App Manifest

Every app may define `gc.json`:

```json
{
    "appId": 570,
    "name": "Dota 2",
    "entryPoint": "main.ts",
    "hostServices": ["dota"],
    "protoContracts": {
        "sources": [
            {
                "assembly": "server"
            }
        ]
    },
    "typeScript": {
        "generatedContracts": "generated/dota.ts",
        "extraMessageIds": "contracts/extra-message-ids.json",
        "routes": "contracts/routes.json"
    }
}
```

- `entryPoint` is relative to the app folder.
- `hostServices` opts into game-specific host APIs. Unknown services fail fast
  so a misconfigured app cannot silently run with missing globals.
- `protoContracts.sources` controls which protobuf contract assemblies/types are
  visible to that app. Runtime type names are resolved per AppID. When one name
  comes from several sources the LAST source wins (two different types for one
  name inside a single source stay an error). A source may be an app-relative
  contracts DLL listed after `server`, see "Hot-loaded contracts DLL".
- `entryVersion` (integer, optional, absent means 1) is the layout version of the app. A server that does not know the number
  shows the coordinator as an error row and does not run it.
- `typeScript` tells the shared generator where to read route metadata and where
  to write generated TypeScript contracts.

Host services: `dota` (only for app 570) and `storage`.

### Storage service

An app that lists `storage` gets `gcDbGet(collection, id)`, `gcDbPut(collection, id, value)`, `gcDbDelete(collection, id)`
and `gcDbList(collection, prefix?, limit?)`: JSON documents (at most 4 MiB each, lists capped at 1000) in the shared
`backends.db`, under the key `gc:<appId>` that the server derives from the app, so two apps never share documents. They are
the same functions as the backend modules' `beDb*` and follow the same error contract: invalid input gives `null`, an I/O or
database failure is a recoverable `Error("Host function failed")`. An app that does not list `storage` cannot compile a
script that calls them. Declare the functions in the app's `runtime-globals.d.ts` when opting in. The admin Backends page does not
list or delete `gc:<appId>` documents, and a write is not transactional with the Dota stores in `dota.db`.

If `gc.json` is absent, the catalog falls back to `main.ts` and no game-specific
host service. That keeps simple test apps possible without Dota coupling.

## Runtime Flow

1. The client or dedicated server sends a GC message through SKYNET.Hook.
2. The server receives it through the Game Coordinator exchange endpoint.
3. `GameCoordinatorScriptPlugin` resolves `GC/<appId>/gc.json` and loads only
   that app's TypeScript runtime.
4. The plugin configures a protobuf registry for that AppID. Duplicate simple
   protobuf names are treated as ambiguous; scripts should use generated
   canonical descriptors.
5. The app entry point exports `handle()`, usually delegating to `gc.dispatch()`.
6. The framework decodes typed routes into `ctx.request` and exposes identity,
   clock, logger, reply/send helpers, and app services.
7. The handler updates state and replies with `ctx.reply(...)` or emits extra
   messages with `ctx.send(...)`.
8. The server returns the queued response messages to the DLL.

The script cache is invalidated when the app source or manifest changes. For
TypeScript GC work, edit the app files and send the next GC message; the server
reloads the runtime without restarting the game or server unless state cleanup is
needed.

## Entry Point

An app entry point should be intentionally small:

```ts
import { gc } from "./framework/gc";
import { registerAuth } from "./modules/Auth";
import { registerSocial } from "./modules/Social";

registerAuth();
registerSocial();

export async function handle(): Promise<boolean> {
    return await gc.dispatch();
}
```

A module should expose a `registerX()` function and keep message logic in focused
classes or functions.

## Handler Context

For generated routes, prefer `gc.on(Routes.X, handler)` over raw message
handlers. `HandlerContext<TRequest, TResponse>` provides:

- `ctx.route` and `ctx.request` for the typed route.
- `ctx.steamId`, `ctx.accountId`, `ctx.personaName`.
- `ctx.services` for app-specific server data and state changes.
- `ctx.clock.now()` and `ctx.logger.info(message)`.
- `ctx.reply(response)` for the route response.
- `ctx.send(messageType, proto, message)` for extra protobuf messages.
- `ctx.encode(proto, message)` for nested protobuf payloads.

Use `gc.onMessage(id, handler)` only while investigating a route that does not
have generated request/response descriptors yet.

## Services

Business modules should not call host globals such as `send`, `decode`, `body`,
`messageType`, or `now` directly. Use `ctx` and `ctx.services` instead.

Host globals are the native boundary. If a module needs new server data, add a
TypeScript-friendly service method to `framework/gc.ts`, declare the host global
in `runtime-globals.d.ts`, and implement the C# host function. Keep data access
in C# services and keep message decisions in TypeScript.

Dota currently exposes services for inventory, lobby, teams, profiles, social,
chat, guilds, match, party, and stats. Those services are Dota host-service
surface, not generic server globals.

## Adding A Typed Handler

1. Confirm the protobuf request and response types exist in the app's manifest
   contract sources.
2. Add a route to `GC/<appId>/contracts/routes.json`.
3. Regenerate TypeScript contracts:

   ```powershell
   powershell -ExecutionPolicy Bypass -File "SKYNET server/GC/tools/generate-contracts.ps1" -AppId <appId>
   ```

4. Register the route in the appropriate module with `gc.on(Routes.SomeRoute,
   ...)`.
5. Use `ctx.request`, `ctx.services`, `ctx.reply`, `ctx.send`, and generated
   enums/types.
6. Add the route to app-specific self-check coverage when it must always be
   supported.
7. Run validation.

## Validation

For TypeScript-only Dota GC changes:

```powershell
Push-Location "SKYNET server/GC/570"
npm test
Pop-Location

dotnet build "SKYNET server/SKYNET server.csproj" -c Debug --no-restore /nodeReuse:false
dotnet run --project "SKYNET server/SKYNET server.csproj" -c Debug --no-build -- --verify-gc-ts
```

`npm test` runs type checking, ESLint, Prettier, and boundary checks. The
exchange self-check validates known Dota GC messages against the TypeSharp
runtime.

## Hot-loaded contracts DLL

A new game build changes the protobuf contracts, and rebuilding and restarting the server for each is not needed:
`GC/tools/DotaContracts` compiles the same generated C# (`Services/GameCoordinator/Generated`, plus the hand-written
`LegacyDotaGcContracts.cs` and `Certificate/NetworkingCertMessages.cs`) alone into `GC/<appId>/contracts/DotaContracts.dll`
with the same protobuf-net as the server, so encoding and decoding behave identically. The DLL is git-ignored.

To use it an app lists it after the server in `gc.json` (not done for 570 by default):

```json
"protoContracts": { "sources": [ { "assembly": "server" }, { "assembly": "contracts/DotaContracts.dll" } ] }
```

After `DeveloperTools/DotaSchemaGen` has rewritten `Generated`, one command does the rest:

```powershell
powershell -ExecutionPolicy Bypass -File "SKYNET server/GC/tools/update-contracts.ps1" -AppId 570
```

It builds the DLL (a few seconds, no server build) under a unique assembly name, writes it, then regenerates
`GC/<appId>/generated/dota.ts` from that same DLL (written last). A running server picks the new DLL up on its next
message: the DLL file size and time are part of the script cache key, so the GC runtime reloads and the new types win.
Then run `npm test` in `GC/570` and the self-checks.

Limits:

- Only the contracts change. C# that reads the new fields (stores, handlers, the `dota` host service), the types in
  `Services/GameCoordinator/Generated` that server code references, `SteamDatagram` code and any change to
  `LegacyDotaGcContracts.cs` used by C# still need a server build; the DLL does not replace what the server compiled in.
- The default load context cannot unload assemblies. Each build has its own assembly name and every replaced DLL stays
  loaded (a few MB) until the server restarts.
- The DLL is read from the app's own `contracts` folder and is not copied to `bin` or the published package. A DLL listed
  in `gc.json` but missing or unreadable makes that app's coordinator fail until it is fixed (there is no fallback to
  the server types), and going back to an older DLL with the same assembly name needs a restart.
- If `update-contracts.ps1` fails after writing the DLL, a running server already uses the new contracts while `dota.ts`
  is still the old one; run it again.
- `generate-contracts.ps1` rebuilds the server before reading it (or reads the DLL given with `-AssemblyPath`), so the
  generated TypeScript never comes from a stale build.

## Export and import

The Coordinators card of the admin page exports a coordinator as `gc-<appId>.zip`, imports such a zip (replacing `GC/<appId>` or
creating it) and rolls back to the previous version. The zip holds one top folder named like the app id with the `.ts`, `.json`
and `.md` files and `contracts/*.dll`; `node_modules`, `bin`, `obj` and `Data` never travel and stay with the live folder through an
import or a rollback. `tests/` is not exported.

An import is checked before anything changes: path rules shared with the Workshop (no traversal, rooted or stream names, no case
duplicates, no links), size, entry-count and compression-ratio caps counted on the bytes really inflated, the extension allowlist
(a `.dll` only as `contracts/<name>.dll`, and it must be a .NET assembly), the manifest through the same loader the server uses
(including `entryVersion`), the entry point, a listed contracts DLL being in the package, and the syntax of every `.ts` file with
the runtime's own parser. The zip is unpacked under `Data\Plugins\staging`, then the swap renames the old folder aside and the new
one into place and keeps the old one under `Data\Plugins\previous` (the newest 3; the live folder is never one of them). Rollback
swaps the newest previous version back, so it can be undone the same way.

The swap runs under the coordinator switch lock: an enabled coordinator is unloaded (after its message in flight) and rebuilt by its
next message, a disabled one stays disabled. An interrupted swap is repaired at the next start from the folders left behind.

Limits:

- Nothing is built or type-checked on import (no npm, no `tsc`); a type or runtime error shows as the coordinator's error row and
  Rollback undoes the import.
- A message that arrives during the swap (well under a second) gets no answer, as when the coordinator is disabled; a live match
  switches to the new version with its next message.
- The folder is replaced as a whole: files the zip cannot carry (lint and format configs, `.ps1` tools, other binaries) are not
  exported, and an import removes them from the live folder, including `tests/` of a development folder (they stay in the previous
  version; a rollback is the way back).
- A crash in the middle of a rollback can lose the previous version being restored (its staging copy is deleted at the next start).
- A contracts DLL is code that runs inside the server process and, once loaded, stays loaded until restart (see the contracts DLL
  limits above): import zips only from sources you trust.
- A folder that cannot be renamed because a file inside is open is retried for about 1.5 s and then the import fails with nothing changed.

## Local Tools

- `SKYNET server/GC/tools/generate-contracts.ps1`: regenerates an app's generated
  TypeScript contracts from its manifest, message ids, route definitions, and
  protobuf contract sources.
- `SKYNET server/GC/tools/update-contracts.ps1`: builds the contracts DLL and regenerates the TypeScript contracts from it (see above).
- `SKYNET server/GC/<appId>/tools/verify-gc-ts-boundaries.ps1`: app-specific
  boundary checks for TypeScript modules.
- `DeveloperTools/DotaSchemaGen`: regenerates `Services/GameCoordinator/Generated` (the C# protobuf contracts) from the descriptors embedded in the installed game; run `generate-contracts.ps1` afterwards. See its README.
- `DeveloperTools/SkynetGc`: records the real GC flow from Dota on real Steam (`capture`), turns it into timelines, job correlations and entity chains (`analyze`), decodes single bodies (`decode`) and drives the game window (`ui`). See its README.

Keep raw captures and local binary tools outside the repository unless they are
small, reusable source artifacts.

## Rules For Good Handlers

- Do not hardcode raw protobuf bytes in TypeScript.
- Do not build protobuf payloads by hand when a generated type exists.
- Do not call host globals directly from business modules.
- Do not add C# bridge logic that owns GC business decisions just to make a TS
  handler pass.
- Keep C# host functions as typed data/service boundaries.
- Keep per-message logic readable in TypeScript.
- Prefer generated enum constants over magic numbers.
- Add a real data service when data is dynamic; do not create fixtures for
  player profiles, social feed, inventory, stats, lobbies, or matches.

## Async And Tick

Handlers can be async. If `main.ts` exports `tick()`, the server calls it on the
configured GC tick interval. During a tick there is no request body, so do not
read `ctx.request`; track recipients in server state or explicit services.

## GC Console

`/Admin/GcConsole` shows incoming messages, replies, queued pushes, script logs,
unhandled messages, and script errors. Keep it open while implementing a flow.

## Capture Workflow

Captures are evidence, not implementation. When a message flow is unclear:

1. Record a clean session of the real client with `skynet-gc capture start` (see DeveloperTools/SkynetGc).
2. Inspect it with `skynet-gc analyze` and `skynet-gc decode`.
3. Identify message ids, protobuf types, response order, and required fields.
4. Update protobuf contracts if needed.
5. Implement a typed handler in TypeScript.



