// Tiny assertion library for the VM test suites. A suite's `run()` returns summarize().
import { App } from "../../../framework/backend";

const lines: string[] = [];

export function check(name: string, ok: boolean, detail: string = ""): void {
    if (ok) {
        lines.push(`PASS ${name}`);
    } else {
        lines.push(`FAIL ${name} ${detail}`);
    }
}

// Scalars compare with ===, which holds across the Int32, Int64 and Float64 carriers of a number; arrays and objects
// have no structural ===, so they compare by their JSON text.
export function eq(name: string, actual: unknown, expected: unknown): void {
    const ok =
        typeof actual === "object" && actual !== null
            ? JSON.stringify(actual) === JSON.stringify(expected)
            : actual === expected;
    check(name, ok, `expected ${JSON.stringify(expected)} got ${JSON.stringify(actual)}`);
}

// A value the test expects to exist (the framework helpers give null for invalid input).
export function must<T>(value: T | null): T {
    if (value == null) {
        throw `unexpected null after ${lines.length} checks: ${lines[lines.length - 1]}`;
    }
    return value;
}

export function summarize(): string {
    return lines.join("\n");
}

export interface Decision {
    kind: string;
    status: number;
    headers: string[][];
    body: Uint8Array | null;
}

// Sends one request through the app and returns the host decision.
export async function call(
    app: App,
    method: string,
    path: string,
    query: string = "",
    headers: string[][] = [],
    body: string = ""
): Promise<Decision> {
    beTestSetRequest(method, "api.example.test", path, query, headers, new TextEncoder().encode(body));
    await app.dispatch();
    return beTestDecision();
}

export function bodyText(d: Decision): string {
    return d.body == null ? "" : must(beUtf8Decode(d.body));
}

export function headerOf(d: Decision, name: string): string | null {
    const wanted = name.toLowerCase();
    for (const pair of d.headers) {
        if (pair[0].toLowerCase() === wanted) {
            return pair[1];
        }
    }
    return null;
}
