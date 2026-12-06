# DeveloperTools

Tools for developing and validating SKYNET. None of them ships with the server or the launcher.

| Folder | Kind | Use it to |
|--------|------|-----------|
| [`SkynetHookCheck`](SkynetHookCheck/Program.cs) | .NET CLI | `selftest`: build every embedded interface spec offline (247 objects, 7374 slots). `slots`: compare the hits tables of a client run and a dedicated run with the baseline (every baseline slot hit again, overrides still active). `stall`: the log writer, stall detector and RemoteStorage write lane against a stalled log device and a blocked save write (also part of `selftest`; relative thresholds; a pass measures the hook's own cost and mechanics, not that a game freeze is fixed). `iat <steam_api64.dll>`: list the 14 imports the in-memory steamclient patches in a game's own `steam_api64.dll` (the selftest also attaches to a temporary copy of a system DLL, and skips that step when the machine has no suitable DLL; the two real `steam_api64.dll` checks take `--dota2 FILE` / `--farm FILE` or the env `SKYNET_CHECK_DOTA2_API` / `SKYNET_CHECK_FARM_API`, else the Steam library folders of the fixed drives, and are skipped when absent). The tracers `SkynetGc` and `SkynetIfaceHook` hook the REAL `steam_api64.dll` exports and are unrelated to the in-memory steamclient of `SKYNET.Hook`. |
| [`SkynetHookCheck.x86`](SkynetHookCheck.x86/README.md) | .NET CLI (x86) | The same offline `selftest` for the 32-bit hook `SKYNET.Hook.x86` (stubs, ABI ledger, IAT patcher, Valve's x86 `steam_api.dll` as the caller). |
| [`NetProbe32`](NetProbe32/Program.cs) | .NET exe (x86) | A 32-bit program that resolves and connects like a managed game; launched through the launcher with a relay host list it shows which hosts the x86 hook redirects to the relay. |
| [`SkynetGc`](SkynetGc/README.md) | .NET CLI | Record the real Dota GC flow, analyze it, decode GC bodies, drive the game window, trace calls of any Steam interface (`iface`). |
| [`SkynetMcp`](SkynetMcp/README.md) | MCP server | Expose the `SkynetGc` tools to AI agents over stdio. |
| [`CaptureRedact`](CaptureRedact/README.md) | Python | Redact a server capture session (tokens, tickets, ids, JWTs, emails) before sharing it; has a self-test. |
| [`DotaSchemaGen`](DotaSchemaGen/README.md) | .NET CLI | Regenerate the server's C# GC message contracts from the protobuf descriptors embedded in the installed game's `client.dll` / `server.dll`. |
| [`InterfaceLayoutGen`](InterfaceLayoutGen/README.md) | Python generator | Derive the vtable specs embedded in `SKYNET.Hook` (`SKYNET.Hook/specs/*.txt`) from Valve's real headers. |
| [`SteamClientVtableProbe`](SteamClientVtableProbe/README.md) | Python scripts | Read vtable layouts out of Valve's real `steamclient64.dll` (ground truth for the specs). |

## Which one for which question

- "What does the real GC send for this action?" -> `SkynetGc`.
- "Did a change break the hook's interface objects or lose an override?" -> `SkynetHookCheck selftest` and,
  after a client run of a few minutes and a dedicated run, `SkynetHookCheck slots`.
- "A new SDK version appeared / I need the layout of an interface" -> `InterfaceLayoutGen` (from
  headers), `SteamClientVtableProbe` (from the real client DLL).

## Conventions

- Source reference material (SDK headers, Proton's `lsteamclient`) lives under `.tmp/` in the repository
  root. That folder is git-ignored; each tool's README says what it expects there.
- Generated output (`SKYNET.Hook/specs/`) is committed. Do not edit it by hand: regenerate it with
  `InterfaceLayoutGen`.
- `bin/` and `obj/` are build output and ignored.
