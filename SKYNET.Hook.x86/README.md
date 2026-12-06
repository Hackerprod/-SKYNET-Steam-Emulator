# SKYNET.Hook.x86

The 32-bit build of `SKYNET.Hook`: the same sources (`..\SKYNET.Hook`, compiled for x86 with `SKYNET_X86`), injected by the 64-bit launcher into a 32-bit game, which then gets the same in-memory `steamclient` as the x64 hook.

How the x86 side differs:

- **Interface objects.** Every vtable slot is a small native stub emitted at run time (`Core\Abi\X86Stub.cs`): MSVC thiscall (this in ECX, `ret N`), it switches the x87 control word to the CLR's `0x027F` for the managed call and restores the caller's before returning, and it calls one managed dispatcher. `N` and the return class of each slot come from the spec row and the type table `abi\abi_types.txt`; Valve's own flat-API wrappers, the DLL's own call sites and unchanged slots of a sibling interface version confirm the slots listed in `abi\abi_verified.txt`. The first call of any other slot logs `ABI-GUESS-CALLED`.
- **IAT patching** works on 4-byte slots (`Core\Abi\ShimImports32.cs`); the module watch also scans modules that were loaded before the hook.
- **Launch guards** (`SafetyDetours.cs`): `steam://` and `steam.exe` launches are refused; if a guard cannot be installed the process is killed before the game runs.

Launcher: the PE header of the game exe picks this build; it is shipped beside `SKYNET.Hook.dll` and shadow-copied with it (the shadow key covers both DLLs). A 32-bit game is never started without it, and never as a dedicated server or with the capture toggles on. Children of the game that are 32-bit are followed, x64 children are not.

Network layer: the Winsock redirect to the server's relay (`connect`, `WSAConnect`, `ConnectEx`, `WSAConnectByName`, the `getaddrinfo` family that teaches which name an address belongs to) and the certificate-verdict hook are the x64 code with an x86 `NetThunk` (stdcall stub: arguments pushed again, `ret 4N`, x87 control word switched and restored, last error set last) and 32-bit struct offsets. Only hosts a backend module claims go to the relay, with the relay preamble naming the real upstream; everything else is untouched. A Mono game does not read the Windows store: the launcher writes the relay CA into `%APPDATA%\.mono\certs\Trust` as `skynet-relay-<launcher pid>-<thumbprint>.cer` for the length of the run (public certificate of the configured server only; logged) and deletes it when the game or the launcher ends (a file of a dead launcher, matched by pid and start time, is swept at the next launcher start). The certificate-verdict hook overrides a failing verdict only for a chain that ends in the relay CA reported by that server.

Limits: client role only; no capture role or interface tracer on x86 (the network tap code is ported and self-tested, the launcher still refuses the capture toggles for 32-bit games).

Build: `dotnet build SKYNET.Hook.x86\SKYNET.Hook.x86.csproj -c Release`. Self-test: `DeveloperTools\SkynetHookCheck.x86`.
