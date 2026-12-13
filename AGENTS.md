# AGENTS.md

Guide for AI agents (and humans) working on SKYNET. It is deliberately short; area details live in the skills under `skills/`.

## Install the skills

The skills are plain folders (`skills/<name>/SKILL.md`, with `name` and `description` in the frontmatter). Before working, install them into the skills location of your agent tool so they load by their description; where your tool has no skills feature, open the files from `skills/` when the table below tells you to. Keep `skills/` as the single source: copy or link the folders, never edit the installed copies.

| Tool | Install |
| --- | --- |
| Claude Code | copy or link each `skills/<name>` into `.claude/skills/` (project) or `~/.claude/skills/` (user) |
| Other tools | follow that tool's own skills or rules mechanism; if it has none, read `skills/<name>/SKILL.md` directly |

## What SKYNET is

SKYNET lets x64 Steamworks games (clients and dedicated servers) and 32-bit Steamworks games (clients) run against a private backend instead of Valve's services. The game keeps its own `steam_api64.dll`; a hook DLL injected at process start answers its Steamworks calls from the SKYNET server.

| Component | Folder | Role |
| --- | --- | --- |
| Server | `SKYNET server/` | ASP.NET Core (.NET 8): identity, sessions, friends, lobbies, stats, storage, P2P/SDR relay, web UI and `/api`. Hosts the Game Coordinators (`GC/<AppID>`, TypeScript) and backend modules (`Backends/<id>`, TypeScript), and can start dedicated servers. |
| Launcher | `SKYNET Steam Client/` | WPF (.NET Framework 4.7.2): game library, writes `steam_api.ini`, starts the game suspended, injects the hook. |
| Aether client | `SKYNET Aether Client/` | .NET 10 front end on the AetherUI engine, published framework-dependent as `SKYNET Aether Client` (needs the .NET 10 Desktop Runtime x64 on the user's PC) beside `SKYNET Client` (it finds the launcher there, or through `SKYNET_LAUNCHER_EXE`; the engine comes from build properties, see README "Aether client package") (library with search and add game, game settings with CHECK/UPDATE of the game files and Options as modals, Stats, Users and Admin screens; it keeps its own presence session on the server, a launcher session with the client instance id `<config id>-aether`): reads and writes the launcher's `config.json` (writes through `ConfigStore.Mutate` and the shared `config.json.lock`; refused while the WPF launcher runs), shares its code (config, server client, `Loc` language tables) by linked sources, uses the server's CSS (`wwwroot/css`), logo and Font Awesome by link (a server CSS edit changes the client look), and has a tray icon with close-to-tray (the launcher's flag) and a single instance that a second start brings forward, starts games through the launcher's `--launch` CLI (for a game with Diagnose problems on it also reads the launcher's `--status-file` feed for the card line and the Problem detected dialog); an admin capture of the real Steam game goes through the launcher's `--capture-real` CLI, so the injection stays in the launcher and the client itself never injects. With the admin Emulation switch off the client asks the real Steam to start the game (`steam://run/<AppID>`). |
| Hook | `SKYNET.Hook/` | In-process library (x64, plus `SKYNET.Hook.x86/`, the same sources built for 32-bit games): in-memory `steamclient64`, interface objects built from `SKYNET.Hook/specs`, talks to the server. |
| Developer tools | `DeveloperTools/` | Hook self-checks, GC capture/analysis, interface tracer, schema and spec generators. Never shipped. |
| TS runtime | `external/Ts.NET-Runtime` | Git submodule: the TypeScript host that runs GC and backend scripts. |

Scope limits: the 32-bit hook runs the client role only (the backend relay works, as does the Winsock/getaddrinfo redirect behind it; no network or GC capture, no dedicated role); SKYNET never touches a real Steam installation of the machine it runs on, except that (a) the launcher or the Aether client closes the Steam client (`steam.exe -shutdown`, never killed, never restarted) only when the user presses UPDATE on a Steam install and confirms, and (b) with the admin Emulation switch off they ask the real Steam to start the game (`steam://run/<AppID>`) and, with a recorder on, the launcher injects the capture hook into that game (`--capture-real`).

## How to work

- Read the code and the area skill before touching anything. Fix the root cause; do not patch a symptom or add a workaround that hides a defect elsewhere.
- Do not invent scope: no refactors, renames or features nobody asked for. Behaviour-preserving cleanups are separate tasks.
- Minor decisions (naming, a default, where a helper lives): take the simplest conservative option and say so out loud in your report. Ask the user only about scope or something irreversible.
- Keep to the conventions of the file you edit. Prefer editing existing files over adding new ones.
- Final report: short, absolute paths, what was checked and what could not be.

## Workflow: A, B, C, D

Use four roles for any non-trivial change. Each role is a separate agent (or a separate pass by a different person); the orchestrator only passes briefs and results. A good brief states the goal, what is already ruled out, the paths to read and a narrow scope.

| Role | Does | Decides |
| --- | --- | --- |
| A, designer | Read-only. Proposes the plan: files to change, sources read, risks, what will NOT change. | The approach. Records exactly what it read. |
| B, plan validator | Independent: receives the plan and the task, not A's conclusions. Looks for wrong fundamental decisions, missing cases and effects on other areas. Repeats until PASS. | Whether the plan may be implemented. Records what it read. |
| C, implementer | Implements only the approved plan. No added scope. Runs the checks of `skynet-validate`. | Nothing beyond the plan; gaps go back to A/B. |
| D, result validator | Reviews the diff and regressions in other areas, runs the checks, and writes adversarial tests (inputs the author did not think of; try to break it). | PASS or FAIL of the result. |

- Nothing lands without D at PASS.
- The collaborating agent never merges or lands a change. After D passes it opens or updates the pull request and the maintainer decides. Only whoever the maintainer explicitly delegates for that task may merge.
- If a role pair does not converge after 3 rounds, stop and escalate to the maintainer with both positions.
- A trivial, obvious task (typo, one-line fix) may skip A and B, never C then D.
- A and B must leave a written record of the files they read; "looked fine" is not a validation.

## If you touch X, load skill Y

| You touch | Load |
| --- | --- |
| Anything, before calling it done or choosing which checks to run | `skynet-validate` |
| `SKYNET.Hook/`, `SKYNET Steam Client/`, specs, interface overrides, injection, a game that will not start | `skynet-hook-emulation` |
| `SKYNET server/GC/`, GC protobuf contracts, Dota dedicated servers, Workshop, game updates | `skynet-dota-gc` |
| Server API/persistence/setup/UI, captures, net relay, `SKYNET server/Backends/`, the TS runtime | `skynet-server-backends` |

## TypeScript runtime gaps (Ts.NET)

GC and backend scripts are written as idiomatic TypeScript. If the runtime fails or lacks a feature, do not add a workaround, a lint rule or a "supported subset" note to dodge it. Instead report the gap as three things: the input (the exact TypeScript), the expected result, and the actual result, reduced to a minimal repro. Recommended practice: if you have a git environment with a remote and permission, open an issue with that repro in the runtime's repository (the URL is in `.gitmodules`, entry `external/Ts.NET-Runtime`); otherwise hand the repro to the user and ask them to file or forward it. The submodule pin moves only by an explicit decision, to a commit whose runtime tests are green.

## Collaboration

- With git and a remote: work on your own branch, commit there, open a pull request and do not merge it. Never push to the main branch, never force-push.
- Without git, without a remote or without permission: ask the user how they want the change delivered. Do not guess.
- Commit messages describe the change; follow the repository's rules about trailers and authorship.

## Operational safety

- Every helper process gets a hard timeout and, for Node, a memory cap (`node --max-old-space-size=<MB>`). No wait loops without a deadline.
- Probe with small inputs; never feed a probe huge sizes or lengths.
- Before a long test, check that no earlier helper of yours is still burning CPU; kill your own PIDs when done and never touch processes you did not start.
- Do not scan whole drives recursively; search inside `<repo>` and the folders you were given.
- Temporary data, scratch databases and captures go in `<scratch>`, outside the repository. Self-checks use their own data and ports, never a running server's data.
- Never run the launcher or hook against a real Steam installation (the launcher's confirmed close on UPDATE is tested only with fakes), and do not run steamcmd or update/modify an installed game unless the user asked for exactly that. `--capture-real` without `--preflight`, and the `steam://run` start of PLAY with the admin Emulation switch off, act on the real Steam: owner-only, never in agent tests.
- Things only the user can do (a real game session, capturing the real Steam flow, a visual check): say precisely what to run and what to bring back; do not claim them as verified.

## Documentation rules

- Docs describe how things work and what their limits are, one sentence per limit.
- No history, ticket narratives, test run counts or "it worked on date X". Results belong in the report, not in the docs.
- When behaviour changes, update the doc that describes it in the same change. Do not add documentation files nobody asked for.
