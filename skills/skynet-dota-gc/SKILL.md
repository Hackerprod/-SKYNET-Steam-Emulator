---
name: skynet-dota-gc
description: Load when touching the Game Coordinator (SKYNET server/GC/<AppID>, especially Dota 570), its protobuf contracts and generated TypeScript, Dota dedicated servers, the hosted Workshop, game updates, or when comparing with the real Steam GC flow.
---

# Game Coordinator (Dota 2, AppID 570)

## Architecture

- One coordinator per AppID in `SKYNET server/GC/<appId>/`: `gc.json` (manifest: `entryPoint`, `hostServices` (`dota`, only for 570; `storage`: `gcDb*` documents under the key `gc:<appId>`, the Backends `beDb*` store), `protoContracts`, `typeScript` paths), `main.ts` (exports `handle()`, usually `gc.dispatch()`, and optionally `tick()`), `framework/`, `modules/` (each exposes `registerX()`), `contracts/routes.json`, `contracts/extra-message-ids.json`, `generated/`, `runtime-globals.d.ts`.
- Flow: the hook's GC pipe posts to `POST /api/gamecoordinator/exchange` (client or dedicated server) -> `Services/GameCoordinator/GameCoordinatorScriptPlugin.cs` loads that app's TypeScript -> handler decodes into `ctx.request`, updates state through `ctx.services`, answers with `ctx.reply(...)` / `ctx.send(...)` -> the server returns the queued messages. Scripts hot reload when files change. `/Admin/GcConsole` shows live messages, replies, logs and errors; keep it open while implementing a flow.
- The Coordinators card exports a coordinator as a zip, imports one (a new app id works) and rolls back; one shared service `Services/Plugins/PluginPackager.cs` does it for GC and backend modules (hardened zip read, staging and validation in `Data\Plugins`, atomic swap under the switch lock via `GameCoordinatorSwitchService.RunWithAppUnloaded`, newest 3 previous versions, repair at start). `gc.json` may carry `entryVersion` (absent = 1; an unknown one is an error row). Details and limits: `GC/README.md`, "Export and import"; check `--verify-plugins`.
- State lives in `SKYNET server/Data/dota.db` (git-ignored). A coordinator can be switched off and on at runtime from the admin page without restarting; a disabled coordinator never answers.

## Adding or changing a handler

1. Confirm the request/response protobuf types exist in the app's contract sources.
2. Add the route to `GC/<appId>/contracts/routes.json`.
3. Regenerate: `powershell -ExecutionPolicy Bypass -File "SKYNET server/GC/tools/generate-contracts.ps1" -AppId <appId>`.
4. Register it with `gc.on(Routes.X, handler)` in the proper module; use `ctx`, `ctx.services`, generated enums/types. `gc.onMessage(id, handler)` only while investigating a route without descriptors.
5. Add self-check coverage when it must stay supported (`tests/`), then `npm test` in `GC/570` and `--verify-gc-ts` (see `skynet-validate`).

Rules: no hand-written protobuf bytes; no raw host globals (`send`, `decode`, `body`, `now`) in business modules, go through `ctx`; if data is missing add a typed service method to `framework/gc.ts`, declare it in `runtime-globals.d.ts` and implement it in C#; decisions stay in TypeScript, data access in C#; no fixtures for dynamic data (profiles, inventory, lobbies, matches); prefer generated enums over magic numbers. Handlers may be async; `tick()` has no request.

## Protobuf contracts and the game version

`DeveloperTools/DotaSchemaGen` regenerates the C# contracts (`SKYNET server/Services/GameCoordinator/Generated`) from the descriptors embedded in the installed game's `client.dll` / `server.dll`:

```powershell
dotnet run --project DeveloperTools\DotaSchemaGen -- --dota "<game>" [--dry-run]
```

The game folder is only read. The tool aborts on conflicts (two different blobs with one name, an unknown shifted option, a generated type colliding with a hand-written one, a missing import): investigate, never force. It writes `_schema.json` (build numbers from `steam.inf`, hashes); a rerun on the same build is byte-identical. Never write `.proto` text, descriptors or game DLLs into the repository. After a run: `powershell -ExecutionPolicy Bypass -File "SKYNET server/GC/tools/update-contracts.ps1" -AppId 570` (builds the git-ignored contracts DLL `GC/570/contracts/DotaContracts.dll` in seconds and regenerates `generated/dota.ts` from it), then `npm test` in `GC/570`, build the server and `--verify-gc-ts`. A gc.json that lists the DLL after `server` (`{ "assembly": "contracts/DotaContracts.dll" }`; 570 does not by default) makes a running server use the new contracts on its next message, the later source wins for a type name, no restart. Still needs a server build: C# that interprets new fields (stores, handlers), server code using Generated types, `SteamDatagram`, `LegacyDotaGcContracts.cs`. Each DLL build has its own assembly name and replaced DLLs stay loaded until restart (no unload). `generate-contracts.ps1` always rebuilds the server unless given `-AssemblyPath`.

## Learning the real flow (captures)

Captures are evidence, not implementation. When behaviour cannot be derived from code and protos (an ignored field, a message without descriptor, the real response of a job):

1. Ask the user to record a clean session against real Steam. Either `skynet-gc capture start` (`DeveloperTools/SkynetGc`; run `skynet-gc.exe` with no arguments for the commands) or the launcher's admin capture card with Emulation off and Game Coordinator capture on. The record is `gc.jsonl` (server-side `Captures\<session>\` in the second case). An agent cannot do this: it needs real Steam, a logged-in account and an installed game, and carries a VAC risk the user must accept. Tell them exactly which in-game action to reproduce and which folder to return.
2. `skynet-gc analyze` (timelines, job correlation, entity chains), `skynet-gc decode` for single bodies.
3. Implement the typed handler, then compare against a session captured with Emulation on (the same recorder) to see differences.

## Dedicated servers

`Services/DotaDedicatedServerSupervisor.cs` reserves a port, builds the `dota2.exe -dedicated ...` arguments and runs the launcher headless with `--role dedicated`; the GC matches the server registration and the `GCGameServerInfo` message to the reservation by port. Keys in `appsettings.json` under `GameCoordinator:Dota:Dedicated`: `Enabled`, `BindIp`, `PortStart`, `TvPortOffset`, `StartupTimeoutSeconds`, `ClientTimeoutSeconds`; `GameCoordinator:Dota:ComputeConductFromReports`. `Dedicated:ShowWindow` is an optional key read by the code (default `true`; `false` starts the server hidden) and is not in the shipped file. Debug order: read the dedicated server's own console and `.tmp\dota_dedicated_*` launch logs before the network; check the lobby fields the server needs are filled (an unset conduct/behavior level can block features such as pause) and the timeouts above. Do not claim which lobby field drives a timeout unless a run proves it.

## Hosted Workshop

Dota bot scripts only, local network. Every source (folder, zip, steamcmd fetch of one public item) goes through one validator and is repackaged as `Data\Workshop\570\<id>\r<rev>\package.zip`; items start hidden and are served only while public and not banned. The hook downloads, verifies and extracts into `<game>\dota\scripts\vscripts\skynet_ws` because the game resolves script `require` only under `scripts\vscripts`. The game only resolves ids below 2^31: larger Steam ids are hosted under a local alias in 2000000001..2147483647. Code: `Services/Workshop/`, hook side `SKYNET.Hook/Modules/Client/SteamUGC*.cs`, `WorkshopPackage.cs`. `--verify-workshop` covers it.

## Game updates and the update index

`Services/Updates/` compares the installed build (`appmanifest_570.acf`) with the public build from `steamcmd +app_info_print 570` (Check; anonymous login, one steamcmd at a time, shared with the Workshop; the `Updates:Apps` option read by `Services/Updates/GameUpdateOptions.cs`, default the Dota path, not set in the shipped `appsettings.json`). Dota 2 on the server is updated by the user with the Steam client on that PC, then Check; the admin card has no steamcmd Update or Verify button because anonymous steamcmd leaves depots 373301, 381453 and 381455 on old manifests while reporting success. `GameUpdateService.StartUpdate` (steamcmd `+app_update`, refused while the game or a dedicated server uses the folder or free space is under `Updates:MinFreeGB`) is no longer reachable from the UI and remains for the self-checks. Each Check records the public depot manifests of that build in `Data\updates\570.json` (last 4 builds, `DepotSnapshot`); a snapshot with a non-decimal id or more than 64 depots is refused whole. steamcmd lives in `<steamcmd>`; do not run it yourself unless the user asked. The update index builds a SHA-256 chunk manifest of the folder, served to launchers read-only with Range requests; limits: unsigned manifest for a trusted local network, one published build at a time, Dota 2 layout only. `/info` also carries an optional `steam` object (`ContentSteamState`: build, depots with manifest and size). `GameUpdateService.Evaluate` is the one place that decides which acf to believe, for the build in use, the served build and the `steam` object: the Steam-written acf (the library one beside `steamapps\common`, or `Updates:AcfPath`) is trusted without a comparison when it is a clean install (StateFlags 4, UpdateResult 0), its `installdir` is the game folder, its build is not older than steamcmd's and it was written after the last steamcmd update (`LastRunUtc`); steamcmd's own acf is trusted only when `DepotTruth.Compare` finds every depot it shares with the snapshot of its own build at the published manifest (steamcmd anonymous can update only some depots and still report success). With nothing trusted, `steam` is omitted and the launcher says to update from Steam. `GetSnapshot` applies the verdict when it reads the stored result (the stored kind stays `success`/`check`): an incomplete copy gets `updateAvailable: "incomplete"`, the stale depot ids in the message, a red card and never "Up to date"; a copy that matches the latest build but cannot be compared is `unconfirmed` (a neutral box, never the green "up to date"), and a success with nothing to compare gets a "not confirmed" sentence. Limits: a server with only steamcmd cannot confirm without a snapshot of the build (one Check records it), a required depot missing from the acf is not detected, and a Steam-written acf rewritten later by Steam (for example by playing) is trusted again, and a store written before `LastRunUtc` existed (empty) has no such guard. The launcher (`SKYNET Steam Client/Services/Updates/`) updates a Steam library install whose layout allows it and when the server publishes Steam's state, with Steam closed while files change (UPDATE asks to close it and runs `steam.exe -shutdown` after the user confirms), and then patches Steam's acf in place (`SteamAcfPatcher`/`SteamAcfWriter`: closed list of fields, backup, atomic swap, read back); the updates section of the settings window exists only for App IDs in `GameSettingsWindow.UpdatableAppIds` (570). Checks: `--verify-updates`, `--verify-client-updates`, and `"SKYNET Steam Client.exe" --verify-launcher-updates` (optionally `--shots <folder>`; set `TEMP` to a scratch folder).

## TypeScript runtime

Write idiomatic TypeScript. If `external/Ts.NET-Runtime` rejects or mis-executes valid code, follow the gap-reporting practice in AGENTS.md (input, expected, actual, minimal repro; open an issue in the runtime repo if you can, else ask the user). No workarounds in `GC/`.

## Not verifiable by an agent

Real matches with real clients, and the exact behaviour of the real GC for a message you have no capture of.
