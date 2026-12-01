// Module log lines, shown in the server's backend console.

export const log = {
    info: (message: string): void => beLog("info", message),
    warn: (message: string): void => beLog("warn", message),
    error: (message: string): void => beLog("error", message)
};
