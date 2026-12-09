// plan-A17 S1 verification target: a plain native (non-.NET) console exe, so the
// "bootstrap" InjectSpike.Driver mode has a throwaway target that cannot itself race the
// bootstrap's own mscoree-hosted CLR4 the way a managed .NET exe (SpikeTarget64/32) would
// -- that race is exactly what plan-A17's G5b question is about, and is exercised on
// purpose against ClrHostExe/CoreExe (a scratch-only harness, not committed here), not by
// accident against this sanity target. Spins for a few seconds on one thread, then exits
// cleanly. Never shipped.
#include <windows.h>
#include <stdio.h>

int main(void) {
    DWORD start = GetTickCount();
    volatile long n = 0;
    while (GetTickCount() - start < 5000) {
        for (int k = 0; k < 1000; k++) n++;
        Sleep(10);
    }
    return 0;
}
