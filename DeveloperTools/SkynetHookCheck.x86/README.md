# SkynetHookCheck (x86)

Offline self-test of `SKYNET.Hook.x86` (assembly name `SkynetHookCheck`, output in its own `bin`).

`SkynetHookCheck.exe selftest [--server URL]` builds all 247 interface objects with native stubs, then runs: the N ledger against `DeveloperTools\SteamClientVtableProbe\x86` (fails on any mismatch or any review row that is not name-only), the stack balance and return class of every slot called through its vtable, argument decoding and the x87 control word, the PE32 walker on the three x86 `steam_api.dll` copies, the attach on a copy of Valve's x86 `steam_api.dll` that is then initialised and called through its own flat wrappers, the stall detector's thread table, the launch guards and the module lister. Suites that need files absent from the PC are reported as skipped.

The last lines are `selftest x86: suites run=R skipped=S (...)` and `selftest: 247 interface objects, 7374 slots built, N problems`; `baseline\suites_x86.txt` holds the least `R` that is accepted. `bindmatrix --write FILE` regenerates `baseline\bindmatrix_x86.tsv`.

Skipped on x86: the suites that call through x64 `calli` helpers (port is slice 1c) and the capture role. The network layer runs: `relay` and `nettap` (the same checks as x64) and `netthunk-x86` (the stdcall stub). Run it with a temp folder on a scratch drive (`TEMP`).
