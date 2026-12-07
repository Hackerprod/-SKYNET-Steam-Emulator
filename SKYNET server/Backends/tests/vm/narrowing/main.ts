// Narrowing the way the modules rely on it: a `T | null` or `T | undefined` value tested for null, undefined or
// truthiness is its non-null type afterwards, for locals, parameters, `this.x` and `a.b.c` paths. The forms that must
// not compile (a write inside a loop, a closure after a write, shadowing, a narrowing that an assignment would have to
// re-establish) cannot be written as a suite: the runtime's own tests lock them.
import { check, summarize } from "../lib/check";

// A positive integer read from an `unknown` value with the typeof guard kept in the && chain (RT-133).
function positiveInt(doc: Record<string, unknown>): number | null {
    const v: unknown = doc["RoomLeader"];
    return typeof v === "number" && Math.floor(v) === v && v > 0 ? v : null;
}

// A conditional of undefined and an `unknown` read is `unknown`, and the typeof guard narrows it afterwards (RT-134).
function pick(o: Record<string, unknown>, key: string): unknown {
    return o[key];
}

function queueSeconds(body: Record<string, unknown> | null): number {
    const waited = body == null ? undefined : pick(body, "timeInQueue");
    return typeof waited === "number" && waited >= 0 && waited < 86400 ? Math.floor(waited) : 0;
}

// A string parameter shape: the value of a conditional read, tested and then used as a string.
function nameLength(body: Record<string, unknown> | null): number {
    const name = body == null ? undefined : pick(body, "name");
    if (typeof name !== "string" || name.length === 0) {
        return -1;
    }
    return name.length;
}

// A number shape: a whole season, 0 otherwise.
function seasonOf(body: Record<string, unknown> | null): number {
    const seasonValue = body == null ? undefined : pick(body, "season");
    const season: number = typeof seasonValue === "number" && Math.floor(seasonValue) === seasonValue ? seasonValue : 0;
    return season;
}

class Item {
    n: number = 1;
}

interface Inner {
    v: number | null;
}

interface Outer {
    inner: Inner | null;
}

interface Message {
    details?: { id: number } | null;
}

interface Handlers {
    open?(id: number): any;
    message?(id: number, text: string): any;
}

class Link {
    value: number = 1;
    next: Link | null = null;
}

// The memo of HttpRequest.text(): absent until read, null when the body cannot be decoded.
class Memo {
    private cache: string | null | undefined;
    reads: number = 0;

    read(value: string | null): string | null {
        if (this.cache !== undefined) {
            return this.cache;
        }
        this.reads++;
        this.cache = value;
        return value;
    }
}

class Holder {
    node: Item | null = null;
    maybe: Item | undefined;
    both: Item | null | undefined;
    name: string | null = null;

    isNotNull(): number {
        if (this.node !== null) {
            return this.node.n;
        }
        return -1;
    }

    isNull(): number {
        if (this.node === null) {
            return -1;
        }
        return this.node.n;
    }

    negated(): number {
        if (!this.node) {
            return -1;
        }
        return this.node.n;
    }

    truthy(): number {
        if (this.node) {
            return this.node.n;
        }
        return -1;
    }

    ternary(): number {
        return this.node ? this.node.n : -1;
    }

    and(): number {
        return this.node && this.node.n > 0 ? this.node.n : -1;
    }

    undefinedGuard(): number {
        if (this.maybe === undefined) {
            return -1;
        }
        return this.maybe.n;
    }

    loose(): number {
        if (this.both != null) {
            return this.both.n;
        }
        return -1;
    }

    both2(): number {
        if (this.both === null || this.both === undefined) {
            return -1;
        }
        return this.both.n;
    }

    throwing(): number {
        if (this.name == null) {
            throw "no name";
        }
        return this.name.length;
    }

    typeofGuard(): string {
        if (typeof this.name === "string") {
            return this.name;
        }
        return "";
    }
}

class Registry {
    handlers: Handlers;

    constructor(handlers: Handlers) {
        this.handlers = handlers;
    }

    async deliver(id: number, text: string): Promise<string> {
        if (this.handlers.message != null) {
            return String(await this.handlers.message(id, text));
        }
        return "none";
    }

    opened(id: number): any {
        return this.handlers.open == null ? null : this.handlers.open(id);
    }
}

// `!== undefined` removes only undefined and `!== null` only null from an explicit union (`!=` removes both).
function withoutUndefined(x: string | null | undefined): string | null {
    if (x !== undefined) {
        return x;
    }
    return null;
}

function withoutNull(x: string | null | undefined): string | undefined {
    if (x !== null) {
        return x;
    }
    return undefined;
}

function withoutBoth(x: string | null | undefined): string {
    if (x != null) {
        return x;
    }
    return "-";
}

function param(x: Inner | null): number {
    if (!x) {
        return 0;
    }
    return x.v === null ? -1 : x.v;
}

function path(o: Outer): number {
    if (o.inner !== null && o.inner.v !== null) {
        return o.inner.v + 1;
    }
    return 0;
}

function pathExit(o: Outer): number {
    if (o.inner === null || o.inner.v === null) {
        return 0;
    }
    return o.inner.v;
}

function typeofUnion(x: string | number): number {
    if (typeof x === "string") {
        return x.length;
    }
    return x;
}

function optionalParam(x?: Inner): number {
    if (x === undefined) {
        return -1;
    }
    return x.v === null ? 0 : x.v;
}

function mapGet(m: Map<string, Inner>, key: string): number {
    const x = m.get(key);
    if (x === undefined) {
        return -1;
    }
    return x.v === null ? 0 : x.v;
}

function mapGetNull(m: Map<string, Inner>, key: string): number {
    const x = m.get(key) ?? null;
    if (x === null) {
        return -1;
    }
    return x.v === null ? 0 : x.v;
}

function skip(xs: (Inner | null)[]): number {
    let sum = 0;
    for (const x of xs) {
        if (x === null) {
            continue;
        }
        sum += x.v === null ? 0 : x.v;
    }
    return sum;
}

function walk(first: Link): number {
    let sum = 0;
    let at: Link | null = first;
    while (at !== null) {
        sum += at.value;
        at = at.next;
    }
    return sum;
}

function capturedAfterExit(x: Item | null): number {
    if (x === null) {
        return 0;
    }
    const read = (): number => x.n;
    return read();
}

async function guarded(x: number): Promise<{ s: number } | null | undefined> {
    return x > 0 ? { s: x } : x < 0 ? undefined : null;
}

async function dispatch(x: number): Promise<number> {
    const early = await guarded(x);
    if (early != null) {
        return early.s;
    }
    return -1;
}

function details(m: Message): number {
    const d = m.details;
    if (d !== undefined && d !== null) {
        return d.id;
    }
    return 0;
}

export async function run(): Promise<string> {
    const memo = new Memo();
    check("memo: first read stores", memo.read("v") === "v" && memo.reads === 1);
    check("memo: second read is the memo", memo.read("other") === "v" && memo.reads === 1);
    const nullMemo = new Memo();
    check(
        "memo: null is a memoised answer",
        nullMemo.read(null) === null && nullMemo.read("late") === null && nullMemo.reads === 1
    );

    const h = new Holder();
    check(
        "this.x forms with the field empty",
        h.isNotNull() === -1 &&
            h.isNull() === -1 &&
            h.negated() === -1 &&
            h.truthy() === -1 &&
            h.ternary() === -1 &&
            h.and() === -1
    );
    check(
        "undefined, loose and combined guards with the fields empty",
        h.undefinedGuard() === -1 && h.loose() === -1 && h.both2() === -1 && h.typeofGuard() === ""
    );
    h.node = new Item();
    h.maybe = new Item();
    h.both = new Item();
    h.name = "abc";
    check(
        "this.x forms with the field set",
        h.isNotNull() === 1 &&
            h.isNull() === 1 &&
            h.negated() === 1 &&
            h.truthy() === 1 &&
            h.ternary() === 1 &&
            h.and() === 1
    );
    check(
        "undefined, loose and combined guards with the fields set",
        h.undefinedGuard() === 1 &&
            h.loose() === 1 &&
            h.both2() === 1 &&
            h.throwing() === 3 &&
            h.typeofGuard() === "abc"
    );

    const full = new Registry({
        open(id: number) {
            return id;
        },
        message(id: number, text: string) {
            return text + id;
        }
    });
    const empty = new Registry({});
    check(
        "optional method present is called after the test",
        (await full.deliver(7, "x")) === "x7" && full.opened(3) === 3
    );
    check("optional method absent is skipped", (await empty.deliver(7, "x")) === "none" && empty.opened(3) === null);

    check(
        "explicit union: !== undefined keeps null",
        withoutUndefined(undefined) === null && withoutUndefined(null) === null && withoutUndefined("a") === "a"
    );
    check(
        "explicit union: !== null keeps undefined",
        withoutNull(null) === undefined && withoutNull(undefined) === undefined && withoutNull("a") === "a"
    );
    check(
        "explicit union: != removes both",
        withoutBoth(null) === "-" && withoutBoth(undefined) === "-" && withoutBoth("a") === "a"
    );

    const inner: Inner = { v: 5 };
    const lookup = new Map<string, Inner>();
    lookup.set("a", inner);
    check("parameter by truthiness", param(null) === 0 && param(inner) === 5);
    check(
        "a.b.c path",
        path({ inner }) === 6 &&
            path({ inner: null }) === 0 &&
            pathExit({ inner }) === 5 &&
            pathExit({ inner: null }) === 0
    );
    check("typeof on a union", typeofUnion("abc") === 3 && typeofUnion(4) === 4);
    check("optional parameter", optionalParam(undefined) === -1 && optionalParam(inner) === 5);
    check(
        "Map.get miss and hit",
        mapGet(lookup, "a") === 5 &&
            mapGet(lookup, "z") === -1 &&
            mapGetNull(lookup, "a") === 5 &&
            mapGetNull(lookup, "z") === -1
    );
    check("continue in a loop", skip([inner, null, inner]) === 10);
    const second = new Link();
    second.value = 2;
    const first = new Link();
    first.next = second;
    check("list walk reassigning the loop variable", walk(first) === 3);
    check("closure after an early exit", capturedAfterExit(new Item()) === 1 && capturedAfterExit(null) === 0);
    check(
        "awaited guard result",
        (await dispatch(2)) === 2 && (await dispatch(-1)) === -1 && (await dispatch(0)) === -1
    );
    check(
        "optional sub-message",
        details({}) === 0 && details({ details: null }) === 0 && details({ details: { id: 7 } }) === 7
    );
    check(
        "typeof guard on unknown kept in an && chain",
        positiveInt({}) === null &&
            positiveInt({ RoomLeader: 3 }) === 3 &&
            positiveInt({ RoomLeader: 2.5 }) === null &&
            positiveInt({ RoomLeader: "x" }) === null &&
            positiveInt({ RoomLeader: -4 }) === null
    );
    check(
        "typeof guard on a conditional read of unknown (number)",
        queueSeconds(null) === 0 &&
            queueSeconds({}) === 0 &&
            queueSeconds({ timeInQueue: 12.7 }) === 12 &&
            queueSeconds({ timeInQueue: -1 }) === 0 &&
            queueSeconds({ timeInQueue: 86400 }) === 0 &&
            queueSeconds({ timeInQueue: "5" }) === 0
    );
    check(
        "typeof guard on a conditional read of unknown (string)",
        nameLength(null) === -1 &&
            nameLength({ name: "" }) === -1 &&
            nameLength({ name: 4 }) === -1 &&
            nameLength({ name: "abc" }) === 3
    );
    check(
        "typeof guard on a conditional read of unknown (season)",
        seasonOf(null) === 0 &&
            seasonOf({ season: 3 }) === 3 &&
            seasonOf({ season: 2.5 }) === 0 &&
            seasonOf({ season: "3" }) === 0
    );
    return summarize();
}
