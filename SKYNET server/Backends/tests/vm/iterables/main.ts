// Iteration (RT-61, RT-52): spread, rest, Array.from and for..of over strings, Set, Map and generators, for..of over a
// generator runs lazily and closes it on break, return and throw, and the TypeError that a spread, a rest or for..of
// over null, undefined, a number, a boolean or an object throws in both modes; `in` over a primitive or nullish value
// throws a TypeError. Gaps that are not locked as a pass: a destructuring from a generator or an `any` source is read by
// index (undefined, RT-65 stage 2), and `push/splice/unshift(...iterable)` is a host error (RT-66).
import { check, eq, summarize } from "../lib/check";

function thrown(action: () => unknown): any {
    try {
        action();
    } catch (e: any) {
        return e;
    }
    return null;
}

function kind(action: () => unknown): string {
    const e = thrown(action);
    if (e == null) {
        return "none";
    }
    return e instanceof TypeError ? "TypeError" : "other";
}

function* count(n: number): Generator<number> {
    for (let i = 0; i < n; i++) {
        yield i;
    }
}

function* traced(log: string[], n: number): Generator<number> {
    try {
        for (let i = 0; i < n; i++) {
            log.push(`y${i}`);
            yield i;
        }
    } finally {
        log.push("close");
    }
}

function* endless(): Generator<number> {
    let i = 0;
    while (true) {
        yield i++;
    }
}

function sum(...values: number[]): number {
    let total = 0;
    for (let i = 0; i < values.length; i++) {
        total += values[i];
    }
    return total;
}

export async function run(): Promise<string> {
    eq("spread of a string", [..."abc"], ["a", "b", "c"]);
    eq("spread of a Set", [...new Set([3, 1, 3])], [3, 1]);
    eq(
        "spread of a Map",
        [
            ...new Map([
                [1, "a"],
                [2, "b"]
            ])
        ].length,
        2
    );
    eq("spread of a generator", [...count(3)], [0, 1, 2]);
    eq("Array.from of a generator", Array.from(count(4)), [0, 1, 2, 3]);
    eq("Array.from of a Set", Array.from(new Set([5, 6])), [5, 6]);
    eq("call spread of an array", sum(...[1, 2, 3]), 6);
    eq("call spread of a generator", sum(...count(4)), 6);
    const [head, ...tail] = [1, 2, 3];
    eq("rest of an array", tail, [2, 3]);
    eq("rest head", head, 1);
    const [first, ...fromSet] = new Set([7, 8, 9]);
    eq("rest of a Set", fromSet, [8, 9]);
    void first;
    const [...fromGen] = count(3);
    eq("rest of a generator", fromGen, [0, 1, 2]);
    eq("array spread of an array", [0, ...[1, 2], 3], [0, 1, 2, 3]);

    const n: any = null;
    const u: any = undefined;
    const num: any = 5;
    const flag: any = true;
    const obj: any = {};
    eq(
        "array spread of null",
        kind(() => [...n]),
        "TypeError"
    );
    eq(
        "array spread of undefined",
        kind(() => [...u]),
        "TypeError"
    );
    eq(
        "array spread of a number",
        kind(() => [...num]),
        "TypeError"
    );
    eq(
        "array spread of a boolean",
        kind(() => [...flag]),
        "TypeError"
    );
    eq(
        "array spread of an object",
        kind(() => [...obj]),
        "TypeError"
    );
    eq(
        "call spread of null",
        kind(() => Math.max(...n)),
        "TypeError"
    );
    eq(
        "call spread of undefined",
        kind(() => Math.max(...u)),
        "TypeError"
    );
    eq(
        "for..of over null",
        kind(() => {
            for (const x of n) {
                void x;
            }
        }),
        "TypeError"
    );
    eq(
        "for..of over undefined",
        kind(() => {
            for (const x of u) {
                void x;
            }
        }),
        "TypeError"
    );
    eq(
        "for..of over a number",
        kind(() => {
            for (const x of num) {
                void x;
            }
        }),
        "TypeError"
    );
    eq(
        "rest of null",
        kind(() => {
            const [...r] = n;
            void r;
        }),
        "TypeError"
    );
    eq(
        "rest of undefined",
        kind(() => {
            const [...r] = u;
            void r;
        }),
        "TypeError"
    );
    eq(
        "rest of an object",
        kind(() => {
            const [...r] = obj;
            void r;
        }),
        "TypeError"
    );
    const seen: number[] = [];
    for (const x of count(2)) {
        seen.push(x);
    }
    eq("for..of over a generator", seen, [0, 1]);

    const order: string[] = [];
    for (const x of traced(order, 2)) {
        order.push(`body${x}`);
    }
    eq("for..of pulls one value per iteration", order, ["y0", "body0", "y1", "body1", "close"]);

    const onBreak: string[] = [];
    for (const x of traced(onBreak, 5)) {
        if (x === 1) {
            break;
        }
    }
    eq("break closes the generator once", onBreak, ["y0", "y1", "close"]);

    const onReturn: string[] = [];
    const firstAbove = (limit: number): number => {
        for (const x of traced(onReturn, 5)) {
            if (x > limit) {
                return x;
            }
        }
        return -1;
    };
    eq("return from the loop", firstAbove(1), 2);
    eq("return closes the generator", onReturn, ["y0", "y1", "y2", "close"]);

    const onThrow: string[] = [];
    let bodyError = "";
    try {
        for (const x of traced(onThrow, 5)) {
            if (x === 1) {
                throw new Error("body");
            }
        }
    } catch (e: any) {
        bodyError = e.message;
    }
    eq("a throw in the body reaches the caller", bodyError, "body");
    eq("a throw in the body closes the generator", onThrow, ["y0", "y1", "close"]);

    const labelled: string[] = [];
    outer: for (let round = 0; round < 2; round++) {
        for (const x of traced(labelled, 3)) {
            if (x === 1) {
                continue outer;
            }
        }
    }
    eq("a labelled continue closes the inner generator", labelled, ["y0", "y1", "close", "y0", "y1", "close"]);

    let total = 0;
    for (const x of endless()) {
        if (x > 4) {
            break;
        }
        total += x;
    }
    eq("break ends an endless generator", total, 10);

    eq(
        "in on null",
        kind(() => "x" in n),
        "TypeError"
    );
    eq(
        "in on undefined",
        kind(() => "x" in u),
        "TypeError"
    );
    eq(
        "in on a number",
        kind(() => "x" in num),
        "TypeError"
    );
    eq(
        "in on a boolean",
        kind(() => "x" in flag),
        "TypeError"
    );
    eq(
        "in on a string",
        kind(() => "x" in ("str" as any)),
        "TypeError"
    );
    const present: any = { x: 1 };
    eq("in on an object, present", "x" in present, true);
    eq("in on an object, absent", "y" in present, false);

    let after = 0;
    try {
        after = [...n].length;
    } catch (_e) {
        after = 2;
    }
    eq("the catch block runs after a spread of null", after, 2);
    check("object spread of null is empty", JSON.stringify({ ...n }) === "{}");
    return summarize();
}
