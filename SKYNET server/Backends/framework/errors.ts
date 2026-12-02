// Error pattern: a plain object with kind "failure", kept by decision and not for lack of runtime support (the runtime
// has `class extends Error` and cross-module `instanceof` since RT-12; moving to `class Failure extends Error` is the
// open follow-up S-20 in TS-RUNTIME-ROADMAP.md). Throw it with `throw failure(404, "unknown thing")`. The dispatcher
// answers a thrown failure with a JSON body {"error": message} and its status; any other thrown value ends in the
// host's HTTP 500 path.

export interface Failure {
    kind: string;
    status: number;
    message: string;
}

export function failure(status: number, message: string): Failure {
    return { kind: "failure", status: status, message: message };
}

export function isFailure(value: any): boolean {
    return value != null && typeof value === "object" && value.kind === "failure";
}
