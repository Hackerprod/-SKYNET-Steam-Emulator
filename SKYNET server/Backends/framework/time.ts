// Time helpers over Date: Date.now, the constructor and toISOString.

export const time = {
    nowMs: (): number => Date.now(),
    nowSec: (): number => Math.floor(Date.now() / 1000),
    // yyyy-MM-ddTHH:mm:ss.fffZ
    iso: (ms: number): string => new Date(ms).toISOString(),
    isoNow: (): string => new Date().toISOString()
};
