// Error pattern: `Failure` is a class that extends Error (a thrown Error subclass and `instanceof` across files work since
// RT-12; S-20 in TS-RUNTIME-ROADMAP.md). Throw it with `throw failure(404, "unknown thing")`. The dispatcher answers a
// thrown Failure with a JSON body {"error": message} and its status; any other thrown value ends in the host's HTTP 500
// path.

export class Failure extends Error {
    status: number;

    constructor(status: number, message: string) {
        super(message);
        this.status = status;
    }
}

export function failure(status: number, message: string): Failure {
    return new Failure(status, message);
}

export function isFailure(value: any): boolean {
    return value instanceof Failure;
}
