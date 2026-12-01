import { fixture, fixtures, json, log, store } from "../../../framework/backend";
import { check, eq, summarize } from "../lib/check";

const BIG_MS: number = 1781918434515;

function echoNumber(n: number): number {
    return n;
}

function bigLiteral(): number {
    return 3000000000;
}

export async function run(): Promise<string> {
    // Storage through the fake host
    eq("store.get miss", store.get("accounts", "a1"), null);
    store.put("accounts", "a1", {
        uid: 1700000000123,
        name: "n",
        n: 5,
        f: 1.5,
        tags: ["x", "y"],
        nested: { ok: true }
    });
    const back = store.get("accounts", "a1");
    eq("store round trip", back, {
        uid: 1700000000123,
        name: "n",
        n: 5,
        f: 1.5,
        tags: ["x", "y"],
        nested: { ok: true }
    });
    check("store int compares === literal", back.n === 5);
    check("store int64 compares === literal", back.uid === 1700000000123);
    store.put("accounts", "a2", { n: 2 });
    store.put("accounts", "b1", { n: 3 });
    store.put("other", "a1", { n: 9 });
    eq(
        "store.list ids",
        store.list("accounts").map((row: any) => row.id),
        ["a1", "a2", "b1"]
    );
    eq(
        "store.list prefix",
        store.list("accounts", "a").map((row: any) => row.id),
        ["a1", "a2"]
    );
    eq("store.list limit", store.list("accounts", "", 2).length, 2);
    eq("store.list value", store.list("accounts", "a2")[0].value.n, 2);
    eq("store collections are separate", store.get("other", "a1").n, 9);
    eq("store.delete existing", store.delete("accounts", "a2"), true);
    eq("store.delete missing", store.delete("accounts", "a2"), false);
    eq("store.get after delete", store.get("accounts", "a2"), null);
    store.put("accounts", "a1", { replaced: true });
    eq("store.put replaces", store.get("accounts", "a1"), { replaced: true });

    // JSON helpers
    const mixed: any[] = [1, "a", null, true];
    const parsed = json.parse('{"a":{"b":[10,{"c":"deep"}]},"n":7,"f":2.5,"big":1700000000123,"s":"t"}');
    eq("json.get nested", json.get(parsed, "a.b.1.c"), "deep");
    eq("json.get missing", json.get(parsed, "a.x.y", "dflt"), "dflt");
    check("json integer is === literal", parsed.n === 7);
    check("json big integer === literal", parsed.big === 1700000000123);
    check(
        "json integer above 2^53 is exact",
        JSON.stringify(json.parse('{"a":9007199254740993}')) === '{"a":9007199254740993}'
    );
    check(
        "json large integer converts to BigInt exactly",
        BigInt(json.parse('{"a":9007199254740993}').a) === 9007199254740993n
    );
    const steamId = json.parse('{"id":76561198000000000}');
    check("json SteamID64 round trips exactly", JSON.stringify(steamId) === '{"id":76561198000000000}');
    check("json SteamID64 equals the BigInt value", BigInt(steamId.id) === 76561198000000000n);

    // Integer literals beyond 32 bits are accepted wherever a number is expected.
    const holder: { ms: number } = { ms: 1781918434515 };
    const byMs = new Map<number, string>();
    byMs.set(3000000000, "x");
    check("big integer literal as an argument", echoNumber(1781918434515) === 1781918434515);
    check("big integer literal as a return value", bigLiteral() === 3000000000);
    check("big integer literal in a typed const and an object member", BIG_MS === holder.ms);
    check("big integer literal as a Map key", byMs.get(3000000000) === "x");

    // A negative bigint literal is a real bigint.
    check("negative bigint literal", -5n === BigInt(-5) && -5n < 0n && typeof -5n === "bigint");
    check("negative bigint Map key", new Map<bigint, string>().set(-5n, "k").get(BigInt(-5)) === "k");
    eq("json fraction", parsed.f, 2.5);
    eq("json.keys", json.keys(parsed), ["a", "n", "f", "big", "s"]);
    eq("json.keys of non-object", json.keys("x"), []);
    check("json.isObject", json.isObject(parsed) && !json.isObject([1]) && !json.isObject(null));
    eq("json.asString", json.asString(5), "5");
    eq("json.asString null", json.asString(null, "z"), "z");
    eq("json.asNumber string", json.asNumber("12"), 12);
    eq("json.asNumber garbage", json.asNumber("zz", -1), -1);
    eq("json.stringify", JSON.stringify({ k: mixed }), '{"k":[1,"a",null,true]}');
    eq("json.parse of invalid text is null", json.parse("{broken"), null);
    eq("json.parse of an empty text is null", json.parse(""), null);
    eq("json.parse of text after the value is null", json.parse("1 2"), null);
    eq("json string concat via template", `${parsed.s}${parsed.n}`, "t7");

    // Fixtures
    eq("fixtures.exists", fixtures.exists("sample.json"), true);
    eq("fixtures.exists missing", fixtures.exists("missing.json"), false);
    eq("fixtures.json", fixtures.json("sample.json"), { name: "fixture", list: [1, 2, 3] });
    eq("fixtures.text", fixtures.text("sub/note.txt"), "plain text\n");
    eq("fixtures.bytes length", fixtures.bytes("sub/note.txt").length, 11);
    eq("fixture() parses json", fixture("sample.json").name, "fixture");
    eq("fixture() returns text", fixture("sub/note.txt"), "plain text\n");

    // Logging
    log.info("hello");
    log.warn("careful");
    log.error("bad");
    eq("log lines", beTestLogs(), ["info: hello", "warn: careful", "error: bad"]);

    return summarize();
}
