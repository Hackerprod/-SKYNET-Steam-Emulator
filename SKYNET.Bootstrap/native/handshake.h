// Named-shared-memory handshake (plan-A17 S2 point 1 / S3, round 2 after verdict-B19 #2,
// re-verified race-free by construction in verdict-B20 C2).
//
// GameInjector (a later slice -- S3) always learns the target's pid before it ever
// triggers this bootstrap DLL (CreateProcessW's return for the hidden/delayed forms,
// WatchAndInject's poll result for the RealSteamCapture form), creates
// Local\SKYNET_HOOK_ARGS_<pid> and writes the four pipe-delimited handshake values into
// it, and only then performs the remote LoadLibraryW step that causes this DLL to run at
// all -- strictly before ResumeThread too, for the suspended form. Because the write and
// the trigger are both issued sequentially by GameInjector itself, there is no window
// where the bootstrap could run before the mapping exists; no retry/wait loop is needed
// here, and none is implemented.
//
// The ready event name below is the one HookEntryPoint.SignalReady (SKYNET.Hook\Entry\
// HookEntryPoint.cs) already opens via EventWaitHandle.TryOpenExisting -- unchanged from
// what the legacy launcher (HookInjector.cs/HiddenStart.cs) already creates today. This
// native bootstrap never touches that event itself; only the managed side (the real
// bridge in S2, a throwaway stand-in in S1) signals it, exactly as today.
#pragma once
#include <windows.h>

#define SKYNET_HOOK_ARGS_PREFIX  L"Local\\SKYNET_HOOK_ARGS_"
#define SKYNET_HOOK_READY_PREFIX L"Local\\SKYNET_HOOK_READY_"

// A few KB is enough for the four pipe-delimited values (server URL, recorder list,
// session, relay port); capped the same way DiagStatus.MaxBytes caps its own file --
// reject rather than read past the cap.
#define SKYNET_HOOK_ARGS_MAX_CHARS 4096

static void SkynetBuildArgsMappingName(DWORD pid, wchar_t* outBuf, size_t outBufChars) {
    wsprintfW(outBuf, L"%s%u", SKYNET_HOOK_ARGS_PREFIX, pid);
}

static void SkynetBuildReadyEventName(DWORD pid, wchar_t* outBuf, size_t outBufChars) {
    wsprintfW(outBuf, L"%s%u", SKYNET_HOOK_READY_PREFIX, pid);
}
