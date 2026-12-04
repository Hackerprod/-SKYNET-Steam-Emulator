// Methods read as values: through a typed receiver, an interface, `any` and an index, identity of two reads, a bare call
// (`this` is undefined), `?.()`, spread, destructuring, `in`, the own keys, `JSON.stringify`, the function name, a typed
// read on null, an own field that wins over the method, and a field that redeclares an inherited method. Every
// expectation is the result node gives.
import { eq, summarize } from "../lib/check";

interface Greeter {
    greet(): string;
}

class Person implements Greeter {
    label: string = "";
    count: number = 0;

    constructor(label: string) {
        this.label = label;
    }

    greet(): string {
        return "hi " + this.label;
    }

    add(a: number, b: number): number {
        this.count += a + b;
        return this.count;
    }
}

class Base {
    run(): string {
        return "base";
    }

    twice(): string {
        return this.run() + this.run();
    }
}

class Redeclared extends Base {
    run = (): string => "field";
}

class Forwarding extends Person {
    constructor(args: [string]) {
        super(...args);
    }
}

function errorOf(fn: () => unknown): string {
    try {
        fn();
        return "no error";
    } catch (e) {
        return e instanceof TypeError ? "TypeError" : "other";
    }
}

function readTyped(p: Person | null): unknown {
    return p!.greet;
}

function viaBase(b: Base): string {
    return b.run();
}

export async function run(): Promise<string> {
    const p = new Person("ann");

    const typed = p.greet;
    eq("typed read is a function", typeof typed, "function");
    eq(
        "bare call of a typed read has no this",
        errorOf(() => typed()),
        "TypeError"
    );

    const asGreeter: Greeter = p;
    const viaInterface = asGreeter.greet;
    eq("interface read is a function", typeof viaInterface, "function");
    eq(
        "bare call of an interface read has no this",
        errorOf(() => viaInterface()),
        "TypeError"
    );

    const anyP: any = p;
    const viaAny = anyP.greet;
    eq("any read is a function", typeof viaAny, "function");
    eq(
        "bare call of an any read has no this",
        errorOf(() => viaAny()),
        "TypeError"
    );

    const viaIndex = anyP["greet"];
    eq("index read is a function", typeof viaIndex, "function");
    eq(
        "bare call of an index read has no this",
        errorOf(() => viaIndex()),
        "TypeError"
    );

    eq("two reads are the same function", p.greet === p.greet, true);
    eq("reads through any and typed are the same function", anyP.greet === p.greet, true);
    eq("reads on two instances are the same function", new Person("bob").greet === p.greet, true);
    eq("name of the method read through any", anyP.greet.name, "greet");
    eq("a wrapper keeps this", (() => p.greet())(), "hi ann");

    eq("optional call runs on the receiver", p.greet?.(), "hi ann");
    eq("optional call through any runs on the receiver", anyP.greet?.(), "hi ann");
    eq("spread call runs on the receiver", p.add(...[1, 2]), 3);
    eq("spread call through any runs on the receiver", anyP.add(...[3, 4]), 10);

    const { greet } = p;
    eq("destructured method is a function", typeof greet, "function");
    eq(
        "bare call of a destructured method has no this",
        errorOf(() => greet()),
        "TypeError"
    );

    eq("in finds a method", "greet" in p, true);
    eq("in finds a field", "label" in p, true);
    eq("in does not find an unknown name", "nope" in p, false);

    eq("own keys leave out methods", Object.keys(p), ["label", "count"]);
    eq("JSON.stringify leaves out methods", JSON.stringify(p), '{"label":"ann","count":10}');
    eq("typeof of a method called on the instance", typeof p.greet(), "string");

    eq(
        "typed read on null throws a TypeError",
        errorOf(() => readTyped(null)),
        "TypeError"
    );
    eq("typed read on an instance", typeof readTyped(p), "function");

    const q = new Person("cy");
    (q as any).greet = () => "own";
    const own = (q as any).greet;
    eq("an own field wins on a read", own(), "own");
    eq("an own field wins on an optional call", (q as any).greet?.(), "own");
    eq("an own field wins on a spread call", (q as any).greet(...[]), "own");
    eq("the own field is a key", Object.keys(q).includes("greet"), true);
    eq("the other instance keeps its method", p.greet(), "hi ann");

    const r = new Redeclared();
    eq("a field redeclaring a method, direct", r.run(), "field");
    eq("a field redeclaring a method, through the base type", viaBase(r), "field");
    eq("a field redeclaring a method, called by the base method", r.twice(), "fieldfield");
    eq("the base instance keeps the method", viaBase(new Base()), "base");
    eq("super with a spread forwards the arguments", new Forwarding(["dee"]).greet(), "hi dee");
    return summarize();
}
