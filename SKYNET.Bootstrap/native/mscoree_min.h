// Minimal, hand-written CLR hosting ABI (ICLRMetaHost / ICLRRuntimeInfo / ICLRRuntimeHost).
// The modern Windows SDK on the build machine does not ship mscoree.h/metahost.h, so this
// declares just the stable, publicly documented v4 hosting interfaces needed here, loaded
// dynamically from mscoree.dll (CLRCreateInstance) -- no .lib dependency.
//
// Ported unchanged from the inject-spike (plan-A17 S3): same GUIDs, same vtable shape.
#pragma once
#define INITGUID
#include <windows.h>
#include <unknwn.h>
#include <guiddef.h>

DEFINE_GUID(CLSID_CLRMetaHost, 0x9280188d, 0x0e8e, 0x4867, 0xb3, 0x0c, 0x7f, 0xa8, 0x38, 0x84, 0xe8, 0xde);
DEFINE_GUID(IID_ICLRMetaHost, 0xD332DB9E, 0xB9B3, 0x4125, 0x82, 0x07, 0xA1, 0x48, 0x84, 0xF5, 0x32, 0x16);
DEFINE_GUID(IID_ICLRRuntimeInfo, 0xBD39D1D2, 0xBA2F, 0x486a, 0x89, 0xB0, 0xB4, 0xB0, 0xCB, 0x46, 0x68, 0x91);
DEFINE_GUID(CLSID_CLRRuntimeHost, 0x90F1A06E, 0x7712, 0x4762, 0x86, 0xB5, 0x7A, 0x5E, 0xBA, 0x6B, 0xDB, 0x02);
DEFINE_GUID(IID_ICLRRuntimeHost, 0x90F1A06C, 0x7712, 0x4762, 0x86, 0xB5, 0x7A, 0x5E, 0xBA, 0x6B, 0xDB, 0x02);

typedef HRESULT (STDAPICALLTYPE *PFN_CLRCreateInstance)(REFCLSID clsid, REFIID riid, LPVOID *ppInterface);

#undef INTERFACE
#define INTERFACE ICLRRuntimeHost
DECLARE_INTERFACE_(ICLRRuntimeHost, IUnknown)
{
    STDMETHOD(QueryInterface)(THIS_ REFIID riid, void** ppv) PURE;
    STDMETHOD_(ULONG, AddRef)(THIS) PURE;
    STDMETHOD_(ULONG, Release)(THIS) PURE;

    STDMETHOD(Start)(THIS) PURE;
    STDMETHOD(Stop)(THIS) PURE;
    STDMETHOD(SetHostControl)(THIS_ IUnknown *pHostControl) PURE;
    STDMETHOD(GetCLRControl)(THIS_ IUnknown **pCLRControl) PURE;
    STDMETHOD(UnloadAppDomain)(THIS_ DWORD dwAppDomainId, BOOL fWaitUntilDone) PURE;
    STDMETHOD(ExecuteInAppDomain)(THIS_ DWORD dwAppDomainId, void* pCallback, void* cookie) PURE;
    STDMETHOD(GetCurrentAppDomainId)(THIS_ DWORD *pdwAppDomainId) PURE;
    STDMETHOD(ExecuteApplication)(THIS_ LPCWSTR pwzAppFullName, DWORD dwManifestPaths, LPCWSTR *ppwzManifestPaths,
        DWORD dwActivationData, LPCWSTR *ppwzActivationData, int *pReturnValue) PURE;
    STDMETHOD(ExecuteInDefaultAppDomain)(THIS_ LPCWSTR pwzAssemblyPath, LPCWSTR pwzTypeName,
        LPCWSTR pwzMethodName, LPCWSTR pwzArgument, DWORD *pReturnValue) PURE;
};
#undef INTERFACE

#undef INTERFACE
#define INTERFACE ICLRRuntimeInfo
DECLARE_INTERFACE_(ICLRRuntimeInfo, IUnknown)
{
    STDMETHOD(QueryInterface)(THIS_ REFIID riid, void** ppv) PURE;
    STDMETHOD_(ULONG, AddRef)(THIS) PURE;
    STDMETHOD_(ULONG, Release)(THIS) PURE;

    STDMETHOD(GetVersionString)(THIS_ LPWSTR pwzBuffer, DWORD *pcchBuffer) PURE;
    STDMETHOD(GetRuntimeDirectory)(THIS_ LPWSTR pwzBuffer, DWORD *pcchBuffer) PURE;
    STDMETHOD(IsLoaded)(THIS_ HANDLE hndProcess, BOOL *pbLoaded) PURE;
    STDMETHOD(LoadErrorString)(THIS_ UINT iResourceID, LPWSTR pwzBuffer, int *pcchBuffer, LONG iLocaleId) PURE;
    STDMETHOD(LoadLibraryA)(THIS_ LPCWSTR pwzDllName, HMODULE *phndModule) PURE;
    STDMETHOD(GetProcAddress)(THIS_ LPCSTR pszProcName, LPVOID *ppProc) PURE;
    STDMETHOD(GetInterface)(THIS_ REFCLSID rclsid, REFIID riid, LPVOID *ppUnk) PURE;
    STDMETHOD(IsLoadable)(THIS_ BOOL *pbLoadable) PURE;
    STDMETHOD(SetDefaultStartupFlags)(THIS_ DWORD dwStartupFlags, LPCWSTR pwzHostConfigFile) PURE;
    STDMETHOD(GetDefaultStartupFlags)(THIS_ DWORD *pdwStartupFlags, LPWSTR pwzHostConfigFile, DWORD *pcchHostConfigFile) PURE;
    STDMETHOD(BindAsLegacyV2Runtime)(THIS) PURE;
    STDMETHOD(IsStarted)(THIS_ BOOL *pbStarted, DWORD *pdwStartupFlags) PURE;
};
#undef INTERFACE

#undef INTERFACE
#define INTERFACE ICLRMetaHost
DECLARE_INTERFACE_(ICLRMetaHost, IUnknown)
{
    STDMETHOD(QueryInterface)(THIS_ REFIID riid, void** ppv) PURE;
    STDMETHOD_(ULONG, AddRef)(THIS) PURE;
    STDMETHOD_(ULONG, Release)(THIS) PURE;

    STDMETHOD(GetRuntime)(THIS_ LPCWSTR pwzVersion, REFIID riid, LPVOID *ppRuntime) PURE;
    STDMETHOD(GetVersionFromFile)(THIS_ LPCWSTR pwzFilePath, LPWSTR pwzBuffer, DWORD *pcchBuffer) PURE;
    STDMETHOD(EnumerateInstalledRuntimes)(THIS_ IUnknown **ppEnumerator) PURE;
    STDMETHOD(EnumerateLoadedRuntimes)(THIS_ HANDLE hndProcess, IUnknown **ppEnumerator) PURE;
    STDMETHOD(RequestRuntimeLoadedNotification)(THIS_ void* pCallbackFunction) PURE;
    STDMETHOD(QueryLegacyV2RuntimeBinding)(THIS_ REFIID riid, LPVOID *ppUnk) PURE;
    STDMETHOD(ExitProcess)(THIS_ INT32 iExitCode) PURE;
};
#undef INTERFACE
