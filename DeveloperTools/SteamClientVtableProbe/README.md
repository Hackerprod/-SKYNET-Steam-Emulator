# SteamClientVtableProbe

Ground truth for interface vtable layouts. Valve's real `steamclient64.dll` exposes one
`CAdapterSteam<Family><NNN>` class per interface version, and that class is exactly the vtable a game
calls. Reading it settles questions the headers cannot (slot counts, overload order, destructors).

Python 3 scripts. `scan_vtables.py` and `disasm_slots.py` need `pip install pefile capstone`.

## Get the DLL

From Valve's CDN: manifest `https://steamcdn-a.akamaihd.net/client/steam_cmd_win32`, package
`steamcmd_bins_win32.zip.<hash>`. It contains `steamclient64.dll` and `steamclient.dll`. The DLL is not
committed.

## Scripts

| Script | Use |
|--------|-----|
| `scan_vtables.py <steamclient64.dll> <CAdapterSteamXxxNNN ...>` | Finds the RTTI type descriptor of each class, walks its vtable and prints `slots=N`. Writes `<folder of the DLL>/../vt/out.json` (create that `vt` folder first). |
| `disasm_slots.py <steamclient64.dll> <Class> <slot ...>` | Disassembles the given slots of a class to see what a slot really does. It reads `steamcmd_bins/vt/out.json` relative to the current folder, so keep the DLL in a subfolder of `steamcmd_bins` and run it from the folder that contains `steamcmd_bins`. |

## Data

`steamclient64_slot_counts.txt`: `CAdapterSteam<Family><NNN> vtable_rva=<hex> slots=<N>` for every adapter
class of the build downloaded 2026-10-19.

## What it established (2026-10-19, issue #42)

- Overload pairs are reversed in the Windows vtable: `SetStat` float before int32, `SetProperty` Bool at
  slot 34. (`InterfaceLayoutGen` applies the same MSVC rule.)
- `ISteamHTMLSurface004` slot 0 is a scalar-deleting destructor.
- `ISteamGameServer` versions 011 to 015 have 44 slots.
- UGC `KeyValueTag` / `CreateQueryAllUGCRequest` order matches Proton's Windows vtables.

## Related

[`InterfaceLayoutGen`](../InterfaceLayoutGen/README.md) derives the specs embedded in `SKYNET.Hook` from the headers;
the slot counts here are the reference for them.

## x86 ABI ground truth (`x86/`)

Static reads of 32-bit Valve binaries and a managed Steamworks.NET assembly; nothing is loaded or run. Python 3 with
`pefile` and `capstone`; run each script as `python -I <script>` from `x86/`.

| Script | Output |
|--------|--------|
| `flat_wrappers.py` | Aborts if `known_answers.tsv` fails, then writes `flat_wrappers.tsv`: slot, stack size N, return class per `SteamAPI_ISteam<Family>_<Method>` wrapper. |
| `derive_n.py` | Derives N and return class of every spec row from `SKYNET.Hook/abi/abi_types.txt`; writes `flat_wrapper_abi.tsv`, `flat_wrapper_review.tsv` (every disagreement with a wrapper) and `abi_coverage.txt`. |
| `struct_dump.py` | Reads struct layouts by metadata only; writes `struct_layouts_x86.tsv`, `layout_audit_checklist.txt` and `SKYNET.Hook/abi/abi_types.txt`. |
| `callsite_evidence.py` | Checks `callsite_evidence.tsv` (calls of the DLL's own code through a vtable, e.g. `ISteamUtils::RunFrame`) against the DLL bytes; `derive_n.py` then marks those rows verified, and rows whose slot, name, parameters and derived ABI equal a verified row of another version of the same family (same N, same return class). |
| `gen_abi_verified.py` | Writes `SKYNET.Hook/abi/abi_verified.txt` (the slots a wrapper confirmed; the x86 hook embeds it). Run after `derive_n.py`. |
| `steamclient_hints.py` | Optional hint: `ret N` per `CAdapterSteam<Family><NNN>` slot of `steamclient.dll`, tail jumps reported as unknown. |

Inputs (read in place, read-only): `D:\TestGames\battlerite\Battlerite_Data\Plugins\steam_api.dll`,
`D:\TestGames\horsefarmsteam\HorseFarm_Data\Plugins\x86\steam_api.dll`, `D:\TestGames\swnet\Windows-x86\steam_api.dll`;
`D:\TestGames\horsefarmsteam\HorseFarm_Data\Managed\com.rlabrecque.steamworks.net.dll`; `D:\TestGames\steamcmd\steamclient.dll`.

Limits: N comes from a symbolic stack walk of each wrapper and only `clean` rows count; a wrapper never overwrites a derived
value (disagreements go to the review list); the SDK headers are not available, so methods with no flat wrapper and no call site
(for example `ISteamClient::RunFrame`) stay derived; `ISteamClient` wrappers have no versioned accessor, so `flat_wrappers.py` takes the version from `CLIENT_VERSION` (what each DLL's own `SteamAPI_Init` requests); wrapper float flags appear only where the wrapper uses x87 moves.
