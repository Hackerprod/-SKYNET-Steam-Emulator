# SKYNET.Hook.x86

The 32-bit build of `SKYNET.Hook`: the same sources (`..\SKYNET.Hook`, compiled for x86 with `SKYNET_X86`), injected by the 64-bit launcher into a 32-bit game, which then gets the same in-memory `steamclient` as the x64 hook.

How the x86 side differs:

- **Interface objects.** Every vtable slot is a small native stub emitted at run time (`Core\Abi\X86Stub.cs`): MSVC thiscall (this in ECX, `ret N`), it switches the x87 control word to the CLR's `0x027F` for the managed call and restores the caller's before returning, and it calls one managed dispatcher. `N` and the return class of each slot come from the spec row and the type table `abi\abi_types.txt`; Valve's own flat-API wrappers, the DLL's own call sites and unchanged slots of a sibling interface version confirm the slots listed in `abi\abi_verified.txt`. The first call of any other slot logs `ABI-GUESS-CALLED`.
- **IAT patching** works on 4-byte slots (`Core\Abi\ShimImports32.cs`); the module watch also scans modules that were loaded before the hook.
- **Launch guards** (`SafetyDetours.cs`): `steam://` and `steam.exe` launches are refused; if a guard cannot be installed the process is killed before the game runs.

Launcher: the PE header of the game exe picks this build; it is shipped beside `SKYNET.Hook.dll` and shadow-copied with it (the shadow key covers both DLLs). A 32-bit game is never started without it, and never as a dedicated server or with the capture toggles on. Children of the game that are 32-bit are followed, x64 children are not.

Limits: client role only; no network tap, capture role or interface tracer on x86 yet.

Build: `dotnet build SKYNET.Hook.x86\SKYNET.Hook.x86.csproj -c Release`. Self-test: `DeveloperTools\SkynetHookCheck.x86`.
