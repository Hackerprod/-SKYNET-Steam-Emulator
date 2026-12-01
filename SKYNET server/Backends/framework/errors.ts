// Error pattern that works without `class extends Error` (not supported by the runtime) and without instanceof:
// a plain object with kind "failure". Throw it with `throw failure(404, "unknown thing")`. The dispatcher answers
// a thrown failure with a JSON body {"error": message} and its status; any other thrown value ends in the host's
// HTTP 500 path.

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
