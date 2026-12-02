// Derived classes without a constructor (RT-62): the arguments are forwarded to the base constructor, also when the base
// is in another file, through two levels, with the base field initialisers and with a default parameter. instanceof
// across files. Two forms are runtime limits and cannot be suites (a base with rest parameters needs an explicit
// constructor in the derived class; two same-named derived classes without a constructor in different modules are
// rejected when the modules are linked, RT-30b): the roadmap (G12) records the probes.
import { eq, summarize } from "../lib/check";
import { Counter, Shape } from "./base";
import { FastCounter, isSquare, makeSquare, Rounded, Square, Triangle } from "./derived";

class Local extends Shape {
    extra: string = "local";
}

export async function run(): Promise<string> {
    const sq = new Square("sq", 4);
    eq("cross-file derived without constructor forwards the first argument", sq.name, "sq");
    eq("cross-file derived without constructor forwards the second argument", sq.sides, 4);
    eq("base field initialiser", sq.tag, "shape");
    eq("derived field initialiser", sq.sideLength, 4);
    eq("base constructor body ran once", sq.log, ["base sq"]);
    eq("inherited method", sq.describe(), "sq:4");

    const rounded = new Rounded("round", 0);
    eq("two levels forward the arguments", rounded.name, "round");
    eq("two levels keep a zero argument", rounded.sides, 0);
    eq("two levels keep the field of the middle class", rounded.sideLength, 4);

    const local = new Local("loc", 9);
    eq("same-file derived forwards arguments", local.describe(), "loc:9");
    eq("same-file derived field initialiser", local.extra, "local");

    eq("default parameter of the base, no argument", new FastCounter().next(), 11);
    eq("default parameter of the base, given", new FastCounter(5).next(), 15);
    eq("base with the default", new Counter().next(), 11);

    const made = makeSquare();
    checkInstanceof(made, sq, rounded);
    eq("instanceof of a derived class in its own file", isSquare(made), true);
    eq("a base instance is not a Square", isSquare(new Shape("s", 1)), false);
    eq("explicit constructor and override unchanged", new Triangle().describe(), "triangle:3");
    eq("override of an explicit-constructor class", new Triangle().kind(), "triangle");
    eq("a derived class without override inherits kind", sq.kind(), "shape");
    return summarize();
}

function checkInstanceof(made: Shape, sq: Square, rounded: Rounded): void {
    eq("instanceof the derived class from another file", made instanceof Square, true);
    eq("instanceof the base class", made instanceof Shape, true);
    eq("a Rounded is a Square", rounded instanceof Square, true);
    eq("a Rounded is a Shape", rounded instanceof Shape, true);
    eq("a Square is not a Rounded", sq instanceof Rounded, false);
}
