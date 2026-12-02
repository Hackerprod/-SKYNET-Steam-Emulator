// Fresh literals in an object literal or an array literal widen (RT-60): an integer to int32, a string, a boolean, a
// bigint and a fraction to their base type, so a later assignment of another value of that type compiles. `as const`
// keeps the literals readonly. Caveat locked below: an integer property is int32, not number, so a value that is not an
// integer (a fraction, `Date.now()`, a quotient) needs `const o: { n: number } = { n: 0 }`; int32 wraps on overflow.
import { check, eq, summarize } from "../lib/check";

interface Counter {
    n: number;
}

export async function run(): Promise<string> {
    const box = { n: 0 };
    box.n = 4;
    eq("integer property assigned another integer", box.n, 4);
    box.n += 3;
    eq("integer property compound assignment", box.n, 7);
    box.n ||= 9;
    eq("integer property ||= keeps a truthy value", box.n, 7);
    box.n = 0;
    box.n ||= 5;
    eq("integer property ||= takes the fallback", box.n, 5);
    box.n++;
    eq("integer property increment", box.n, 6);
    box.n = box.n * 2 + 1;
    eq("integer arithmetic", box.n, 13);
    box.n = Math.floor(7 / 2) | 0;
    eq("integer from (a / b) | 0", box.n, 3);

    const text = { s: "a", ok: false, big: 1n, f: 1.5 };
    text.s = "b";
    text.ok = true;
    text.big = 2n;
    text.f = 2.5;
    eq("string property", text.s, "b");
    eq("boolean property", text.ok, true);
    eq("bigint property", text.big, 2n);
    eq("float property", text.f, 2.5);

    const list = [9];
    list[0] = 4;
    list.push(5);
    eq("array of integer literals", list, [4, 5]);

    const nested = { inner: { n: 1 }, tags: ["a"] };
    nested.inner.n = 8;
    nested.tags[0] = "z";
    eq("nested literal property", nested.inner.n, 8);
    eq("array property of strings", nested.tags[0], "z");

    const declared: Counter = { n: 0 };
    declared.n = 2.5;
    eq("declared number accepts a fraction", declared.n, 2.5);
    declared.n = Date.now() > 0 ? 1 : 0;
    declared.n /= 2;
    eq("declared number accepts a quotient", declared.n, 0.5);
    const parsed: Counter = { n: 0 };
    parsed.n = parseInt("42", 10);
    eq("declared number accepts parseInt", parsed.n, 42);

    const wrap = { n: 2147483647 };
    wrap.n = wrap.n + 1;
    eq("int32 property wraps on overflow", wrap.n, -2147483648);

    const fixed = { n: 1, s: "k" } as const;
    eq("as const keeps the value", fixed.n, 1);
    eq("as const string", fixed.s, "k");
    const frozen = [1, 2, 3] as const;
    eq("as const array", frozen.length, 3);

    const ctx: { n: number | null } = { n: null };
    ctx.n = 3;
    eq("contextual type is unchanged", ctx.n, 3);
    check("contextual null", ctx.n != null);
    return summarize();
}
