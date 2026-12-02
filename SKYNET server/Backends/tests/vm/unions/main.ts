// Expected types through unions (RT-59): an array literal, an object literal, a narrowed ternary, a constructor
// argument, a discriminated union and a tuple union all take the member of the union that fits, so the idiomatic form
// compiles without a typed local. The forms that must stay a compile error (an extra property, a lambda that returns
// the wrong type, a wrong element) cannot be written in a suite: the runtime's own tests lock them and the roadmap
// (G11) records the probe.
import { eq, summarize } from "../lib/check";

function count(list: number[] | null): number {
    return list == null ? 0 : list.length;
}

function sum(list: number[] | null | undefined): number {
    let total = 0;
    if (list != null) {
        for (let i = 0; i < list.length; i++) {
            total += list[i];
        }
    }
    return total;
}

function names(list: string[] | null): string {
    return list == null ? "none" : list.join(",");
}

interface Point {
    x: number;
    y: number;
}

function norm(p: Point | null): number {
    return p == null ? -1 : p.x + p.y;
}

function firstOrDefault(list: number[] | null): number[] {
    return list || [1, 2];
}

class Stack {
    items: number[];
    label: string | null;
    constructor(items: number[], label: string | null) {
        this.items = items;
        this.label = label;
    }
}

class Mapper {
    f: (n: number) => number;
    constructor(f: (n: number) => number) {
        this.f = f;
    }
}

class Holder {
    point: Point | null;
    constructor(point: Point | null) {
        this.point = point;
    }
}

interface Circle {
    kind: "circle";
    radius: number;
}

interface Square {
    kind: "square";
    side: number;
}

type Shape = Circle | Square;

function area(s: Shape): number {
    return s.kind === "circle" ? s.radius * 3 : s.side * s.side;
}

type Pair = [number, number] | [string];

function pairText(p: Pair): string {
    return p.length === 2 ? "n" + (p[0] + p[1]) : "s" + p[0];
}

export async function run(): Promise<string> {
    eq("array literal to number[] | null", count([9]), 1);
    eq("array literal of several elements", count([1, 2, 3]), 3);
    eq("empty array literal", count([]), 0);
    eq("null to number[] | null", count(null), 0);
    eq("array literal to number[] | null | undefined", sum([4, 5]), 9);
    eq("undefined to number[] | null | undefined", sum(undefined), 0);
    eq("string array literal", names(["a", "b"]), "a,b");
    eq("object literal to Point | null", norm({ x: 1, y: 2 }), 3);
    eq("null to Point | null", norm(null), -1);
    eq("|| with a literal array, null", firstOrDefault(null), [1, 2]);
    eq("|| with a literal array, set", firstOrDefault([9]), [9]);

    const flag = count([1]) > 0;
    const picked: number[] | null = flag ? [7, 8] : null;
    eq("narrowed ternary keeps the expected type", picked == null ? 0 : picked.length, 2);
    const other: Point | null = flag ? null : { x: 1, y: 1 };
    eq("ternary with null and an object literal", other == null, true);

    const stack = new Stack([1, 2], "s");
    eq("constructor takes an array literal", stack.items, [1, 2]);
    eq("constructor takes a string", stack.label, "s");
    const bare = new Stack([], null);
    eq("constructor takes null", bare.label == null, true);
    eq("constructor lambda", new Mapper((n: number) => n * 2).f(4), 8);
    eq("constructor takes an object literal for T | null", new Holder({ x: 3, y: 4 }).point?.y, 4);
    eq("constructor takes null for T | null", new Holder(null).point == null, true);

    eq("discriminated union, circle", area({ kind: "circle", radius: 2 }), 6);
    eq("discriminated union, square", area({ kind: "square", side: 3 }), 9);
    const shapes: Shape[] = [
        { kind: "circle", radius: 1 },
        { kind: "square", side: 2 }
    ];
    eq(
        "array of a discriminated union",
        shapes.map((s) => area(s)),
        [3, 4]
    );

    eq("tuple union, pair", pairText([1, 2]), "n3");
    eq("tuple union, single", pairText(["a"]), "sa");
    return summarize();
}
