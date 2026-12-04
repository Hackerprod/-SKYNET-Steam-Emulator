// super.m() and super["m"]() in methods, arrows, constructors, and the order of parameter properties and field
// initialisers after super() (ES2020 order, the target the project compiles with). Every expectation is what node gives
// for the same source compiled to ES2020.
import { eq, summarize } from "../lib/check";

const order: string[] = [];

function mark(text: string): string {
    order.push(text);
    return text;
}

class A {
    base: string = mark("A.field");

    constructor(public id: number) {
        mark(`A.ctor id=${id}`);
    }

    greet(who: string): string {
        return `A:${who}`;
    }

    twice(n: number): number {
        return n * 2;
    }
}

class B extends A {
    own: string = mark("B.field");

    constructor(
        id: number,
        private extra: string
    ) {
        super(id + 1);
        mark(`B.ctor extra=${this.extra} own=${this.own} id=${this.id}`);
        mark(`B.ctor super.greet=${super.greet("ctor")}`);
    }

    greet(who: string): string {
        return `B>${super.greet(who)}`;
    }

    viaArrow(): string {
        const f = (): string => super.greet("arrow");
        return f();
    }

    viaIndex(): string {
        return super["greet"]("index");
    }

    twice(n: number): number {
        return super.twice(n) + 1;
    }
}

class C extends B {
    greet(who: string): string {
        return `C>${super.greet(who)}`;
    }

    twice(n: number): number {
        return super.twice(n) + 10;
    }
}

class Holder {
    tag: string = "h";

    tell(): string {
        return `holder:${this.tag}`;
    }
}

class Wrapped extends Holder {
    items: string[] = [];

    constructor() {
        super();
        this.items.push(super.tell());
    }

    tell(): string {
        return `wrapped:${super.tell()}`;
    }
}

export async function run(): Promise<string> {
    const b = new B(1, "x");
    eq("constructor chain, parameter properties and field initialisers order", order, [
        "A.field",
        "A.ctor id=2",
        "B.field",
        "B.ctor extra=x own=B.field id=2",
        "B.ctor super.greet=A:ctor"
    ]);
    eq("super.m() in a method", b.greet("w"), "B>A:w");
    eq("super.m() in an arrow", b.viaArrow(), "A:arrow");
    eq('super["m"]() in a method', b.viaIndex(), "A:index");
    eq("super.m() with a numeric result", b.twice(5), 11);

    const c = new C(5, "y");
    eq("super chain through two levels", c.greet("z"), "C>B>A:z");
    eq("super chain, numeric", c.twice(5), 21);
    eq("parameter property of the base reached through the chain", c.id, 6);
    eq("an instance typed with the base also runs the chain", (c as A).twice(1), 13);

    const w = new Wrapped();
    eq("super.m() in a constructor after super()", w.items, ["holder:h"]);
    eq("super.m() in an override", w.tell(), "wrapped:holder:h");
    return summarize();
}
