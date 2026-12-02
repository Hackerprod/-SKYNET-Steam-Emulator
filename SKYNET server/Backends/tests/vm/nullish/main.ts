// Null and undefined semantics (RT-55 stages 1 to 3, ThrowOnNullishMemberRead ON, which the host keeps): a write, a call,
// a delete or a member or element read through null or undefined throws a catchable TypeError with the JavaScript text.
// What still ends the call with an uncatchable host exception (spread and for..of over null) is not locked as a pass: it
// is listed in the roadmap (G10) and no module uses it.
import { check, eq, summarize } from "../lib/check";

function thrown(action: () => unknown): any {
    try {
        action();
    } catch (e: any) {
        return e;
    }
    return null;
}

// "TypeError: <message>" of what the action threw, "none" when it did not throw
function outcome(action: () => unknown): string {
    const e = thrown(action);
    if (e == null) {
        return "none";
    }
    return (e instanceof TypeError ? "TypeError: " : "other: ") + e.message;
}

class Holder {
    inner: Holder | null = null;
    label: string = "h";
    describe(): string {
        return this.label;
    }
}

export async function run(): Promise<string> {
    const n: any = null;
    const u: any = undefined;
    const o: any = {};
    const table: Record<string, Record<string, number>> = {};
    const key = "k";

    // writes
    eq(
        "write to a member of null",
        outcome(() => {
            n.x = 1;
        }),
        "TypeError: Cannot set properties of null (setting 'x')"
    );
    eq(
        "write to a member of undefined",
        outcome(() => {
            u.x = 1;
        }),
        "TypeError: Cannot set properties of undefined (setting 'x')"
    );
    eq(
        "write to an element of null",
        outcome(() => {
            n[key] = 1;
        }),
        "TypeError: Cannot set properties of null (setting 'k')"
    );
    eq(
        "write to an absent inner row (RT-42 / RT-55a)",
        outcome(() => {
            table["q"]["w"] = 1;
        }),
        "TypeError: Cannot set properties of undefined (setting 'w')"
    );
    eq("the failed write created no row", table["q"], undefined);
    eq(
        "write to a member of an absent member",
        outcome(() => {
            o.a.b = 1;
        }),
        "TypeError: Cannot set properties of undefined (setting 'b')"
    );
    eq(
        "compound assignment through an absent member",
        outcome(() => {
            o.a.b += 1;
        }),
        "TypeError: Cannot read properties of undefined (reading 'b')"
    );
    eq(
        "increment through an absent member",
        outcome(() => {
            o.a.b++;
        }),
        "TypeError: Cannot read properties of undefined (reading 'b')"
    );
    eq(
        "??= through an absent member",
        outcome(() => {
            o.a.b ??= 1;
        }),
        "TypeError: Cannot read properties of undefined (reading 'b')"
    );
    table[key] ??= {};
    table[key]["w"] = 1;
    eq("the row created first takes the write", table[key]["w"], 1);

    // calls and delete
    eq(
        "method call on null",
        outcome(() => {
            n.f();
        }),
        "TypeError: Cannot read properties of null (reading 'f')"
    );
    eq(
        "method call on an absent member",
        outcome(() => {
            o.a.f();
        }),
        "TypeError: Cannot read properties of undefined (reading 'f')"
    );
    eq(
        "call of an absent method",
        outcome(() => {
            o.f();
        }),
        "TypeError: f is not a function"
    );
    eq(
        "call of null",
        outcome(() => {
            n();
        }),
        "TypeError: null is not a function"
    );
    eq(
        "delete on null",
        outcome(() => {
            delete n.x;
        }),
        "TypeError: Cannot convert undefined or null to object"
    );
    eq(
        "delete on undefined",
        outcome(() => {
            delete u.x;
        }),
        "TypeError: Cannot convert undefined or null to object"
    );

    // reads
    eq(
        "member read of null",
        outcome(() => n.y),
        "TypeError: Cannot read properties of null (reading 'y')"
    );
    eq(
        "member read of undefined",
        outcome(() => u.y),
        "TypeError: Cannot read properties of undefined (reading 'y')"
    );
    eq(
        "element read of null",
        outcome(() => n[key]),
        "TypeError: Cannot read properties of null (reading 'k')"
    );
    eq(
        "read through an absent member",
        outcome(() => o.a.b),
        "TypeError: Cannot read properties of undefined (reading 'b')"
    );
    eq(
        "read through an absent row",
        outcome(() => table["none"]["r"]),
        "TypeError: Cannot read properties of undefined (reading 'r')"
    );
    eq(
        "destructuring a member of null",
        outcome(() => {
            const { a } = n;
            return a;
        }),
        "TypeError: Cannot read properties of null (reading 'a')"
    );
    eq(
        "destructuring an element of null",
        outcome(() => {
            const [a] = n;
            return a;
        }),
        "TypeError: Cannot read properties of null (reading '0')"
    );

    eq(
        "object rest of null",
        outcome(() => {
            const { ...rest } = n;
            return rest;
        }),
        "TypeError: Cannot destructure 'null' as it is null."
    );
    eq(
        "array rest of undefined",
        outcome(() => {
            const [...rest] = u;
            return rest;
        }).startsWith("TypeError: "),
        true
    );

    // typed receivers
    const holder = new Holder();
    const missing: Holder | null = holder.inner;
    eq(
        "typed method call on a null receiver",
        outcome(() => missing!.describe()),
        "TypeError: Cannot read properties of null (reading 'describe')"
    );
    eq(
        "typed field read on a null receiver",
        outcome(() => missing!.label),
        "TypeError: Cannot read properties of null (reading 'label')"
    );
    eq("typed call on a present receiver", holder.describe(), "h");

    // the error object
    const e = thrown(() => n.y);
    check("instanceof TypeError", e instanceof TypeError);
    check("instanceof Error", e instanceof Error);
    eq("name", e.name, "TypeError");
    eq("String(e)", String(e), "TypeError: Cannot read properties of null (reading 'y')");

    // what stays quiet: guarded forms
    eq("optional chain on null", n?.y, undefined);
    eq("optional chain through an absent member", o.a?.b, undefined);
    eq("optional call on an absent method", o.f?.(), undefined);
    eq("?? after an optional chain", o.a?.b ?? 7, 7);
    eq("object spread of null is empty", { ...n }, {});
    eq("read of a missing member of a present object", o.absent, undefined);
    eq("== null is true for both", n == null && u == null && o.absent == null, true);

    // a throw is catchable and the call goes on
    let after = 0;
    try {
        after = n.y == null ? 1 : 1;
    } catch (_e) {
        after = 2;
    }
    eq("the catch block runs", after, 2);
    return summarize();
}
