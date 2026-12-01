// Tiny assertion library for the VM test suites. A suite's `run()` returns summarize().
import { App } from "../../../framework/backend";

const lines: string[] = [];
let failures = 0;

export function check(name: string, ok: boolean, detail: string = ""): void {
    if (ok) {
        lines.push(`PASS ${name}`);
    } else {
        failures = failures + 1;
        lines.push(`FAIL ${name} ${detail}`);
    }
}

// Compares by text so Int32/Int64/Float64 host numbers and literals compare as the test author reads them.
export function eq(name: string, actual: unknown, expected: unknown): void {
    const a = JSON.stringify(actual);
    const e = JSON.stringify(expected);
    check(name, a === e, `expected ${e} got ${a}`);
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
    beTestSetRequest(method, "api.example.test", path, query, headers, beUtf8Encode(body));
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
