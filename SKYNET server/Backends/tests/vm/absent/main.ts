// Absent versus null: a property, key or element that was never written reads undefined, an explicit null stays null.
// The modules test `== null` (true for both); these checks lock what each form gives so a runtime change shows up here.
import { json, store } from "../../../framework/backend";
import { check, eq, summarize } from "../lib/check";

class Holder {
    plain: string | null | undefined;
    count: number | undefined;
    withNull: string | null = null;
    label: string = "label";
}

interface Shape {
    a?: number;
    b: string | null;
}

function defaulted(v: number = 5): number {
    return v;
}

export async function run(): Promise<string> {
    // object literal
    const o: any = { zero: 0, empty: "", nothing: null };
    check("absent key === undefined", o.missing === undefined);
    check("absent key !== null", o.missing !== null);
    check("absent key == null", o.missing == null);
    check("absent key != null is false", !(o.missing != null));
    check("null key === null", o.nothing === null);
    check("null key !== undefined", o.nothing !== undefined);
    check("null key == null", o.nothing == null);
    check("0 is not nullish", o.zero != null && o.zero !== undefined && o.zero !== null);
    check('"" is not nullish', o.empty != null && o.empty !== undefined && o.empty !== null);
    eq("typeof absent key", typeof o.missing, "undefined");
    eq("typeof null key", typeof o.nothing, "object");
    check("in: absent key", !("missing" in o));
    check("in: null key", "nothing" in o);
    eq("?? on absent", o.missing ?? "dflt", "dflt");
    eq("?? on null", o.nothing ?? "dflt", "dflt");
    eq("?? keeps 0", o.zero ?? 9, 0);
    eq("concatenation of absent", "v=" + o.missing, "v=undefined");
    eq("template of null", `v=${o.nothing}`, "v=null");

    // JSON.stringify
    eq("stringify omits an absent member", JSON.stringify({ a: 1, b: o.missing }), '{"a":1}');
    eq("stringify keeps a null member", JSON.stringify({ a: 1, b: null }), '{"a":1,"b":null}');
    const mixed: any[] = [];
    mixed.push(1);
    mixed.push(o.missing);
    mixed.push(null);
    eq("stringify array: undefined and null are null", JSON.stringify(mixed), "[1,null,null]");

    // JSON.parse and the host parser
    const p: any = JSON.parse('{"a":null,"b":0,"c":"","d":[],"e":{}}');
    check("JSON.parse: null key", p.a === null);
    check("JSON.parse: absent key", p.x === undefined && p.x !== null && p.x == null);
    check("JSON.parse: nested absent key", p.e.y === undefined);
    check("JSON.parse: array out of range", p.d[3] === undefined);
    eq("JSON.stringify of a parsed document", JSON.stringify(p), '{"a":null,"b":0,"c":"","d":[],"e":{}}');
    const h: any = json.parse('{"a":null,"b":1}');
    check("json.parse: null key", h.a === null);
    check("json.parse: absent key", h.x === undefined && h.x == null);
    check("json.parse of invalid text is null", json.parse("{") === null);

    // store rows (host objects)
    store.put("absent", "row", { a: 1, nothing: null });
    const row: any = store.get("absent", "row");
    check("store row: null key", row.nothing === null);
    check("store row: absent key", row.x === undefined && row.x == null);
    check("store miss is null", store.get("absent", "none") === null);
    eq("json.keys of a store row", json.keys(row), ["a", "nothing"]);

    // class fields
    const c = new Holder();
    check("class field without initialiser is absent", c.plain === undefined && c.plain == null && c.plain !== null);
    check("class field initialised to null is null", c.withNull === null && c.withNull !== undefined);
    check("class number without initialiser", c.count === undefined && c.count == null);
    check("in: field without initialiser", !("plain" in c) && "label" in c);
    eq("stringify of an instance skips absent fields", JSON.stringify(c), '{"withNull":null,"label":"label"}');
    c.plain = "set";
    eq("class field after assignment", c.plain, "set");
    c.plain = null;
    check("class field assigned null is null", c.plain === null);

    // optional interface members
    const s: Shape = { b: null };
    check("optional member absent", s.a === undefined && s.a == null && s.a !== null);
    check("null member", s.b === null);
    const z: Shape = { a: 0, b: "x" };
    check("optional member 0 is not nullish", z.a !== undefined && z.a !== null && !(z.a == null));

    // maps, arrays, search results
    const m = new Map<string, number>();
    m.set("zero", 0);
    check("Map.get miss is undefined", m.get("nope") === undefined && m.get("nope") !== null && m.get("nope") == null);
    check("Map.get hit 0 is not nullish", m.get("zero") !== undefined && !(m.get("zero") == null));
    const arr = [1, 2, 3];
    check("array out of range is undefined", arr[99] === undefined && arr[99] !== null);
    check("array negative index is undefined", arr[-1] === undefined);
    check("find without match is undefined", arr.find((n) => n > 9) === undefined);
    const emptyList: number[] = [];
    check(
        "pop and shift of an empty array are undefined",
        emptyList.pop() === undefined && emptyList.shift() === undefined
    );
    check("in on an array: length yes, foo no", "length" in (arr as any) && !("foo" in (arr as any)));
    check("regex exec without match is null", /z/.exec("abc") === null);
    const group = /(a)(z)?/.exec("abc");
    check("regex group that did not take part is undefined", group != null && group[2] === undefined);

    // delete
    const d: any = { a: 1 };
    delete d.a;
    check("deleted key is absent", d.a === undefined && !("a" in d));

    // parameters
    eq("parameter default for an omitted argument", defaulted(), 5);
    eq("parameter default for an absent member", defaulted(o.missing), 5);
    check("a null argument keeps null", (defaulted(null as any) as any) === null);

    // optional chain
    check("optional chain on absent and null", o.missing?.x === undefined && o.nothing?.x === undefined);

    // numbers typed number | null holding 0
    const n0: number | null = 0;
    check("number | null holding 0", n0 !== null && n0 != null);
    return summarize();
}
