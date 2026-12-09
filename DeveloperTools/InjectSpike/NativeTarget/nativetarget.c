// plan-A17 S1 verification target: a plain native (non-.NET) console exe, so the
// "bootstrap" InjectSpike.Driver mode has a throwaway target that cannot itself race the
// bootstrap's own mscoree-hosted CLR4 the way a managed .NET exe (SpikeTarget64/32) would
// -- that race is exactly what plan-A17's G5b question is about, and is exercised on
// purpose against ClrHostExe/CoreExe (a scratch-only harness, not committed here), not by
// accident against this sanity target. With no arguments: spins for a few seconds on one
// thread, then exits cleanly (default, unchanged since S1).
//
// plan-A17 S4 verification additions (InjectSpike.Driver's "observer" mode): two opt-in
// argv flags so the harness can prove RunObserver's real classifier against a real,
// deliberately-broken run of this same throwaway exe -- never a real game.
//   --crash       exits at once with a real crashing NTSTATUS exit code (RunVerdict's own
//                 CrashCodes list), no actual access violation: deterministic and fast.
//   --hangwindow  creates one real top-level window, then spins forever WITHOUT a message
//                 loop (no GetMessage/DispatchMessage), so Windows itself marks it "not
//                 responding" (IsHungAppWindow) -- the real signal RunObserver's hung/
//                 not-responding classifier reads, not a simulated one. Runs until killed.
#include <windows.h>
#include <stdio.h>
#include <string.h>

static int RunHangWindow(void) {
    WNDCLASSW wc = { 0 };
    wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = GetModuleHandleW(NULL);
    wc.lpszClassName = L"InjectSpikeHangWindow";
    RegisterClassW(&wc);
    HWND h = CreateWindowExW(0, wc.lpszClassName, L"InjectSpike hang target", WS_OVERLAPPEDWINDOW,
        CW_USEDEFAULT, CW_USEDEFAULT, 200, 100, NULL, NULL, wc.hInstance, NULL);
    ShowWindow(h, SW_SHOWNORMAL);
    // Deliberately no GetMessage/PeekMessage/DispatchMessage loop: the window never answers
    // its queue, so the OS marks it hung (IsHungAppWindow) within its own ~5 s detection
    // window. Sleep, not a busy spin: the "idle CPU" sign RunVerdict's hung branch also reads.
    for (;;) Sleep(200);
}

int main(int argc, char** argv) {
    for (int i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--crash") == 0) ExitProcess(0xC0000005); // RunVerdict.CrashCodes
        if (strcmp(argv[i], "--hangwindow") == 0) return RunHangWindow();
    }
    DWORD start = GetTickCount();
    volatile long n = 0;
    while (GetTickCount() - start < 5000) {
        for (int k = 0; k < 1000; k++) n++;
        Sleep(10);
    }
    return 0;
}
