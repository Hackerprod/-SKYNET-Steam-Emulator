// `||` and `&&` are typed as their operands (RT-53), `||=` and `&&=` work on numbers and strings, local overload
// signatures are declarations only (RT-57) and module folders whose names hold characters outside [A-Za-z0-9_]
// link separately (RT-47: sub-dir, sub_dir and sub/dir each export `handle`).
import { eq, summarize } from "../lib/check";
import { handle as handleDash } from "./sub-dir/lib";
import { handle as handleUnderscore } from "./sub_dir/lib";
import { handle as handleNested } from "./sub/dir/lib";
import { handle as handleDot } from "./sub.dir/lib";

function orNumber(a: number): number {
    return a || 5;
}

function andNumber(a: number): number {
    return a && 7;
}

function orString(s: string | null): string {
    return s || "none";
}

function andString(s: string): string {
    return s && s + "!";
}

function firstOrDefault(list: number[] | null): number[] {
    return list || [1, 2];
}

function ternaryShape(c: boolean): number {
    return (c && 1) || 2;
}

function localOverloads(): string {
    function show(x: number): string;
    function show(x: string): string;
    function show(x: any): string {
        return typeof x === "number" ? "n" + x : "s" + x;
    }
    return show(1) + show("a");
}

export async function run(): Promise<string> {
    const nine: number[] = [9];
    eq("number || fallback, falsy", orNumber(0), 5);
    eq("number || fallback, truthy", orNumber(3), 3);
    eq("number && value, falsy", andNumber(0), 0);
    eq("number && value, truthy", andNumber(3), 7);
    eq("string | null || fallback, null", orString(null), "none");
    eq("string | null || fallback, empty", orString(""), "none");
    eq("string | null || fallback, set", orString("x"), "x");
    eq("string && value, empty", andString(""), "");
    eq("string && value, set", andString("x"), "x!");
    eq("array | null || literal array", firstOrDefault(null), [1, 2]);
    eq("array | null || literal array, set", firstOrDefault(nine), [9]);

    const flag: boolean = orNumber(0) > 0 && andString("a").length > 0;
    eq("boolean from comparisons joined by &&", flag, true);

    let t = 1;
    t &&= 7;
    eq("&&= on a number", t, 7);
    let z = 0;
    z &&= 7;
    eq("&&= on zero", z, 0);
    let e = "";
    e ||= "x";
    eq("||= on a string", e, "x");
    let kept = "k";
    kept ||= "x";
    eq("||= keeps a truthy string", kept, "k");
    let count: number | null = null;
    count ||= 3;
    eq("||= on a nullable number", count, 3);

    eq("c && 1 || 2 is a number, c true", ternaryShape(true), 1);
    eq("c && 1 || 2 is a number, c false", ternaryShape(false), 2);

    const box: { n: number; s: string; list: number[] } = { n: 0, s: "", list: [0, 5] };
    box.n ||= 4;
    eq("||= on a member", box.n, 4);
    box.n &&= 9;
    eq("&&= on a member", box.n, 9);
    box.s ||= "m";
    eq("||= on a string member", box.s, "m");
    box.list[0] ||= 6;
    eq("||= on an element", box.list[0], 6);
    box.list[1] &&= 8;
    eq("&&= on an element", box.list[1], 8);
    const byKey: Record<string, number> = { a: 0, b: 2 };
    byKey["a"] ||= 3;
    byKey["b"] &&= 5;
    eq("||= and &&= on Record elements", byKey, { a: 3, b: 5 });

    eq("local overload signatures call the implementation", localOverloads(), "n1sa");

    eq("module folder with a dash", handleDash(), "dash");
    eq("module folder with an underscore", handleUnderscore(), "underscore");
    eq("module folder nested under another folder", handleNested(), "nested");
    eq("module folder with a dot", handleDot(), "dot");
    return summarize();
}
