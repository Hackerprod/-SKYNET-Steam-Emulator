---
name: skynet-validate
description: Load before calling any SKYNET change done (server, hook, launcher, Game Coordinator, backend modules, web UI), when choosing which checks to run, or when diagnosing a failing verification.
---

# Validating a SKYNET change

Pick the checks from what you touched, run them, and report what you could not run. `<repo>` is the repository root, `<scratch>` a throwaway folder outside it.

## Change to checks

| Touched | Run |
| --- | --- |
| `SKYNET server/` (C#) | `dotnet build "SKYNET server/SKYNET server.csproj" -c Debug`, then the `--verify-*` self-checks below |
| `SKYNET.Hook/` | `dotnet build SKYNET.Hook/SKYNET.Hook.csproj -c Release`, build `DeveloperTools/SkynetHookCheck`, then `SkynetHookCheck.exe selftest` (see `skynet-hook-emulation` for `slots`) |
| `SKYNET Steam Client/` | `dotnet build "SKYNET Steam Client/SKYNET Steam Client.csproj" -c Release` (also builds the hook) |
| `SKYNET server/GC/570` | `npm test` in that folder, rebuild the server, `--verify-gc-ts` |
| `SKYNET server/Backends` | `npm test` in that folder, `--verify-backends`, `--verify-netrelay` |
| Razor pages / `wwwroot` | build; from `<repo>`: `node tools/verify-setup-http.mjs` / `verify-setup-ui.mjs` / `verify-coordinators-ui.mjs` for setup and admin pages |
| `.github/workflows/ci.yml` | keep it consistent with the commands below; CI is the minimum bar |

The CI workflow (`.github/workflows/ci.yml`) is the reference list of what must stay green: server build plus self-checks, launcher build, hook build plus `selftest`. The `selftest` totals (interface objects, slots, problems) are printed in the workflow's self-test step; compare against that line, do not memorize a number.

## Server self-checks

Build first (`dotnet build "SKYNET server/SKYNET server.csproj" -c Debug`; use `-c Release` and `bin\Release\net8.0` if that is the configuration you built). Launch from `SKYNET server` (`cd "<repo>/SKYNET server"`); each check exits non-zero on failure and binds no port:

```powershell
dotnet "bin\Debug\net8.0\SKYNET server.dll" --verify-<name>
```

Names present in `SKYNET server/Program.cs`: `persistence`, `presence`, `identity`, `friends`, `compat`, `workshop`, `setup`, `updates`, `client-updates`, `gc-switch`, `i18n-web`, `gc-ts`, `dota-cosmetics`, `backends`, `netrelay`, `webapi`, `p2p`, `plugins`. Confirm with `grep -n '"--verify-' "SKYNET server/Program.cs"` since flags are added over time. Run the ones for the area you touched plus `persistence` and `identity` when state or IDs are involved. Keep `SKYNET_GC_ROOT` unset (that variable repoints the GC catalog and hides the fixture's sample coordinator).

Where each command runs from: `dotnet build` and the git-level commands from `<repo>`; `--verify-*` and `npm run css:build` from `SKYNET server`; `npm test` from `SKYNET server/Backends` or `SKYNET server/GC/570`; `node tools/verify-*.mjs` from `<repo>` (the scripts are in the root `tools/` folder).

## Safe execution

- Hard timeout on every command; a hung check is a failure to report, not something to wait out.
- Node: `node --max-old-space-size=512 ...`. Keep test sizes small.
- Self-checks and `tools/verify-setup-*.mjs` use their own data root and spare ports. Point them at an empty folder under `<scratch>` (`verify-setup-http.mjs <build-dir> <scratch-dir>` refuses a non-empty one). Never aim them at a running server or real data.
- Before a long test, confirm no earlier helper of yours still uses CPU; kill your own PIDs afterwards and delete temp files in `<scratch>`.
- Do not run `steamcmd`, update installed games or touch a real Steam installation as part of validation. `--capture-real` without `--preflight`, and the `steam://run` start of PLAY with the admin Emulation switch off, act on the real Steam: owner-only, never in agent tests.

## TypeScript runtime cycles

Validation of a change that depends on the TS runtime is the full list: server build, every `--verify-*` that applies (`gc-ts`, `backends`, `netrelay`, `persistence`, `webapi`, `identity`, `presence`, `friends`, `p2p`, `dota-cosmetics`, `workshop`, `compat`, `setup`, `gc-switch`), `npm test` in `Backends` and in `GC/570`, and byte-for-byte unchanged fixture responses for backend modules. If a check fails because the runtime lacks something, do not work around it: report input, expected, actual (see AGENTS.md).

## What PASS means for the result validator (D)

1. The relevant checks above are green, or each unrun one is listed with the reason.
2. The diff stays inside the approved plan; nothing unrelated moved.
3. Other areas were checked for regressions (a hook change can break dedicated servers; a contract change can break GC tests).
4. Adversarial tests were written or run for the new behaviour (malformed input, missing data, repeated calls, concurrency where relevant).
5. Docs changed only where behaviour changed, and contain how-it-works and limits only.

## What you cannot automate

A real game session (does the game reach its menu, does a match start), a capture from the real Steam, and any visual judgement need a person with the game installed. Say exactly which action to perform, which log or folder to bring back, and mark the item "not verified" in your report.
