// Language forms the modules may use now that the runtime has them: destructuring defaults (RT-39), defaulted parameters
// given undefined (RT-40), regular expression literals that start with '=' or hold a quote (RT-19, RT-41), nested Record
// writes (RT-42), ??=, Record keys that are Object.prototype names, and Object.keys/values/entries/assign (RT-13).
// A write to an absent inner Record row is a silent no-op (RT-55, open); the row is created first, and the no-op is
// documented here rather than locked as a pass.
import { json, store } from "../../../framework/backend";
import { eq, summarize } from "../lib/check";

function withDefault(value: number = 5): number {
    return value;
}

export async function run(): Promise<string> {
    // destructuring defaults apply to undefined only, not null
    const source: any = { a: null };
    const { a = 5, b = 6 } = source;
    eq("destructuring default is skipped for null", a, null);
    eq("destructuring default applies to an absent member", b, 6);
    const { c = 1 } = { c: undefined as number | undefined };
    eq("destructuring default applies to undefined", c, 1);
    eq("defaulted parameter, omitted", withDefault(), 5);
    eq("defaulted parameter, undefined", withDefault(undefined), 5);
    eq("defaulted parameter, given", withDefault(3), 3);

    // regular expression literals
    eq("replace /=+$/", "abc==".replace(/=+$/, ""), "abc");
    eq("replace /=$/", "abc=".replace(/=$/, ""), "abc");
    eq("split /=/", "a=b=c".split(/=/), ["a", "b", "c"]);
    const quoted = '{"uid":123}';
    eq("regex with a double quote", quoted.replace(/"/g, "Q"), "{QuidQ:123}");
    eq("regex with a quote and a colon", quoted.replace(/uid":/g, "X"), '{"X123}');
    eq("regex with quotes and a digit class", quoted.replace(/"uid":\d+/g, "X"), "{X}");

    // nested Record write
    const nested: Record<string, Record<string, number>> = { a: { b: 1 } };
    nested["a"]["z"] = 9;
    eq("nested Record write to an existing row", nested["a"]["z"], 9);
    const key = "k";
    nested[key] ??= {};
    nested[key]["z"] = 1;
    eq("??= creates the row first", nested[key]["z"], 1);
    const row = nested["r"] ?? (nested["r"] = {});
    row["y"] = 2;
    eq("row created through ??", nested["r"]["y"], 2);
    eq("whole table", nested, { a: { b: 1, z: 9 }, k: { z: 1 }, r: { y: 2 } });

    // ??=
    let maybe: number | null = null;
    maybe ??= 4;
    eq("??= on null", maybe, 4);
    maybe ??= 8;
    eq("??= keeps a present value", maybe, 4);

    // keys that are Object.prototype names are ordinary keys
    const names: Record<string, number> = { constructor: 1, toString: 2 };
    eq("Record key 'constructor'", names["constructor"], 1);
    eq("Record key 'toString'", names["toString"], 2);

    // Object.* on plain objects, parsed JSON and host-returned rows
    const plain = { p: 1, q: "s" };
    eq("Object.keys", Object.keys(plain), ["p", "q"]);
    eq("Object.values", Object.values(plain), [1, "s"]);
    eq("Object.entries", Object.entries(plain), [
        ["p", 1],
        ["q", "s"]
    ]);
    eq("Object.assign", Object.assign({}, plain, { r: 3 }), { p: 1, q: "s", r: 3 });
    eq("Object.keys of parsed JSON", Object.keys(JSON.parse('{"a":1,"b":[1,2]}')), ["a", "b"]);
    store.put("lang", "row", { a: 1, nested: { x: 1 }, nothing: null });
    const stored: any = store.get("lang", "row");
    eq("Object.keys of a store row", Object.keys(stored), ["a", "nested", "nothing"]);
    eq("Object.keys of a nested store value", Object.keys(stored.nested), ["x"]);
    eq("Object.entries of a store row", Object.entries(stored), [
        ["a", 1],
        ["nested", { x: 1 }],
        ["nothing", null]
    ]);
    eq("Object.assign of a store row", Object.assign({}, stored), { a: 1, nested: { x: 1 }, nothing: null });
    eq("json.keys of a store row", json.keys(stored), ["a", "nested", "nothing"]);
    eq("json.keys of a non-object", json.keys("x"), []);
    return summarize();
}
