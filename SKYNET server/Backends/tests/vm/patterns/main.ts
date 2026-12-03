// Elision in array patterns (RT-67): `[, b]`, `[a, , c]` and a trailing hole in declarations, assignments and
// parameters. Nested rest patterns and several array-pattern declarators in one const are runtime gaps (roadmap G12).
import { eq, summarize } from "../lib/check";

function second([, b]: number[]): number {
    return b;
}

export async function run(): Promise<string> {
    const list = [10, 20, 30, 40];
    const [, b] = list;
    eq("leading hole", b, 20);

    const [a, , c] = list;
    eq("middle hole, first", a, 10);
    eq("middle hole, third", c, 30);

    const [first, , , last] = list;
    eq("two holes, first", first, 10);
    eq("two holes, last", last, 40);

    const [, , third] = list;
    eq("two leading holes", third, 30);

    const [head, ,] = list;
    eq("trailing holes", head, 10);

    const [, , , , beyond] = list;
    eq("hole past the end reads undefined", beyond, undefined);

    const [, ...rest] = list;
    eq("hole before a rest", rest, [20, 30, 40]);

    const [x, , ...tail] = list;
    eq("hole between a name and a rest, name", x, 10);
    eq("hole between a name and a rest, rest", tail, [30, 40]);

    const [, withDefault = 7] = [1];
    eq("hole then a default", withDefault, 7);

    eq("hole in a parameter pattern", second([5, 6, 7]), 6);

    const pairs: number[][] = [
        [1, 2],
        [3, 4]
    ];
    const seconds: number[] = [];
    for (const [, v] of pairs) {
        seconds.push(v);
    }
    eq("hole in a for-of pattern", seconds, [2, 4]);

    let p = 0;
    let q = 0;
    [, p, , q] = list;
    eq("hole in an assignment pattern, first", p, 20);
    eq("hole in an assignment pattern, second", q, 40);

    const entries = Array.from(new Map([["k", 1]]));
    const [[, value]] = entries;
    eq("hole in a nested pattern", value, 1);
    // Array patterns read in iteration order from a Set, a Map or a string of static type.
    const [setFirst, setSecond] = new Set([7, 8, 9]);
    eq("non-rest pattern from a Set", [setFirst, setSecond], [7, 8]);
    const [[mapKey, mapValue]] = new Map([["k", 5]]);
    eq("entry pattern from a Map", [mapKey, mapValue], ["k", 5]);
    const [cp0, cp1] = "\u{1F600}x";
    eq("pattern from a string reads code points", [cp0 === "\u{1F600}", cp1], [true, "x"]);
    let fromSetA = 0;
    let fromSetB = 0;
    [fromSetA, fromSetB] = new Set([1, 2]);
    eq("assignment pattern from a Set", [fromSetA, fromSetB], [1, 2]);
    const sixSet = new Set<number>([4, 5, 6]);
    eq("parameter pattern from a Set", firstTwo(sixSet), 9);
    return summarize();
}

function firstTwo([a, b]: Set<number>): number {
    return a + b;
}
