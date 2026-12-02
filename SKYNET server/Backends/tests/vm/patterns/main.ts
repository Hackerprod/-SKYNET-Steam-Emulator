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
    return summarize();
}
