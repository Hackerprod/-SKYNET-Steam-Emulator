# SKYNET Steam Emulator

SKYNET lets x64 Steamworks games (clients and dedicated servers) and 32-bit Steamworks games (clients) run against a private backend instead of Valve's services. The game keeps its own `steam_api64.dll` / `steam_api.dll`; a small library, `SKYNET.Hook.dll` (x64) or `SKYNET.Hook.x86.dll` (32-bit), is injected at process start and answers the game's Steamworks calls from the SKYNET server.

## Components

| Component | Folder | What it is |
| --- | --- | --- |
| Server | `SKYNET server/` | ASP.NET Core (.NET 8) backend. Owns identity, sessions, friends, avatars, lobbies, stats, storage, tickets, game server state, P2P relay queues, SDR certificates and relay, and hosts the Game Coordinators (see Game Coordinator). Serves a Razor web UI and the `/api` surface. Can start dedicated game servers. |
| Launcher | `SKYNET Steam Client/` | WPF app (.NET Framework 4.7.2). Manages the game library, writes the game's `steam_api.ini`, starts the game suspended, injects the hook. The server also uses it, headless, to start dedicated servers. |
| Hook | `SKYNET.Hook/` | `SKYNET.Hook.dll` (.NET Framework 4.7.2, x64) and `SKYNET.Hook.x86/` (the same sources built as `SKYNET.Hook.x86.dll` for 32-bit games), EasyHook entry assemblies injected into the game process; the launcher picks the build from the exe's PE header. Gives the game's own, unmodified `steam_api64.dll` an in-memory `steamclient64` (only the DLL's import slots are patched in memory) and talks to the server. |
| Developer tools | `DeveloperTools/` | Self-checks for the hook, GC capture and analysis, interface tracer, MCP server, spec generator. None of them is shipped. |

## How a client launch works

1. The launcher (or `SKYNET Steam Client.exe --launch <game exe|game id> [--role client|dedicated] [--log-suffix S] [--hidden] [--pid-file F] [--report-pid F] [-- game args]`) resolves the session with the server: the web user logged in from this machine, or the configured fallback account.
2. It writes `<game exe folder>\SKYNET\steam_api.ini` with the AppID, language, server URL, account, persona and client instance id (see Configuration).
3. It sets the environment Steam would give the game (`SteamPath`, `SteamAppId`, `SteamGameId`), copies `SKYNET.Hook.dll` and `EasyHook.dll` to a per-build shadow folder under `%TEMP%\SKYNETSteamClient\hook-shadow`, and starts the game suspended with the hook injected (EasyHook). Nothing is written into the game folder except `SKYNET\`.
4. In the still-suspended process the hook loads every `steam_api64.dll` under the game folder and patches, in memory, only the import slots of those DLLs that point to 14 `kernel32`/`advapi32`/`shell32` functions: the DLL then finds a fake Steam registry (pid, `steamclient64.dll` path) and "loads" an in-memory `steamclient64` whose few exports (`CreateInterface`, `Steam_BGetCallback`, `Steam_GetAPICallResult`, ...) are ours. The original DLL does init, callback registration, `RunCallbacks` and call results itself; no export of it is patched. The game's later load of the DLL reuses a patched module. Then the game is resumed. Two system functions are hooked in the game process: `CreateProcessInternalW`, so that every child process of the game under the game folder that has the hook's own bitness (a helper process that hosts Steamworks, a game that relaunches itself) is created suspended, gets the same hook injected and is then resumed (a child that arms no `steam_api64.dll` writes no file), and, in a process where no `steam_api64.dll` was found beforehand, `LoadLibraryExW`, so that a copy loaded later from any folder (also as the dependency of an addon) is patched before its load returns. Child processes log to `steam_api.pid<pid>.log`.
5. The interface objects the game receives are built from the vtable specs embedded in the hook (`SKYNET.Hook/specs`, 247 interface versions). Every slot logs and returns a neutral default unless an override answers it (an interface version without a spec file gets a generic table of 256 such default slots instead of NULL, logged as `<version>.slot<N>` and counted as `iface_nospec` in the `shim stats` line): friends, persona, presence and avatars, AppID, language, lobbies (including member data and the lobby game server), stats, achievements and leaderboards, remote storage, the Workshop (`ISteamUGC`: subscriptions, listing queries answered by the server, install folders; see Hosted Workshop), `ISteamGameServerStats`, `ISteamNetworking` P2P, `ISteamNetworkingSockets` connections (relayed through the server, or in memory when client and game server share a process), the server browser (`ISteamMatchmakingServers`), HTTP, Steam Input init, voice, inventory, the Game Coordinator pipe, authentication tickets, `ISteamGameServer`, SteamNetworkingSockets certificates and the SDR network config. Interfaces that need no state (parental settings, Steam TV, app update disabling) answer the neutral default for every method. Alongside the interfaces above, the hook answers ISteamTimeline (events and game phases kept in a per-session JSON file, overlay panels), ISteamHTMLSurface (an embedded browser), ISteamScreenshots (screenshots stored in a per-app folder), ISteamController, ISteamMusic (a small player over the audio files in the `Music` folder) and ISteamMusicRemote, ISteamVideo, ISteamRemotePlay and ISteamAppList (the one app the game reports), each across every committed interface version. Every method an interface family has in a spec version is bound by name in all versions of the family; the ones the legacy refused (publishing, voting, ...) stay default slots.
6. Overrides call the server: `POST /api/auth/steam/session`, `GET /api/friends`, `GET /api/events` (long poll, delivers friend events and GC messages), `POST /api/gamecoordinator/exchange`, `/api/gameservers/*`, `/api/networking/sdr/*`. Callbacks and call results are queued by the hook and delivered from the game's own `RunCallbacks` calls.
7. The hook patches the SDR certificate authority key inside `steamnetworkingsockets.dll` in memory, on the first certificate request, so certificates signed by the SKYNET CA validate. The file on disk is never changed.
8. The hook writes `SKYNET\steam_api.log` (through a writer thread, so a slow disk never blocks the game; see Hook log and stall diagnostics) and, every 2 s, `SKYNET\steam_api.hits.tsv` (every interface slot the game called, whether it is overridden, and the first caller).
9. Game settings and `ISteamRemoteStorage` files are kept on local disk, per account (`FallbackAccountId`), with no server round trip: `SKYNET\userdata\<accountId>\remote` holds the files the game saves through `ISteamRemoteStorage`, `SKYNET\userdata\<accountId>\local` is the folder `ISteamUser::GetUserDataFolder` returns (the engine's `cfg\video.txt`, `user_convars_*.vcfg`, ...).

### Hook log and stall diagnostics

- The log never blocks the game: lines are queued and one writer thread (`skynet-log`) writes them; if the log device stalls, lines beyond 16 MiB are dropped and counted (`LOG dropped N lines`). The log is flushed on exit and before a deliberate kill.
- `ISteamRemoteStorage` writes do not wait for the disk: they are staged in an overlay that every read answers from first, and one write lane persists them.
- Stall lines in `steam_api.log` (always on): `STALL <ms> ms in <call>` (a hook call took 50 ms or more), `STALL-GAP <ms> inflight=<call|none>` (the game thread made no frame call for 2 s) and `STALL-PROCESS <ms>` (the watchdog itself woke more than 1 s late). A gap is not always a fault: level loads can pause the game for seconds, so read the lines before it. The `shim stats:` line every minute summarises hook calls and log health.
- `SkynetHookCheck stall` (also run by `selftest`) exercises all of the above.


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
languages/              How to add a web UI or launcher language (drop-in JSON packs)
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
| Node.js and npm | Optional. Runs typecheck, lint and format checks on the Game Coordinator scripts and the backend modules. |
| A Steamworks game (x64 or 32-bit) | Needed to run a client or a dedicated server. |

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

The web UI styles are plain CSS under `SKYNET server/wwwroot/css` (base, shell, shared components, one file per page area); there is no CSS build step.

## Run

Server (default `http://0.0.0.0:27080`, UI and API; UDP discovery on `27081`):

```powershell
dotnet run --project "SKYNET server\SKYNET server.csproj"
```

Launcher: start `SKYNET Steam Client.exe`, add a game executable (an x64 or 32-bit exe, the PE header picks the hook; the AppID comes from `steam_appid.txt` next to the exe, else from the library entry, and a launch without one is refused; a 32-bit game runs as a client only, without network or GC capture (the relay of the server's backend modules works; for a Unity Mono game the launcher puts the public relay CA of the configured server in Mono's per-user store, `%APPDATA%\.mono\certs\Trust`, for the length of the run: it is logged in `launcher.log` and removed when the game or the launcher ends, or at the next launcher start), and is not started when `SKYNET.Hook.x86.dll` is missing beside the launcher), set the server URL in Options (or let it discover the server on the LAN) and press play. Headless:

```powershell
& "SKYNET Steam Client\bin\Release\net472\SKYNET Steam Client.exe" --launch "<game folder>\game.exe" -- <game args>
```

The launcher log is `%AppData%\SKYNET\client\launcher.log`.

### First run

A server with no administrator account starts in setup mode: it logs the address `http://localhost:<port>/setup` and the wizard (Welcome, Administrator, Network, Dota, Review) opens there with no code; the first visitor on the network who finishes it becomes the administrator, so finish the setup before exposing the server. Every other page redirects there until the wizard has created the administrator (`/api` and `/mcp` stay reachable); then `/setup` redirects to `/` (its handlers answer `404`). The optional Network step only sets the advertised IP (the dedicated server settings are never changed by the setup; they are decided per lobby and editable in the admin panel). The optional Dota step picks `dota2.exe` in the same server-side folder browser as the Dota page of the admin panel (a Dota 2 found in the Steam libraries of the machine is only suggested), shows the game version read from `steam.inf`, and loads the item catalog when asked; folder and items are applied at once (not at Finish) with the same logic as that page. There is no default account; the wizard opens again only if the server starts with no administrator (a restored database, a wrong `Data:Root`).

Limits: whoever reaches the server first can become the administrator; the password and the setup session travel unencrypted over `http`; non-admin accounts cannot sign in until the setup is finished.

## Test

| Check | Command |
| --- | --- |
| Server self-checks (no port is bound; each exits non-zero on failure) | `dotnet "SKYNET server\bin\Debug\net8.0\SKYNET server.dll" --verify-persistence` / `--verify-presence` / `--verify-identity` / `--verify-friends` / `--verify-compat` / `--verify-workshop` / `--verify-setup` / `--verify-updates` / `--verify-client-updates` / `--verify-gc-switch` / `--verify-i18n-web` (the Game Coordinator checks are listed under Game Coordinator) |
| Hook self-test: builds every embedded interface spec offline, expects no problems (it also exercises the small interfaces through their native vtables) | `DeveloperTools\SkynetHookCheck\bin\Release\net472\SkynetHookCheck.exe selftest` |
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
| (environment) | `SKYNET_UGC_TRACE=1` | Set in the launcher environment (not an ini key): the hook writes `ugc-trace.log` next to its log, a redacted, size-capped trace of the `ISteamUGC` calls and the overlay, HTTP and `ISteamApps` calls around it; off by default. Free text such as the search text is cut to 40 characters and cannot be scrubbed of a secret typed into it. |
| `Network Settings` | `UseActiveWebUser` | `true` (default): the user is the web user logged in from the caller's IP. |

Access and refresh tokens are runtime session state and are never written to the ini. The per-game values come from the launcher's library (`%AppData%\SKYNET\client\config.json`, game settings window).

### Launcher options

`--launch <target>` takes a game id or a game exe path; `--role client|dedicated` (default `client`), `--log-suffix <S>` (`steam_api.<S>.log`), `--hidden`, `--pid-file <F>` (write the game pid and exit at once), `--report-pid <F>` (write the game pid atomically, creating its folder, and keep waiting; for a caller that watches the game, such as the Aether client), and `-- <game arguments>`. The environment variable `SKYNET_CLIENT_DIR` (an absolute path; a relative one is ignored and logged) replaces `%AppData%\SKYNET\client` for config.json, launcher.log and the other data of the launcher and the Aether client, so test runs do not touch the real profile (the Mono CA store is not moved by it). The environment variable `SKYNET_IGNORE_INSTALLED_STEAM` makes the launcher ignore an installed Steam when it sets the game's environment.

Writes to `config.json` by the headless launcher and by the Aether client are a read, change and write under an exclusive file lock, `config.json.lock`, in the data folder (freed by the OS if its holder dies; a writer waits up to 5 s and then reports it as busy). A `--launch` persists only what it changed: the game's last-played time and resolved AppID (library games only), compatibility hints and a server URL found by discovery; a failed write is a line in `launcher.log` and never fails the launch or changes its exit code. A `config.json` that cannot be parsed is never overwritten. The Aether client writes the library sort, the removal of a game (with its diagnostic bundles) and the language, and shows one line when a write fails. The WPF launcher saves the whole file without the lock and from its own in-memory copy, so the Aether client refuses to write while the WPF launcher is running (one line: exit it from the tray icon), and a `--launch` write made while the WPF launcher runs can be overwritten by its next save; neither check sees a WPF launcher in another Windows session. The Aether client re-reads `config.json` within about a second of a change on disk. Its Sign-out opens the server's logout page in the default browser and signs the web user out only when that browser holds the web session.

### Languages

The web UI and the launcher ship English and Spanish and discover any other language at start-up, so adding one needs no rebuild. A language is a flat JSON file named after its code (`languages\ru.json` next to the exe) whose keys are the same as the program's; a missing key shows the English text. `--export-language-template <file.json>` on the server and on the launcher writes the complete English text to start from. The language menu, the language cookie, `Accept-Language` matching (and the launcher's first-launch detection) all use the discovered list. A malformed pack is skipped with a log line. The Aether client (dev-only front end on AetherUI; library, Stats, Users and Admin screens) uses the launcher's own tables and the `languages` folder of the launcher exe it finds, ships none of its own, and picks the language like the launcher (`uiLanguage` in config.json, else the Windows display language); choosing a language in its header or drawer applies it at once and stores it as `uiLanguage` (a first run, with config.json present and no language stored, stores the detected one once), and the language is read once at start. Steps and rules are in [`languages/README.md`](languages/README.md).

## Network ports

| Port | Protocol | Owner | Purpose |
| --- | --- | --- | --- |
| `27080` | TCP | server | HTTP API and Razor UI. |
| `27081` | UDP | server | Autodiscovery. |
| `27082` | TCP | server | Net relay (`NetRelay:Port`). |
| `28009` | UDP | server | SDR relay. |
| per game | UDP/TCP | dedicated game servers | Ports reserved by the server for a dedicated game server (the Game Coordinator that starts it defines them). |

### Compatibility hints

`SKYNET server/Data/compat/games.json` is an optional per-game table keyed by AppID (`injectAfterModules`, `injectSettleMs`, `note`), served at `GET /api/games/{appId}/compat` (`{}` when the game has no entry). Before a launch the launcher asks for it (1 s timeout, last answer cached in `config.json`). For a game with `injectAfterModules` it starts the game normally, waits until those modules are loaded plus the settle time, then injects; a game without an entry is started suspended and injected at process start. `SKYNET_INJECT_WAIT_MODULE` and `SKYNET_INJECT_DELAY_MS` override the entry for experiments.

## Server data

`SKYNET server/Data/steam.db` holds generic Steam state: users, web accounts, sessions, friends, avatars, stats and achievements, remote storage. The Game Coordinators keep their own state in a separate database (see Game Coordinator).

IDs are allocated by the server only: web accounts are "highest account id + 1" starting at `1000` (range `1000`-`2147483647`); a session never creates users (with `UseActiveWebUser = true` the user is the web user of the caller's IP, otherwise the named account must already exist: unknown id = `401`, identity used by another live instance = `409`); game servers keep their own SteamID while it is a real game server id held by no other live endpoint, otherwise the server assigns one from a counter per type starting at `1000`. `--verify-identity` checks this.

## API surface

Groups under `/api`: `auth/steam/session`, `users`, `friends`, `presence`, `stats`, `events`, `lobbies`, `storage`, `auth/tickets`, `gameservers`, `networking/sdr`, `network/p2p`, `gamecoordinator`, `workshop`, `leaderboards`, `apps`, `admin/overview`. The API is stateful: session tokens, active users, lobby ownership, pending events and game server claims affect responses.

### Hosted Workshop

Dota 2 bot scripts only, local network only. The server stores packages an admin imports from a folder or zip, or fetches with steamcmd (one public item id, anonymous login). Every source goes through one validator that repackages it into `Data\Workshop\570\<id>\r<rev>\package.zip`; items start hidden and are served only while public and not banned, and clients cannot create or change them. The admin page `/admin/workshop` manages them (showing an item needs a package) and lists suggested bot scripts from `Workshop:Suggestions` in `appsettings.json`: one Add click fetches the item with steamcmd, skipping disallowed file types, and makes it public; the optional "Skip files of types that are not allowed" import setting (off by default) drops disallowed files and lists them on the item instead of refusing the import. Game clients (not dedicated servers) list items with `GET /api/workshop/query` and download with `GET /api/workshop/items/{id}/package` (Range, ETag = package hash); the preview image is the only unauthenticated route. The hook fetches a game's `ISteamHTTP` GET of those preview routes from the server for real; every other `ISteamHTTP` URL keeps getting `200 {}`. There are no votes: vote and subscriber figures are a read-only snapshot taken from Steam.

The hook's `DownloadItem` downloads, verifies and extracts a hosted item into `<game>\dota\scripts\vscripts\skynet_ws` (`<game folder>\SKYNET\Workshop` when that folder does not exist, or `SKYNET_WORKSHOP_ROOT`), because the game resolves script `require` paths only under `scripts\vscripts`; an item counts as installed only with SKYNET's own marker. The game only resolves item ids below 2^31, so a larger Steam id is hosted under a local alias in 2000000001..2147483647 (the admin row shows both ids); items imported without an id get ids from the same range.

steamcmd is owned by the server: its copy lives in `<data folder>\steamcmd\steamcmd.exe` and is downloaded from Valve's public installer (HTTPS, only `steamcmd.exe` is extracted) the first time a fetch or update needs it or when an admin presses Prepare steamcmd on `/admin/workshop`; the first run lets steamcmd update itself, which takes minutes. Search order: `Workshop:SteamCmdPath`, the path saved on that page, the managed copy, `steamcmd.exe` on `PATH`. A server without internet gets a message with the exact folder to copy `steamcmd.exe` into.

Title, description, tags, preview and last-update date are read from Steam's public details API and image hosts (strict address, type and size checks) only when the admin fetches an item with steamcmd or presses Fetch metadata. Without network they are edited by hand, and edited fields are never overwritten.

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

Each game coordinator can be turned off and on without restarting the server in the Game coordinators section of the admin page (`/admin#coordinators`; stored in the server database, on by default). A disabled coordinator never answers; other games, the Workshop and the public stats are not affected. Running dedicated servers are not stopped but cannot report to it, so their results are lost, and data it stored earlier is not cleaned. In Dota 2 the game shows its own "searching for the Dota 2 coordinator" notice, only the default bots are offered, and it reconnects by itself once the coordinator is on again.

### Dota 2

- **State:** `SKYNET server/Data/dota.db` holds lobbies, game servers, profiles and presence, items and equipment (including the selected and unlocked style of each item), matches, parties, guilds, teams, reports and GC support tables. The `/api/dota` group exposes part of it.
- **Admin page:** install path, client version and cosmetic items are set on `/admin/dota`; folder browsing lists folders of the PC running the server.
- **Game updates and the update index (one card, one Check):** the Game updates card on `/admin/dota` shows the installed build of the server's own Dota 2 copy (the Steam library `appmanifest_570.acf` when the Steam client wrote it cleanly and it is not older than steamcmd's, otherwise the `appmanifest_570.acf` steamcmd keeps in the game folder), the public build that Check reads with `steamcmd +app_info_print 570` (anonymous login, no credentials stored) and the state of the update index. The copy is updated with the Steam client on the server PC: update Dota 2 there and press Check. Check is the only operation of the card: it asks Valve for the latest build, evaluates the installed copy and brings the published index up to date for it, creating the first index or regenerating one that is older than the installed build, in the same job with one progress bar and one Cancel; on an index that is already current it reads nothing and answers in seconds. There is no mode to choose. The card has no steamcmd update button, because anonymous steamcmd can leave depots on an older version while reporting success; if someone runs `steamcmd +app_update` by hand, the card compares the depots with the manifests Steam publishes for that build and shows the copy as not up to date (listing the depots) instead of trusting steamcmd's record. steamcmd is started once at a time, shared with the Workshop. Limits: only the configured game folder is read (`Updates:Apps`, by default the Dota path), a build the card cannot compare is shown as not confirmed rather than up to date, and a state file written before the steamcmd run guard existed has no `LastRunUtc`, so a Steam-written file is trusted without that check until the next steamcmd update run.
- **Update index:** the index is a manifest of the game folder (SHA-256 per 1 MiB chunk), leaving out what the user, the game or SKYNET write there (user cfg, `skynet_ws`, `dota_addons`, `steamapps`, logs, the `SKYNET` folder). It is built only by Check (and once when the server starts, never a first index then), never beside a game update and never while a game or dedicated server is open. Files whose size and time did not change are not read again; a changed file is read in 4 MiB blocks by a reader thread while another hashes them, because the disk is the limit (a USB disk is about twice as fast with large reads); the job runs at normal priority, since it already refuses to run while a game is open. For the game's `game/dota/pak01_NNN.vpk` archives the server also reads the `pak01_dir.vpk` directory (VPK v2), which carries an MD5 for every 1 MiB of every archive (only the entries without the `0x10000` flag describe the chunk they point at: on the real game those are 372 of the 711 archives, about 47% of the game's bytes; the other archives always read normally): when a chunk has the same MD5 as in the previous index (the server keeps a private cache of MD5 and SHA-256 per chunk next to the index, never in the manifest) and the file has the same size, its SHA-256 is taken from the cache without reading the chunk, and the card says how much was reused and how much was read. If the directory cannot be parsed or its own checksums do not match, the cache is missing or damaged, or a file has another size than the directory implies, the file is read normally; before reusing, a random sample of the reused chunks (1%, at least 16 and at most 256 chunks of 1 MiB) is read and compared, and any difference discards the reuse for that run and reads everything; on a big game that catches a wholesale replacement of archives, not a single edited chunk (256 of about 38,000 reusable chunks is under 1% per altered chunk). The result is the same manifest a full read gives. Limits: the first index (no cache) reads everything and seeds the cache, about 52% of the game is read normally (the flagged archives, about 43%, and everything that is not a VPK archive, about 9%), so a full regeneration reads roughly half of what it did before, the directory's MD5s are trusted as the state Steam verified, so an archive edited by hand with the same size and the same directory is not noticed unless the spot-check happens to read the edited chunk, a file replaced keeping its size and time is not noticed, the manifest is unsigned and meant for a trusted local network, one build is published at a time, and the number of file streams is capped. Launchers signed in to the game fetch `GET /api/updates/{appId}/info`, `/manifest/{manifestId}` and `/file` (always a Range); a path is served only if it is an entry of the published manifest, a changed file answers 409, an old manifest id 410, and nothing is served (503) while an update owns the folder or until the index is regenerated after it. An index also counts as older than the game when the installed build (the one the Steam-written or steamcmd record gives; the client version only when a build is unknown) is not the build it was made from: the server then announces it as `refreshing` with `indexStale` and no manifest id, so a launcher says the server is preparing the update instead of reporting up to date, and the card shows it; a failed or cancelled index in that state leaves launchers waiting until a Check succeeds.
- **Update check (launcher):** in a game's settings, Check asks the server for the published build and manifest and compares them with the install: the update root is the folder above the exe that holds `game\dota\steam.inf`, and files are compared by size (quick) or, once the launcher has a record of what it last verified, against that record, which also sees a same-size change on the server and counts files it cannot judge without reading them as unverified (never as plain up to date); Full check also reads every file and compares 1 MiB chunk hashes (cancelable), and when it finds no difference it saves that record in `.skynet-update` (the only thing a check writes). The result is up to date, update available (files and an upper bound of bytes), server without index, server updating, not supported or no network. An install that sits under a Steam library (`appmanifest_<appId>.acf` in a parent folder) is updated when its layout lets the update be recorded in Steam and the server publishes Steam's state (see Update (launcher)); otherwise it is only checked, with the advice to update it from Steam. The updates section appears only in the settings of Dota 2 (App ID 570), in the launcher's settings window and in the game detail screen of the Aether client (the Settings button of a card). It only issues GET requests, never writes to the game folder, and rejects a manifest with any path that is not a plain relative name. The launcher's own session may ask about the game it shows. Limits: Dota 2 layout only, files are matched by position and size or chunk, and added files are not listed. A quick check by the record trusts a file that is unchanged since it was last verified (size and modification time); only a full check reads the contents.
- **Update (launcher):** after a check, UPDATE brings an install that is behind the server up to its version. It compares the install with the manifest by hash, then fetches only the chunks that differ with Range requests, checks each against its SHA-256 before it goes into a staging file on the game folder's own drive (chunks already right in place are copied locally), and replaces each finished file atomically, putting the old one back if the new one does not read back right; `steam.inf` goes last and a record under `.skynet-update` says what was installed and, per file, its size, modification time and content fingerprint when it was last verified, so later updates delete only files an earlier update put there (rows a check wrote are marked in `observed.json` and never deleted) and do not read a file that is unchanged since it was last verified (size and modification time) and has the server's content (the first comparison of an install, an install that needs repair or one with an unreadable record reads every file). A cut or a cancel keeps the verified chunks and UPDATE continues from them. It never installs an equal or older version, and refuses to run while the game or a dedicated server is open from the folder, when a folder of the install is a junction or link (also when it becomes one during the update), or when the drive lacks room. Repair: an update that was not finished, or an install with no readable record whose full check finds different files, is verified file by file and completed by the next UPDATE. Play does not refuse an unfinished install: it warns and asks for a "Launch anyway" confirmation. Limits: a file changed without changing its size and modification time (bit rot, a tool that restores both, an antivirus or Steam rewriting it with the time preserved) is caught only by a full check, which also makes the next UPDATE read every file; a file written by an update is read once more by the next one because it is too recent to vouch for. Dota 2 layout only, trusted LAN and an unsigned manifest, one connection at a time, chunks are reused only at the same file and offset, a read-only file is replaced and keeps its read-only mark, a file held open by another program or denied by permissions stops the update (resumable), paths too long for Windows are refused before anything is written, and installs under a Steam library are updated only where their layout lets the update be recorded and the server publishes Steam's state.
- **Updates in the Aether client:** the game detail screen runs the launcher's own update code (linked sources, no launcher process involved): CHECK, FULL CHECK, UPDATE and cancel behave as in the settings window, the Steam confirmation and the `steam.exe -shutdown` step are the same, and a result is shown in the interface language. The operation belongs to the client, not to the screen: it goes on when the screen is left, ends (resumable) when the game is removed from the library, and when the client closes it is cancelled and the client waits a few seconds for the run to write its journal. The detail screen starts "not checked" each time it is opened. PLAY and LAUNCH NOW are refused with a message while that game updates, and a game whose last update did not finish asks for the "Launch anyway" confirmation first. Two programs updating the same install are serialised by the install's lock (the second reports another update). The detail screen is read-only apart from this (editing a game's settings stays in the launcher); it shows a button for the game's diagnostics folder when one exists.
- **Update of a Steam install (launcher):** a `<library>\steamapps\common\<folder>` install that has its `appmanifest_<appId>.acf` beside `common` is updated like any other, and once every file is verified by hash the launcher makes Steam's own state file say so: it rewrites only the build, state, byte counters, the `StagedDepots` block, the manifest and size of the depots the server published, `SizeOnDisk` and `LastUpdated`, after keeping a copy of the original under `.skynet-update\acf-backup`, with an atomic swap and a read back. The server publishes that state in `info.steam` only when it can vouch for it and it is exactly the served build: the Steam-written library file (a clean finished install of this folder, written after the last steamcmd update), or steamcmd's own file when every depot in it has the manifest Steam publishes for that build. steamcmd can report success while leaving some depots on an older version; the card then says the copy is not up to date (listing the depots) and `info.steam` is left out, so launchers are not told the copy is current. A server with only steamcmd cannot confirm a copy without a snapshot of its build (one Check records it), and a required depot that is absent from the acf is not detected. Steam (`steam.exe` and `steamwebhelper.exe`) must be closed while files change and is checked again before every file swap and before the write. When UPDATE is pressed with Steam running and the game is not, the launcher (or the Aether client) asks for confirmation; once the run is ready to change files it runs `steam.exe -shutdown` (only if `steam.exe` is running; with only `steamwebhelper.exe` left it just waits), waits up to 60 seconds for both to exit on two polls in a row, and goes on. It never ends Steam's processes and never starts Steam again; if Steam does not close, the update stops and nothing in the install is changed. A cut between the files and the state file is finished by the next UPDATE. Backups of replaced files go to another local drive when the game's drive fits growth plus the biggest file but not twice it. Limits: steamcmd's inner folder layout stays check-only, Steam can still start between the last check and the swap, whether Steam accepts the file without verifying is not guaranteed, and turning off Steam's automatic update of Dota 2 is advised.
- **Dedicated servers:** `DotaDedicatedServerSupervisor` reserves a port, builds the `dota2.exe -dedicated -ip ... -port ... +tv_port ... +map ...` arguments and runs the launcher headless as described in How dedicated servers are started. The GC matches the registration and the `GCGameServerInfo` message to the reservation by port, and the lobby launches. Launch logs: `.tmp\dota_dedicated_*`.
- **Configuration (`SKYNET server/appsettings.json`):**

| Key | Purpose |
| --- | --- |
| `GameCoordinator:Dota:Dedicated:Enabled` | Allow the server to start dedicated servers. |
| `GameCoordinator:Dota:Dedicated:BindIp`, `PortStart`, `TvPortOffset` | Bind address, first game port (`27025`), SourceTV port offset (`10000`); the TV ports start at `PortStart` + `TvPortOffset` (`37025`). |
| `GameCoordinator:Dota:Dedicated:StartupTimeoutSeconds` | Time a reservation may stay in `Starting`. |
| `GameCoordinator:Dota:Dedicated:ShowWindow` | `true` (default) shows the dedicated server window; `false` starts it hidden (`--hidden`). |
| `GameCoordinator:Dota:ComputeConductFromReports` | `false` (default): every account has maximum conduct (reports and abandons are only counted); `true` computes it from them. |

- **Self-checks:** `--verify-gc-ts` and `--verify-dota-cosmetics` (same command form as the server self-checks above).
- **Client log:** launching the client with `-condebug` writes `<dota>\game\dota\console.log`.

## License

MIT, see [`LICENSE`](LICENSE).
