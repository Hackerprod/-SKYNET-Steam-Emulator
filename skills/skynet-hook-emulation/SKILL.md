---
name: skynet-hook-emulation
description: Load when changing SKYNET.Hook or the launcher (Steam interface overrides, vtable specs, the in-memory steamclient shim, injection, the hook's net relay, steam_api.ini), when adding support for an interface or SDK version, or when a game does not start, exits or hangs under SKYNET.
---

# Hook and launcher

## How a launch works

1. The launcher resolves a session with the server, writes `<game exe folder>\SKYNET\steam_api.ini` (AppID, language, server URL, account), sets the environment Steam would (`SteamAppId`, `SteamGameId`, `SteamPath`) and starts the game suspended with `SKYNET.Hook.dll` injected via EasyHook. Only `SKYNET\` is written to the game folder.
2. In the suspended process the hook (`SKYNET.Hook/Entry/HookEntryPoint.cs`) loads the game's own `steam_api64.dll` copies and patches only their import slots (`Core/ShimImports.cs`, `Core/ShimThunks.cs`): the DLL sees a fake registry and "loads" an in-memory `steamclient64` (`Core/SteamClientShim.cs`). No export of the real DLL is patched. Then the game resumes.
3. Interface objects come from the vtable specs in `SKYNET.Hook/specs/*.txt` (embedded in the DLL). A slot with no override logs and returns a neutral default; an interface version without a spec gets a generic table of default slots.
4. Overrides call the server (`/api/auth/steam/session`, `/api/friends`, `/api/events`, `/api/gamecoordinator/exchange`, `/api/gameservers/*`, ...). Callbacks are queued and delivered from the game's own `RunCallbacks`.
5. `CreateProcessInternalW` is hooked so children of the same bitness under the game folder get the same hook (`Core/ChildProcessHook.cs`); children log to `steam_api.pid<pid>.log`.
6. Roles: `client`, `dedicated` (registers a game server, routes GC traffic as game-server traffic, can run hidden), `capture` (`Entry/CaptureRole.cs`: only recorders, no emulation).

Launcher CLI: `"SKYNET Steam Client.exe" --launch <game exe|game id> [--role client|dedicated] [--log-suffix S] [--hidden] [--pid-file F] [--report-pid F] [-- game args]` (`--pid-file` writes the pid and exits at once, `--report-pid` writes it and keeps waiting). `--launch ... --result-file f` writes the reason of a failed launch (exit code 1) to `f` as JSON (a message code and its arguments; nothing on success). `--launch ... --status-file f [--diagnose on|off]` writes the diagnosis feed of a diagnosed launch (`Services\Diag\DiagStatus.cs`, replaced atomically, ignored with `--pid-file`); `App.RunHeadless` then waits up to 20 s after the game ends for the final report (`DiagStatusSink`, observer-alive from `RunObserver.Instances`), only when `GameLauncher.DiagnosisEnabled`. `"SKYNET Steam Client.exe" --capture-real <gameId> [--gc] [--net] [--preflight] --result-file f` captures a library game through the REAL Steam: `--preflight` only checks the environment and answers in `f`; without it Steam is asked to start the game, the hook is injected in the capture role, and `f` gets the session, pid and server URL (or the failure) before the launcher waits for the game to end (exit 0; 1 refused or failed, 2 game not found, 3 unhandled). The injection of the real game stays in the launcher; the Aether client only spawns it. Env `SKYNET_CLIENT_DIR` (absolute path) replaces the data folder `%AppData%\SKYNET\client`; use it for every test run. Launcher log: `<data folder>\launcher.log`. A 32-bit exe gets `SKYNET.Hook.x86.dll` (client role only, backend relay yes, capture no; refused when that file is missing beside the launcher). The launcher log names the hook chosen. `Services\Loc.cs` and `LocStrings.cs` (the launcher's language tables) and every non-self-check file of `Services\Updates\` (with the three `Shared\Content*.cs` files they use, the glob is in the client's `Linked.props`) are also linked into the Aether client and must stay WPF-free (the client's game detail screen runs game updates and never writes config.json for them); a `--launch` persists the resolved AppID of a library game (`steam_appid.txt` wins) when it differs from the stored one; dump and report folders of a game are reached only through `DiagDump.FolderFor` (an id that is not a plain folder name is rejected); new texts the client needs are `Client.*` keys in both tables, and `--verify-i18n` must stay green.

## Code conventions

- One file and class per Steam interface under `SKYNET.Hook/Modules/Client` (or `Server`), holding all its overrides and versions; helpers shared by several interfaces live in their own file. No frameworks, no reflection tricks. Method overrides are bound by interface family and method name (`SKYNET.Hook/Overrides`); a method in one spec version is bound in all versions of the family. Treat this as the target convention: some overrides still live in `Overrides/Overrides.cs`, and moving them is a separate behaviour-preserving task.
- The hook must never block the game: logging goes through a writer thread, slow paths are staged. Do not add synchronous disk or network waits on the game thread.
- Never change the game's files on disk; patch in memory only.

## Adding or changing an interface

1. Specs are generated, not hand-written: `DeveloperTools/InterfaceLayoutGen` derives `SKYNET.Hook/specs/*.txt` from Valve's SDK headers (placed under `<repo>/.tmp/`, git-ignored). Regenerate; never edit a spec by hand.
2. Ground truth for a layout is Valve's real `steamclient64.dll`: `DeveloperTools/SteamClientVtableProbe` (`scan_vtables.py`, `disasm_slots.py`) reads vtables out of it.
3. Add or extend the override in the interface's file. Return the same values and call-result shapes the real client would.
4. To see what a game really calls on real interfaces, `DeveloperTools/SkynetGc` `iface` (`start`, `attach`, `mark`, `timeline`, `query`, `stop`, `status`) traces them against the real Steam. Run `skynet-gc.exe` without arguments to list commands. This needs real Steam and a person: ask the user to run it and bring back the capture folder.

## Checks for hook changes

Build `DeveloperTools/SkynetHookCheck` (Release, net472), then:

- `SkynetHookCheck.exe selftest`: builds every embedded spec offline and exercises small interfaces through native vtables; expect the totals shown in the self-test step of `.github/workflows/ci.yml`. It also covers the net relay (`NetRelayChecks`) and the GC bridge (`GcBridgeChecks`).
- `SkynetHookCheck.exe iat <steam_api64.dll>` (lists the 14 patched imports of a game's DLL).
- `SkynetHookCheck.exe slots --baseline DeveloperTools\SkynetHookCheck\baseline\slots.txt --hits <client hits.tsv> --hits <dedicated hits.tsv>`: every baseline slot must be hit again and overrides still active. There is one `slots*.txt` baseline per game. Slots a run never reached print as `MISSING`. Re-record a baseline only from real runs and on explicit decision, never to make a failure disappear.

## The game does not open (diagnosis)

Read evidence before theorising; read logs before blaming the network.

1. Launcher: `%AppData%\SKYNET\client\launcher.log` says whether the launch was refused (no AppID, 32-bit exe, server unreachable, game already running).
2. Hook: `<game exe folder>\SKYNET\steam_api.log` (and `steam_api.<suffix>.log`, `steam_api.pid<pid>.log` for children). Look at the last lines of the log and the `shim stats:` line (written every minute).
3. `SKYNET\steam_api.hits.tsv`: the interface slots the game reached and the first caller; a slot the game needs but nothing answers shows as not overridden. `iface_nospec` in the stats line means an interface version has no spec.
4. `SKYNET\steam_api.ini`: correct `AppId` (from `steam_appid.txt` next to the exe, else the library entry) and `ServerUrl`; the server answers on that URL (UDP discovery on 27081 when the URL is not set).
5. Timing-sensitive games: `GET /api/games/{appId}/compat` and the launcher environment `SKYNET_INJECT_WAIT_MODULE` / `SKYNET_INJECT_DELAY_MS` (inject after a module loads, plus a settle time).
6. Workshop issues: `SKYNET_UGC_TRACE=1` writes a redacted `ugc-trace.log` beside the hook log. `ISteamHTTP` (`Modules/Shared/SteamHTTP.cs`, class `Http`) answers `200 {}` for any URL except the SDR config, two legacy paths, `/webapi/` (server) and a GET to the server's own host:port under `/api/workshop/items/` or `/workshop/preview/`, which is a real anonymous fetch on a worker thread (short timeout, size cap, few at once; failure = unsuccessful request, `WasTimedOut` on timeout); the trace logs `HTTP preview GET <path> status bytes ms`.
7. A dedicated server: read its own console/log first (`.tmp\dota_dedicated_*` for Dota) before suspecting the network.

Ask the user for: the game and its version, whether its exe is 64-bit, the contents of the hook log (its last 100 lines), the launcher log, and whether the same game runs on another machine.
If you change emulation and the evidence needs a capture of the real Steam behaviour, ask the user to record it (see `skynet-dota-gc`, Learning the real flow) instead of guessing the values.
Do not state that a particular game works or fails unless a log or run proves it.
