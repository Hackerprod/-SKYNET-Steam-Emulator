// Time helpers on top of the only Date features the runtime has (ctor, getTime, toISOString).

export const time = {
    nowMs: (): number => new Date().getTime(),
    nowSec: (): number => Math.floor(new Date().getTime() / 1000),
    // yyyy-MM-ddTHH:mm:ss.fffZ
    iso: (ms: number): string => new Date(ms).toISOString(),
    isoNow: (): string => new Date().toISOString()
};
