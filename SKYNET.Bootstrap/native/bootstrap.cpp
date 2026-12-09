// Native bootstrap DLL (plan-A17 S3). Loaded into a target process via a remote
// LoadLibraryW thread (GameInjector, a later slice). DllMain never starts the CLR
// (loader-lock constraint) -- it only spawns a local worker thread, which does
// everything else:
//   - reads the named-shared-memory handshake Local\SKYNET_HOOK_ARGS_<pid> (handshake.h),
//     written by GameInjector strictly before this DLL is triggered
//   - hosts CLR4 via mscoree (ICLRMetaHost/ICLRRuntimeInfo/ICLRRuntimeHost)
//   - calls a managed assembly's static int Entry(string) -- the real SKYNET.Hook.Bridge
//     (.x86) (plan-A17 S2), which calls the unchanged HookEntryPoint
//   - the managed side owns setting the named ready event (mirrors the real hook: "the
//     hook already signals ready before Main"); this native DLL never touches that event
//
// Ported from the inject-spike (D:\SkynetScratch\aether-client\inject-spike\native\
// bootstrap\bootstrap.cpp): same CLR4-hosting sequence, same DllMain shape. The only
// behavioural differences from the spike are (1) the handshake channel -- shared memory
// instead of a --spike-args= command-line marker, so a real game's argv is never touched
// -- and (2) the managed assembly path is resolved next to this DLL's own module (fixed
// file name), not via an environment variable, since production forms never get to set
// one for the target process (RealSteamCapture never creates it).
#include "mscoree_min.h"
#include "handshake.h"
#include <stdio.h>
#include <string.h>

// S2: the real bridge assembly's fixed name/type (plan-A17 S2 point 2). One managed
// assembly per bitness (SKYNET.Hook.Bridge.dll / SKYNET.Hook.Bridge.x86.dll, both built
// from the same BridgeEntry.cs -- see SKYNET.Hook.Bridge\), selected at compile time by
// the bitness this native project is building for (_WIN64 is the standard MSVC macro for
// that, already implicit in this project's two platform configurations). The type/method
// names are identical in both assemblies (same source file, same namespace in both).
#ifdef _WIN64
#define SKYNET_BOOTSTRAP_ENTRY_ASSEMBLY_NAME L"SKYNET.Hook.Bridge.dll"
#else
#define SKYNET_BOOTSTRAP_ENTRY_ASSEMBLY_NAME L"SKYNET.Hook.Bridge.x86.dll"
#endif
#define SKYNET_BOOTSTRAP_ENTRY_TYPE_NAME     L"SKYNET.Hook.Bridge.BridgeEntry"
#define SKYNET_BOOTSTRAP_ENTRY_METHOD_NAME   L"Entry"

// Diagnostics: always emitted via OutputDebugStringW (no filesystem assumption about an
// arbitrary third-party game's own folder). The test harness additionally sets
// SKYNET_BOOTSTRAP_LOG_DIR in the target's environment before CreateProcessW (inherited
// by the child); production injection never sets this, so no file is ever written beside
// a real game.
static void WLog(DWORD pid, const char* msg) {
    char line[768];
    sprintf(line, "[SKYNET.Bootstrap pid=%lu] %s\n", (unsigned long)pid, msg);
    OutputDebugStringA(line);

    wchar_t dir[MAX_PATH];
    DWORD n = GetEnvironmentVariableW(L"SKYNET_BOOTSTRAP_LOG_DIR", dir, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return;
    wchar_t path[MAX_PATH + 64];
    wsprintfW(path, L"%s\\%u.bootstrap.log", dir, pid);
    FILE* f = _wfopen(path, L"a");
    if (!f) return;
    SYSTEMTIME st; GetSystemTime(&st);
    fprintf(f, "[%02u:%02u:%02u.%03u] %s\n", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, msg);
    fclose(f);
}

// Reads the packed handshake string out of the named-shared-memory mapping GameInjector
// (or, in this slice's harness, the test driver) created and wrote strictly before
// triggering this DLL. Returns FALSE if the mapping does not exist at all (never expected
// in production given the write-before-trigger ordering; a defensive case for the harness
// only).
static BOOL ReadArgsFromSharedMemory(DWORD pid, wchar_t* outBuf, size_t outChars) {
    wchar_t name[128];
    SkynetBuildArgsMappingName(pid, name, 128);

    HANDLE hMap = OpenFileMappingW(FILE_MAP_READ, FALSE, name);
    if (!hMap) return FALSE;

    LPCVOID view = MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, 0);
    if (!view) { CloseHandle(hMap); return FALSE; }

    size_t maxChars = outChars - 1;
    if (maxChars > SKYNET_HOOK_ARGS_MAX_CHARS) maxChars = SKYNET_HOOK_ARGS_MAX_CHARS;
    wcsncpy(outBuf, (const wchar_t*)view, maxChars);
    outBuf[maxChars] = 0;

    UnmapViewOfFile(view);
    CloseHandle(hMap);
    return TRUE;
}

static DWORD WINAPI BootstrapWorker(LPVOID param) {
    HMODULE hSelf = (HMODULE)param;
    DWORD pid = GetCurrentProcessId();
    char line[320];
    sprintf(line, "worker thread started, bitness=%d, pid=%lu", (int)(sizeof(void*) * 8), (unsigned long)pid);
    WLog(pid, line);

    wchar_t packed[SKYNET_HOOK_ARGS_MAX_CHARS + 1] = {0};
    BOOL hasArgs = ReadArgsFromSharedMemory(pid, packed, SKYNET_HOOK_ARGS_MAX_CHARS + 1);
    if (hasArgs) {
        char narrow[SKYNET_HOOK_ARGS_MAX_CHARS + 1];
        WideCharToMultiByte(CP_UTF8, 0, packed, -1, narrow, sizeof(narrow), NULL, NULL);
        sprintf(line, "handshake read from Local\\SKYNET_HOOK_ARGS_%lu: %s", (unsigned long)pid, narrow);
        WLog(pid, line);
    } else {
        WLog(pid, "FATAL: Local\\SKYNET_HOOK_ARGS_<pid> mapping not found -- GameInjector must write it before triggering this DLL");
        return 1;
    }

    wchar_t selfPath[MAX_PATH] = {0};
    if (GetModuleFileNameW(hSelf, selfPath, MAX_PATH) == 0) {
        WLog(pid, "FATAL: GetModuleFileNameW(self) failed");
        return 1;
    }
    wchar_t* lastSlash = wcsrchr(selfPath, L'\\');
    if (!lastSlash) {
        WLog(pid, "FATAL: self path has no directory separator");
        return 1;
    }
    wchar_t assemblyPath[MAX_PATH] = {0};
    size_t dirLen = (size_t)(lastSlash - selfPath) + 1;
    wcsncpy(assemblyPath, selfPath, dirLen);
    assemblyPath[dirLen] = 0;
    wcscat(assemblyPath, SKYNET_BOOTSTRAP_ENTRY_ASSEMBLY_NAME);

    HMODULE hMscoree = LoadLibraryW(L"mscoree.dll");
    if (!hMscoree) {
        WLog(pid, "FATAL: LoadLibraryW(mscoree.dll) failed");
        return 1;
    }
    PFN_CLRCreateInstance pCLRCreateInstance = (PFN_CLRCreateInstance)GetProcAddress(hMscoree, "CLRCreateInstance");
    if (!pCLRCreateInstance) {
        WLog(pid, "FATAL: GetProcAddress(CLRCreateInstance) failed");
        return 1;
    }

    ICLRMetaHost* pMetaHost = NULL;
    HRESULT hr = pCLRCreateInstance(CLSID_CLRMetaHost, IID_ICLRMetaHost, (LPVOID*)&pMetaHost);
    if (FAILED(hr)) {
        sprintf(line, "FATAL: CLRCreateInstance(MetaHost) hr=0x%08lX", (unsigned long)hr);
        WLog(pid, line);
        return 1;
    }

    ICLRRuntimeInfo* pRuntimeInfo = NULL;
    hr = pMetaHost->GetRuntime(L"v4.0.30319", IID_ICLRRuntimeInfo, (LPVOID*)&pRuntimeInfo);
    if (FAILED(hr)) {
        sprintf(line, "FATAL: GetRuntime(v4.0.30319) hr=0x%08lX (CLR4 not available)", (unsigned long)hr);
        WLog(pid, line);
        return 1;
    }

    BOOL loadable = FALSE;
    pRuntimeInfo->IsLoadable(&loadable);
    sprintf(line, "CLR4 runtime info obtained, IsLoadable=%d", loadable);
    WLog(pid, line);

    ICLRRuntimeHost* pRuntimeHost = NULL;
    hr = pRuntimeInfo->GetInterface(CLSID_CLRRuntimeHost, IID_ICLRRuntimeHost, (LPVOID*)&pRuntimeHost);
    if (FAILED(hr)) {
        sprintf(line, "FATAL: GetInterface(ICLRRuntimeHost) hr=0x%08lX", (unsigned long)hr);
        WLog(pid, line);
        return 1;
    }

    hr = pRuntimeHost->Start();
    sprintf(line, "ICLRRuntimeHost::Start hr=0x%08lX", (unsigned long)hr);
    WLog(pid, line);
    if (FAILED(hr)) return 1;

    WLog(pid, "calling ExecuteInDefaultAppDomain(Entry) ...");
    DWORD retVal = 0xFFFFFFFF;
    hr = pRuntimeHost->ExecuteInDefaultAppDomain(assemblyPath, SKYNET_BOOTSTRAP_ENTRY_TYPE_NAME, SKYNET_BOOTSTRAP_ENTRY_METHOD_NAME, packed, &retVal);
    sprintf(line, "ExecuteInDefaultAppDomain returned hr=0x%08lX retVal=%lu", (unsigned long)hr, (unsigned long)retVal);
    WLog(pid, line);

    return SUCCEEDED(hr) ? 0 : 1;
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID reserved) {
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) {
        DWORD pid = GetCurrentProcessId();
        WLog(pid, "DllMain DLL_PROCESS_ATTACH (loader lock held) -- spawning local worker thread, not touching CLR here");
        HANDLE hThread = CreateThread(NULL, 0, BootstrapWorker, hModule, 0, NULL);
        if (hThread) CloseHandle(hThread);
    }
    return TRUE;
}
