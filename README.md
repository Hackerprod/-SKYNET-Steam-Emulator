# SKYNET Steam Emulator

SKYNET lets x64 Steamworks games (clients and dedicated servers) run against a private backend instead of Valve's services. The game keeps its own `steam_api64.dll`; a small library, `SKYNET.Hook.dll`, is injected at process start and answers the game's Steamworks calls from the SKYNET server.

## Components

| Component | Folder | What it is |
| --- | --- | --- |
| Server | `SKYNET server/` | ASP.NET Core (.NET 8) backend. Owns identity, sessions, friends, avatars, lobbies, stats, storage, tickets, game server state, P2P relay queues, SDR certificates and relay, and hosts the Game Coordinators (see Game Coordinator). Serves a Razor web UI and the `/api` surface. Can start dedicated game servers. |
| Launcher | `SKYNET Steam Client/` | WPF app (.NET Framework 4.7.2). Manages the game library, writes the game's `steam_api.ini`, starts the game suspended, injects the hook. The server also uses it, headless, to start dedicated servers. |
| Hook | `SKYNET.Hook/` | `SKYNET.Hook.dll` (.NET Framework 4.7.2, x64), an EasyHook entry assembly injected into the game process. Gives the game's own, unmodified `steam_api64.dll` an in-memory `steamclient64` (only the DLL's import slots are patched in memory) and talks to the server. |
| Developer tools | `DeveloperTools/` | Self-checks for the hook, GC capture and analysis, interface tracer, MCP server, spec generator. None of them is shipped. |

## How a client launch works

1. The launcher (or `SKYNET Steam Client.exe --launch <game exe|game id> [--role client|dedicated] [--log-suffix S] [--hidden] [--pid-file F] [-- game args]`) resolves the session with the server: the web user logged in from this machine, or the configured fallback account.
2. It writes `<game exe folder>\SKYNET\steam_api.ini` with the AppID, language, server URL, account, persona and client instance id (see Configuration).
3. It sets the environment Steam would give the game (`SteamPath`, `SteamAppId`, `SteamGameId`), copies `SKYNET.Hook.dll` and `EasyHook.dll` to a per-build shadow folder under `%TEMP%\SKYNETSteamClient\hook-shadow`, and starts the game suspended with the hook injected (EasyHook). Nothing is written into the game folder except `SKYNET\`.
4. In the still-suspended process the hook loads every `steam_api64.dll` under the game folder and patches, in memory, only the import slots of those DLLs that point to 14 `kernel32`/`advapi32`/`shell32` functions: the DLL then finds a fake Steam registry (pid, `steamclient64.dll` path) and "loads" an in-memory `steamclient64` whose few exports (`CreateInterface`, `Steam_BGetCallback`, `Steam_GetAPICallResult`, ...) are ours. The original DLL does init, callback registration, `RunCallbacks` and call results itself; no export of it is patched. The game's later load of the DLL reuses a patched module. Then the game is resumed. Two system functions are hooked in the game process: `CreateProcessInternalW`, so that every x64 child process of the game under the game folder (a helper process that hosts Steamworks, a game that relaunches itself) is created suspended, gets the same hook injected and is then resumed (a child that arms no `steam_api64.dll` writes no file), and, in a process where no `steam_api64.dll` was found beforehand, `LoadLibraryExW`, so that a copy loaded later from any folder (also as the dependency of an addon) is patched before its load returns. Child processes log to `steam_api.pid<pid>.log`.
5. The interface objects the game receives are built from the vtable specs embedded in the hook (`SKYNET.Hook/specs`, 247 interface versions). Every slot logs and returns a neutral default unless an override answers it (an interface version without a spec file gets a generic table of 256 such default slots instead of NULL, logged as `<version>.slot<N>` and counted as `iface_nospec` in the `shim stats` line): friends, persona, presence and avatars, AppID, language, lobbies (including member data and the lobby game server), stats, achievements and leaderboards, remote storage, the Workshop (`ISteamUGC`: subscriptions, queries over them, install folders), `ISteamGameServerStats`, `ISteamNetworking` P2P, `ISteamNetworkingSockets` connections (relayed through the server, or in memory when client and game server share a process), the server browser (`ISteamMatchmakingServers`), HTTP, Steam Input init, voice, inventory, the Game Coordinator pipe, authentication tickets, `ISteamGameServer`, SteamNetworkingSockets certificates and the SDR network config. Interfaces that need no state (parental settings, Steam TV, app update disabling) answer the neutral default for every method. Alongside the interfaces above, the hook answers ISteamTimeline (events and game phases kept in a per-session JSON file, overlay panels), ISteamHTMLSurface (an embedded browser), ISteamScreenshots (screenshots stored in a per-app folder), ISteamController, ISteamMusic (a small player over the audio files in the `Music` folder) and ISteamMusicRemote, ISteamVideo, ISteamRemotePlay and ISteamAppList (the one app the game reports), each across every committed interface version. Every method an interface family has in a spec version is bound by name in all versions of the family; the ones the legacy refused (publishing, voting, ...) stay default slots.
6. Overrides call the server: `POST /api/auth/steam/session`, `GET /api/friends`, `GET /api/events` (long poll, delivers friend events and GC messages), `POST /api/gamecoordinator/exchange`, `/api/gameservers/*`, `/api/networking/sdr/*`. Callbacks and call results are queued by the hook and delivered from the game's own `RunCallbacks` calls.
7. The hook patches the SDR certificate authority key inside `steamnetworkingsockets.dll` in memory, on the first certificate request, so certificates signed by the SKYNET CA validate. The file on disk is never changed.
8. The hook writes `SKYNET\steam_api.log` (through a writer thread, so a slow disk never blocks the game; see Hook log and stall diagnostics) and, every 2 s, `SKYNET\steam_api.hits.tsv` (every interface slot the game called, whether it is overridden, and the first caller).
9. Game settings and `ISteamRemoteStorage` files are kept on local disk, per account (`FallbackAccountId`), with no server round trip: `SKYNET\userdata\<accountId>\remote` holds the files the game saves through `ISteamRemoteStorage`, `SKYNET\userdata\<accountId>\local` is the folder `ISteamUser::GetUserDataFolder` returns (the engine's `cfg\video.txt`, `user_convars_*.vcfg`, ...).

### Hook log and stall diagnostics

- The log never blocks the game: `Log.W` stamps the line and queues it, one writer thread (`skynet-log`) writes as soon as it wakes. The queue holds at most 16 MiB of text (diagnostics only); lines beyond that are counted and the writer adds `LOG dropped N lines (queue full while the log device was stalled) t=a..b` when the device recovers. A failed write is retried every 250 ms. The log is flushed on an unhandled exception, at process exit, when the last Steam pipe is released and before a deliberate kill (`SHIM-FATAL`); a hard kill of the process, or a native `ExitProcess` without a pipe release, loses what is queued at that moment (the last lines enqueued microseconds before the exit). Capture uploaders have their own unbounded queues and never drop a record. A child process that never runs Steamworks still leaves no log file.
- `ISteamRemoteStorage` writes do not wait for the disk: `FileWriteAsync` and `FileDelete` stage the change in a pending overlay (name -> latest bytes, or a delete tombstone) that every read (exists, size, timestamp, read, async read, file list, quota, share) answers from first, and one write lane (`skynet-rs-store`) persists it; `FileWriteAsync` completes its call result from the lane after the file is on disk (or failed). `FileWrite` and closing a write stream stay synchronous. A file with no staged entry is read from disk as before, so edits from another process stay visible. A write that a newer write replaced finishes with the result of the newer one, and a delete whose persist fails stays deleted for reads and is retried three times before it is reported. The overlay and the lane queue are unbounded if the save disk stalls (by design: a save is never dropped).
- Stall detector (always on, no configuration), lines in `steam_api.log`:
  - `STALL <ms> ms in <call> thread=<id>[ game]`: a hook call took 50 ms or more (inclusive: its own work, a wait on a lock or the disk, or a GC that began meanwhile). At most 20 lines per second.
  - `STALL-GAP <ms> inflight=<call|none> ...`: the game thread (the latest caller of `Steam_BGetCallback`) made no frame call for 2 s. The sample is taken without stopping the thread and carries the in-flight hook call, scheduler `state` and `wait` reason, context switches (`ctxsw`, with the increase since the previous sample), `cpu_ms`/`user_ms`/`kernel_ms` since the last frame, `io_pending`, process I/O in KB since the last frame, `gc=gen0/gen1/gen2` collections counted since the last frame, and the thread start address. Repeated every 5 s (at most 6 times), then `STALL-END <ms>`.
  - `STALL-PROCESS <ms>`: the watchdog itself woke more than 1 s late: managed threads or the whole CLR were frozen (a GC suspension stops the watchdog too) or the machine was starved. It is not proof of an OS-level freeze.
  - Every minute the `shim stats:` line ends with `hook_calls hook_max_ms hook_n10 hook_n50 hook_n250 stall_suppressed gap_max_ms log_written log_dropped log_errors log_lag_max_ms`.
- How to read a `STALL-GAP`: `inflight=<call>` names a hook call that has been running since it started (with `state=Waiting` and almost no `cpu_ms` the thread waits inside that call). `inflight=none` does not mean the engine did it: a thread blocked at the transition into managed code, waiting for a GC suspension or for the loader lock, looks the same, so read `gc=`, `wait=` (`PageIn`/`WrPageIn` = paging from disk) and `io_pending` with it. A gap is not always a fault: the game makes no Steam calls for long stretches of a level load and a synchronous load step may exceed 2 s, so look at the lines just before it (a connect, `RemoteStorage write ...` of the level-load teardown) before blaming anything; the code does not try to mark a map-load window. The hook's worker threads only log after a call or an event, so "all hook threads were silent" proves nothing. The real native stack of a freeze comes from an ETW trace taken while it happens (WPR with the CPU, Disk I/O and File I/O profiles and the wait analysis of the game thread), not from the hook.
- `SkynetHookCheck stall` (also run by `selftest`) exercises all of the above against a stalled log device and a blocked save write. Its thresholds are relative to a baseline measured in the same run. A pass measures the hook's own cost and mechanics: it does NOT mean the game's freeze is fixed.

## How dedicated servers are started

A Game Coordinator can ask the server to start a dedicated game server. The server reserves a port and runs the launcher headless:

```text
"SKYNET Steam Client.exe" --launch <game exe> --role dedicated --log-suffix dedicated_<lobby>_<port> [--hidden] --pid-file <file> -- <game args>
```

The launcher does the same steps as for a client with role `dedicated`, writes the game pid to the pid file and exits; the server tracks the game process. With `--hidden` the game is created suspended with its window hidden, the hook is injected, and the game is resumed only after the hook signals that the `steam_api64.dll` copies are armed (named event `Local\SKYNET_HOOK_READY_<pid>`); the hook then keeps every window of the process hidden. In the dedicated role the hook registers the game server with `/api/gameservers/*` and routes all Game Coordinator traffic as game-server traffic. The server matches the registration to the reservation by port. The launcher is looked up at `..\Client\SKYNET Steam Client.exe` (published layout) or at `..\SKYNET Steam Client\bin\{Release,Debug}\net472\` (repository). The Game Coordinator that implements the start decides the game arguments (see Game Coordinator).

## Repository layout

```text
SKYNET server/          Server, Razor UI, API, Game Coordinator host
  GC/<AppID>/           One Game Coordinator per AppID (TypeScript), contracts, tools
  Services/             State, discovery, SDR certificates and relay, GC host and plugins
  Persistence/          SQLite contexts and migrations (steam.db and the Game Coordinator state)
  Data/                 Runtime databases and generated sdr-relays.ini (git-ignored)
SKYNET Steam Client/    Launcher (WPF)
SKYNET.Hook/            The hook
  Entry/                HookEntryPoint (injection entry, arming, hits table)
  Core/                 ShimImports + ShimThunks (IAT patching, fake registry), SteamClientShim (fake steamclient64), Ifaces (interface objects), CallbackHub (the two callback queues), Session, EventLoop, SpecStore, HookConfig, SdrCertPatcher
  Modules/              Client (one file per interface: friends, lobbies, stats, P2P, storage, apps, utils, input, ...), Server (game server, tickets, SDR), Shared (server client, GC bridge, SDR config, sockets engine, images)
  Overrides/            Method overrides by interface family and method name
  specs/                Vtable specs, one file per interface version (embedded in the DLL)
DeveloperTools/         SkynetHookCheck, SkynetGc, SkynetIfaceHook, SkynetMcp, InterfaceLayoutGen, SteamClientVtableProbe
Shared/                 P2P transport wire contract shared with the server
external/Ts.NET-Runtime Git submodule: the TypeScript host that runs the GC modules
build-publish.cmd       Publishes the self-contained server and the launcher to Publish\SKYNET\SKYNET Server and Publish\SKYNET\SKYNET Client, and packs Publish\SKYNET.zip
```

## Requirements

| Requirement | Purpose |
| --- | --- |
| Windows x64 | Launcher, hook and the games. |
| .NET 8 SDK | Builds and runs the server and the tools. |
| .NET Framework 4.7.2 Developer Pack | Builds the launcher and the hook. |
| Node.js and npm | Optional. Rebuilds the Tailwind CSS and runs typecheck, lint and format checks on the Game Coordinator scripts. |
| A Steamworks game (x64) | Needed to run a client or a dedicated server. |

Clone with the submodule (`SKYNET server` needs `external/Ts.NET-Runtime`):

```powershell
git clone --recurse-submodules https://github.com/Hackerprod/-SKYNET-Steam-Emulator.git
git submodule update --init --recursive      # when already cloned without it
```

## Build

```powershell
dotnet build "SKYNET server\SKYNET server.csproj" -c Debug
dotnet build "SKYNET Steam Client\SKYNET Steam Client.csproj" -c Release   # also builds SKYNET.Hook and copies it beside the launcher
dotnet build "SKYNET.Hook\SKYNET.Hook.csproj" -c Release                   # the hook alone
dotnet build "DeveloperTools\SkynetHookCheck\SkynetHookCheck.csproj" -c Release
.\build-publish.cmd                                                          # Publish\SKYNET (SKYNET Server, SKYNET Client) and Publish\SKYNET.zip
```

The web UI CSS is committed; rebuild it only when changing Tailwind classes:

```powershell
cd "SKYNET server"
npm install
npm run css:build        # npm run css:watch while developing the UI
```

## Run

Server (default `http://0.0.0.0:27080`, UI and API; UDP discovery on `27081`):

```powershell
dotnet run --project "SKYNET server\SKYNET server.csproj"
```

Launcher: start `SKYNET Steam Client.exe`, add a game executable (any x64 exe; the AppID comes from `steam_appid.txt` next to the exe, else from the library entry, and a launch without one is refused; 32-bit exes are refused because the hook is x64 only), set the server URL in Options (or let it discover the server on the LAN) and press play. Headless:

```powershell
& "SKYNET Steam Client\bin\Release\net472\SKYNET Steam Client.exe" --launch "<game folder>\game.exe" -- <game args>
```

The launcher log is `%AppData%\SKYNET\client\launcher.log`.

## Test

| Check | Command |
| --- | --- |
| Server self-checks (no port is bound; each exits non-zero on failure) | `dotnet "SKYNET server\bin\Debug\net8.0\SKYNET server.dll" --verify-persistence` / `--verify-presence` / `--verify-identity` / `--verify-friends` / `--verify-compat` (the Game Coordinator checks are listed under Game Coordinator) |
| Hook self-test: builds every embedded interface spec offline, expects `247 interface objects, 7374 slots built, 0 problems` (it also exercises the small interfaces through their native vtables: `smallifaces`) | `DeveloperTools\SkynetHookCheck\bin\Release\net472\SkynetHookCheck.exe selftest` |
| Slots gate: after a client run, the same client connected to a dedicated server for a minute, and that dedicated server's own run, every slot of the baseline must be hit again (union of the `--hits` files) and the overrides must still be active; the baseline (re-recorded from real runs of the in-memory steamclient) includes the game-server authentication slots, which only a played match reaches, so slots the run did not reach are listed as `MISSING`. Each `slots*.txt` file in `DeveloperTools\SkynetHookCheck\baseline` belongs to the runs of one game | `SkynetHookCheck.exe slots --baseline DeveloperTools\SkynetHookCheck\baseline\slots.txt --hits <client hits.tsv> --hits <client-vs-dedicated hits.tsv> --hits <dedicated hits.tsv>` |
| GC TypeScript typecheck, lint, format | in the Game Coordinator folder (`SKYNET server\GC\<AppID>`): `npm run` scripts (see `SKYNET server/GC/README.md`) |
| Real GC capture and flow analysis, interface tracer | `DeveloperTools\SkynetGc` (see its README) |
| The same tools for AI agents over MCP | `DeveloperTools\SkynetMcp` (see its README; offline check `selftest.ps1`) |

CI (`.github/workflows/ci.yml`) builds the server and runs its self-checks, builds the launcher, and builds the hook with the self-test.

Useful logs: `<game exe folder>\SKYNET\steam_api[.<suffix>].log` (hook), `SKYNET\steam_api[.<suffix>].hits.tsv`, server stdout, `/Admin/GcConsole` (live GC trace).

## Configuration

### Server (`SKYNET server/appsettings.json`)

| Key | Purpose |
| --- | --- |
| `Urls` | HTTP bind address, default `http://0.0.0.0:27080`. |
| `Server:AdvertisedIp`, `Server:HttpPort` | Address and port advertised to clients when the server publishes an endpoint (relay list, game servers). Empty (default): the server picks the local address the client reached it on (a host interface on the client's subnet for game servers). |
| `Discovery:Enabled`, `Discovery:Port` | UDP discovery (`SKYNET_DISCOVER` / `SKYNET_SERVER <url>`), default port `27081`. |
| `NetRelay:Port` | Net relay, always running with the server (TCP, default `27082`): the hook redirects the game's outgoing connections here; the relay terminates TLS with a certificate signed by its own CA (`<Data root>\NetRelay\ca.pfx`, generated once, valid 100 years), opens a new connection to the real destination (its certificate is not validated) and records the flows in `<Data root>\Captures\<session>\flows.jsonl`, every body in full under `bodies\`. `GET /api/netrelay/info` and `GET /api/netrelay/ca` expose the status and the CA certificate. |
| `Data:Root` | Folder of the databases and `sdr-relays.ini`; empty = `SKYNET server/Data`. |
| `Session:TimeoutMinutes` | Session lifetime. |
| `Presence:TimeoutSeconds`, `Presence:SweepIntervalMs` | Online/offline sweep. |
| `GameServers:LeaseTimeoutSeconds` | Game server registration lease. |
| `Sdr:CaKeyId`, `Sdr:Revision`, `Sdr:RelayPort`, `Sdr:Relays`, `Sdr:TypicalPings` | SDR certificate authority key id, relay config revision, UDP relay port (default `28009`), explicit relay nodes and inter-POP latencies (defaults: one relay from `Server:AdvertisedIp` + `Sdr:RelayPort`). |
| `GameCoordinator:TickIntervalMs` | GC TypeScript tick interval. |

### Hook (`<game exe folder>\SKYNET\steam_api.ini`, written by the launcher before every launch)

| Section | Key | Purpose |
| --- | --- | --- |
| `User Settings` | `ClientInstanceId` | Stable client identifier for the session bootstrap. |
| `User Settings` | `FallbackPersonaName`, `FallbackAccountId` | Identity when no web user is active (the account must exist on the server). |
| `Game Settings` | `AppId` | The game's AppID; keys the server-side state. |
| `Game Settings` | `CompatibilityAppId` | Optional AppID reported to the game (`ISteamUtils::GetAppID`, presence); `0`/absent = `AppId`. |
| `Game Settings` | `Languaje` | Game language (spelling kept). |
| `Network Settings` | `ServerUrl` | Server base URL. The launcher writes it from its own setting (default `http://127.0.0.1:27080/`); the hook falls back to `http://127.0.0.1:27080/` (`HookConfig.DefaultServer`) only when the ini has no value. |
| `Capture` | `Session`, `Net`, `Gc`, `RelayPort`, `Hosts` | Capture session name (the folder under the server's `Captures`; one per launch, shared by the recorders), `Net = true` / `Gc = true` for the recorders that run, the server's net relay port (`0`/absent = no relay) and `Hosts`, a comma separated list of host patterns (exact names or `*.suffix`): when present the relay redirects only connections to those names, absent = every connection. Written while a capture is on, and for a game the server has a backend module for (then `Session`, `RelayPort` and the modules' `Hosts`, without `Net`/`Gc`). |
| `Network Settings` | `UseActiveWebUser` | `true` (default): the user is the web user logged in from the caller's IP. |

Access and refresh tokens are runtime session state and are never written to the ini. The per-game values come from the launcher's library (`%AppData%\SKYNET\client\config.json`, game settings window).

### Launcher options

`--launch <target>` takes a game id or a game exe path; `--role client|dedicated` (default `client`), `--log-suffix <S>` (`steam_api.<S>.log`), `--hidden`, `--pid-file <F>`, and `-- <game arguments>`. The environment variable `SKYNET_IGNORE_INSTALLED_STEAM` makes the launcher ignore an installed Steam when it sets the game's environment.

## Network ports

| Port | Protocol | Owner | Purpose |
| --- | --- | --- | --- |
| `27080` | TCP | server | HTTP API and Razor UI. |
| `27081` | UDP | server | Autodiscovery. |
| `27082` | TCP | server | Net relay (`NetRelay:Port`). |
| `28009` | UDP | server | SDR relay. |
| per game | UDP/TCP | dedicated game servers | Ports reserved by the server for a dedicated game server (the Game Coordinator that starts it defines them). |

### Compatibility hints

Some games need the hook injected later than process start. `SKYNET server/Data/compat/games.json` is a small table keyed by AppID; each entry may hold `injectAfterModules` (module names), `injectSettleMs` (default 300) and a `note`. The server serves an entry at `GET /api/games/{appId}/compat` (no login; `{}` when the game has none). Right before a launch the launcher asks for it (1 s timeout) and keeps the last answer per AppID in `config.json`, so it behaves the same offline; with no answer and no cache the start is the default one.

For a game with `injectAfterModules` the launcher starts the game normally (not suspended), polls its module list every 50 ms until all the listed modules are loaded, waits the settle time and then injects (30 s timeout, then it injects anyway); the launcher log shows `inject: waited for <modules> (N ms) + <settle> ms settle`. A game without a hint is started suspended and injected at process start, as always. The environment variables `SKYNET_INJECT_WAIT_MODULE` (one module) and `SKYNET_INJECT_DELAY_MS` (settle) override the hint for experiments.

Umamusume Pretty Derby (AppID 3224770) is not supported and its entry carries only a note: a hook injected at process start crashes `clr.dll` in the game about 1-3 s after the start (3 of 3 runs, also with the Steam client closed), and a delayed injection (after `GameAssembly.dll` plus 2 to 4 s) never happens because the game quits by itself within about 1-3 s without the hook (it restarts itself through Steam). No configuration reached 3 of 3 runs with hook hits, so no `injectAfterModules` is set. `--verify-compat` checks the table.

## Server data

`SKYNET server/Data/steam.db` holds generic Steam state: users, web accounts, sessions, friends, avatars, stats and achievements, remote storage. The Game Coordinators keep their own state in a separate database (see Game Coordinator).

IDs are allocated by the server only: web accounts are "highest account id + 1" starting at `1000` (range `1000`-`2147483647`); a session never creates users (with `UseActiveWebUser = true` the user is the web user of the caller's IP, otherwise the named account must already exist: unknown id = `401`, identity used by another live instance = `409`); game servers keep their own SteamID while it is a real game server id held by no other live endpoint, otherwise the server assigns one from a counter per type starting at `1000`. `--verify-identity` checks this.

## API surface

Groups under `/api`: `auth/steam/session`, `users`, `friends`, `presence`, `stats`, `events`, `lobbies`, `storage`, `auth/tickets`, `gameservers`, `networking/sdr`, `network/p2p`, `gamecoordinator`, `workshop`, `leaderboards`, `apps`, `admin/overview`. The API is stateful: session tokens, active users, lobby ownership, pending events and game server claims affect responses.

## Admin captures

Admin accounts get one capture card in the client's Admin tab with three toggles, saved in the launcher's settings. They apply to the Play button of every game in the library; there is no start or stop button, and a capture ends when the game is closed. Captures are stored only on the SKYNET server, in `Captures\<session>\` under the server's data folder, one folder per capture session (`yyyyMMdd-HHmmss-<game>`; `...-gc-<game>` when the game coordinator is recorded). The launcher and the game's PC keep no capture file; the card shows the session name and the status the server reports for it (`GET /api/captures/<session>/info`, `GET /api/captures`). Administrators browse them in the server's web UI: `/captures` lists the sessions and `/captures/<session>` shows the calls (HTTP exchanges, GC messages, socket/TLS records) with a readable detail pane, read through `GET /api/captures/<session>/calls/<flows|gc|net>[/<id>[/body]]` (web admin cookie or bearer token).

- **Emulation** (on by default): on, the game starts with the SKYNET emulator. Off, the game starts through the real Steam client (`steam://run/<AppID>`) and the SKYNET hook is injected the moment the game process appears, with only the recorders below (it arms none of the emulator, and writes nothing on the game's PC). With Emulation off and both recorders off, the game just starts through the real Steam client, with no hook. A real-Steam launch with a recorder on asks a confirmation first (injection can be detected by Valve Anti-Cheat); it is refused while Steam is not running, the server does not answer, or the game is already running. The two recorders below are independent of Emulation and can be combined freely, so the same game can be recorded against the real Steam and against the emulator and the sessions compared.
- **Game Coordinator capture:** records the messages between the game and its game coordinator, for any game that uses one: with Emulation off those of the real coordinator, with Emulation on those exchanged with the server's own coordinator. In both cases every message, in both directions, is sent to the server in the same record format and appended to `gc.jsonl` of the session.
- **Network capture:** with Emulation on or off, every game started from this client records its traffic: Winsock sends and receives (with the peer address) and TLS plaintext taken from SChannel before encryption and after decryption, sent to the server as `net.jsonl` of the session. Traffic to the SKYNET server is skipped. When the server's net relay is listening, the hook also redirects the game's outgoing TCP connections to the public internet through it (the relay learns the real destination from a one-line preamble the hook writes first) and the relay's own recording of the HTTP requests and responses goes to `flows.jsonl` and `bodies\` of the same session. Enabling the toggle installs the relay's certificate authority in this Windows user's trusted roots (Windows asks to confirm; the toggle's disable asks to remove it); a game that runs as another or an elevated user, or one with its own trust store, does not trust it.

Records leave the game process through a queue that is never bounded and never discards: each one is kept in memory until the server acknowledged it and is retried while the server is unreachable, so a game that ends while the server is down loses what was still queued. Large transfers are recorded whole, base64 encoded. A game that is started while the server does not answer `api/netrelay/info` is not recorded.

### Backend modules and the relay (launcher side)

Independent of the admin toggles, a launch of any player asks the server (`GET /api/backends/for-app/<AppID>`, no login, 1 s timeout) which backend modules are enabled for the game. When there is one and the server's net relay is listening, the launcher writes `[Capture] Session`, `RelayPort` and `Hosts` (the hosts of the enabled modules, `*.suffix` wildcards included) into the ini (a session folder is created for the launch). The hook then redirects only the connections to those hosts through the relay so the server can answer them: a connect carries an address, so the hook hooks name resolution (`getaddrinfo`, `GetAddrInfoW`, `GetAddrInfoExW`, `gethostbyname`), remembers the names each address was resolved for, and redirects a connect only when one of them matches a pattern (same rules as the server's SNI claim); a connect to an address with no known matching name goes straight out. The network capture (admin toggle) still redirects every connection. Without `Net = true` nothing is recorded or uploaded by the hook; the relay's own `flows.jsonl` for the session is written by the server. The hook falls back to a direct connection when the relay does not answer within one second. A server that has no module for the game, is too old to know the endpoint, or does not answer changes nothing for the launch.

There is no setting for it: the launcher decides alone from that query, and the player sees no dialog or option (the relay certificate is installed silently, see below).
When a module relay is going to be used and the relay certificate is not trusted by the Windows user, the launcher (not the hidden/IPC start) installs it during Play without asking: it downloads the CA, checks its thumbprint against the one the server reports and adds it to the user's trusted roots (Windows shows its own confirmation). The attempt is made once (`RelayCertificateAsked` in the launcher config), so a declined Windows prompt does not return on every launch, and a failure never blocks or warns: the game starts anyway, because the hook rewrites the Windows certificate-chain verdict for connections to the relay; a game that validates certificates with its own stack (the sample game does) needs the installed CA and fails the handshake without it without the certificate.

## Backend modules

A backend module lets the SKYNET server answer the online services of a game that does not use Steam's own backend (a game's HTTP API, its CDN, its notification WebSocket), so the game runs against this server and never reaches the original service. A module is a folder of TypeScript, loaded and hot reloaded by the server, in `SKYNET server/Backends/<id>/`:

- `backend.json`: `id`, `name`, `enabled`, `appIds` (the games it serves) and `hosts` (the host names it claims; exact names or `*.suffix`).
- `main.ts`: the routes (`handle` for HTTP, `handleWs` for WebSocket) written with the shared `framework/` and the 26 `be*` host functions the server exposes (storage, time, crypto, HTTP client, session data; see `Backends/runtime-globals.d.ts`).
- `fixtures/`: response bodies taken from a capture.

How it works: the launcher asks the server which modules are enabled for the game about to start (see the launcher side above) and redirects only the hosts those modules claim to the server's net relay (TCP port `NetRelay:Port`, 27082 by default). The relay terminates TLS with its own CA, picks the module by the TLS server name, and runs the module for every request of the connection (HTTP, and WebSocket frames after an upgrade). Hosts no module claims are forwarded unchanged and recorded like any relayed traffic. Every request a module answers is recorded in the launch's capture session as an emulated flow (`backend.module`, `backend.mode`), so it shows in the captures browser.

Each module runs in its own TypeScript VM with its own persistent storage (`backends.db`); a change to a module file reloads it without restarting the server, and the open WebSockets of a reloaded or disabled module are closed with code 1012. Admins manage modules in the server's **Backends** page (enable or disable, live requests, the module's console, reset its data); `GET /api/backends/for-app/<AppID>` is the public lookup the launcher uses.

To write one from a real game: record it with the Network capture toggle (the launcher redirects every connection of the game through the relay and the session keeps the full requests and responses), then generate a starting module from that session with `npm run gen -- <capture> --id <id>` in `SKYNET server/Backends`. The generator writes `backend.json`, a `main.ts` that replays the recorded responses and the fixtures; replace the replayed responses with real logic (login, signatures, tokens) where a game needs it. The sample module `tbh` serves Task Bar Hero: login with an RSA-OAEP session key and signed tokens, its socket.io notification WebSocket, the replayed backend functions and the CDN content. `SKYNET server/Backends/README.md` is the reference (routing, request and response objects, WebSockets, the supported TypeScript subset, host functions, tests).

Checks: `npm test` in `SKYNET server/Backends` (typecheck, lint, format, boundaries, host functions and a VM test harness) and `dotnet "SKYNET server.dll" --verify-backends` (the end-to-end relay, module and WebSocket self-check).

## Game Coordinator

The server hosts Game Coordinators. The host is generic: each game gets one folder `SKYNET server/GC/<AppID>` with TypeScript modules, protobuf contracts generated from the game's own descriptors, persistent state, hot reload and live traces in `/Admin/GcConsole`, and the hook's Game Coordinator pipe forwards the game's messages to it (`POST /api/gamecoordinator/exchange`). Implementing the Game Coordinator of another game means adding its folder; the host, the pipe and the tools are shared. See [`SKYNET server/GC/README.md`](SKYNET%20server/GC/README.md) for the TypeScript API and the capture workflow.

Implemented: Dota 2 (`GC/570`).

### Dota 2

- **State:** `SKYNET server/Data/dota.db` holds lobbies, game servers, profiles and presence, items and equipment, matches, parties, guilds, teams, reports and GC support tables. The `/api/dota` group exposes part of it.
- **Dedicated servers:** `DotaDedicatedServerSupervisor` reserves a port, builds the `dota2.exe -dedicated -ip ... -port ... +tv_port ... +map ...` arguments and runs the launcher headless as described in How dedicated servers are started. The GC matches the registration and the `GCGameServerInfo` message to the reservation by port, and the lobby launches. Launch logs: `.tmp\dota_dedicated_*`.
- **Configuration (`SKYNET server/appsettings.json`):**

| Key | Purpose |
| --- | --- |
| `GameCoordinator:Dota:Dedicated:Enabled` | Allow the server to start dedicated servers. |
| `GameCoordinator:Dota:Dedicated:BindIp`, `PortStart`, `TvPortOffset` | Bind address, first game port (`27025`), SourceTV port offset (`10000`); the TV ports start at `PortStart` + `TvPortOffset` (`37025`). |
| `GameCoordinator:Dota:Dedicated:StartupTimeoutSeconds` | Time a reservation may stay in `Starting`. |
| `GameCoordinator:Dota:Dedicated:ShowWindow` | `true` (default) shows the dedicated server window; `false` starts it hidden (`--hidden`). |

- **Self-checks:** `--verify-gc-ts` and `--verify-dota-cosmetics` (same command form as the server self-checks above).
- **Client log:** launching the client with `-condebug` writes `<dota>\game\dota\console.log`.

## License

MIT, see [`LICENSE`](LICENSE).
