// Locks the decoding of the query (URLSearchParams semantics) and of path segments (decodeURIComponent) in the framework.
import { backend, fallthrough, json, res } from "../../../framework/backend";
import { bodyText, call, eq, summarize } from "../lib/check";
import { wsOpen } from "../lib/ws";

const BAD = String.fromCharCode(0xfffd);
const MALFORMED = '{"error":"malformed percent-encoding in the path"}';

const app = backend();
app.get("/q/:name", (req) => res.json({ v: req.queryParam(req.param("name")) }));
app.get("/q0", (req) => res.json({ v: req.queryParam("") }));
app.get("/p/:a", (req) => res.json({ a: req.param("a") }));
app.get("/files/*rest", (req) => res.json({ rest: req.param("rest") }));
app.ws("/room/:name", { open: (c) => c.send(c.req.param("name")) });

const guarded = backend();
guarded.use((req) =>
    req.header("x-guard") != null ? res.text("guard answered") : req.header("x-pass") != null ? fallthrough() : null
);
guarded.get("/p/:a", (req) => res.json({ a: req.param("a") }));

// Value of the query parameter `name` in `query`; null when absent.
async function q(query: string, name: string): Promise<string | null> {
    const d = await call(app, "GET", "/q/" + encodeURIComponent(name), query);
    return json.parse(bodyText(d)).v;
}

async function p(path: string): Promise<string> {
    const d = await call(app, "GET", path);
    return d.kind === "respond" ? d.status + " " + bodyText(d) : d.kind;
}

export async function run(): Promise<string> {
    // Query: order, repeats, empty parts
    eq("two parameters", [await q("a=1&b=2", "a"), await q("a=1&b=2", "b")], ["1", "2"]);
    eq("a repeated name answers the first value", await q("a=1&a=2&a=3", "a"), "1");
    eq("empty value", await q("a=&b", "a"), "");
    eq("name without = has an empty value", await q("a&b=1", "a"), "");
    eq("empty name", (await call(app, "GET", "/q0", "=x")).kind, "respond");
    eq("empty name value", json.parse(bodyText(await call(app, "GET", "/q0", "=x"))).v, "x");
    eq("empty segments are skipped", await q("&&a=1&&", "a"), "1");
    eq("the first = splits", await q("a=b=c", "a"), "b=c");
    eq("missing name", await q("a=1", "zz"), null);
    eq("empty query", await q("", "a"), null);
    eq("names are case-sensitive", [await q("A=1", "a"), await q("A=1", "A")], [null, "1"]);
    eq("; is not a separator", [await q("a=1;b=2", "a"), await q("a=1;b=2", "b")], ["1;b=2", null]);
    eq("# is data", await q("a=1#frag", "a"), "1#frag");

    // Query: decoding
    eq("+ is a space in a value", await q("a=x+y", "a"), "x y");
    eq("%2B is a plus", await q("a=x%2By", "a"), "x+y");
    eq("%20 is a space", await q("a=x%20y", "a"), "x y");
    eq(
        "hex digits of either case",
        [await q("a=%C3%A9", "a"), await q("a=%c3%a9", "a")],
        [String.fromCharCode(233), String.fromCharCode(233)]
    );
    eq("encoded name", await q("a%20b=c", "a b"), "c");
    eq("+ in a name is a space", await q("a+b=c", "a b"), "c");
    eq("four-byte sequence", await q("a=%F0%9F%98%80", "a"), String.fromCharCode(0xd83d, 0xde00));
    eq("raw non-ASCII text", await q("a=" + String.fromCharCode(233), "a"), String.fromCharCode(233));
    eq(
        "% without two hex digits stays literal",
        [await q("a=%", "a"), await q("a=%4", "a"), await q("a=%zz", "a"), await q("a=%41%", "a")],
        ["%", "%4", "%zz", "A%"]
    );
    eq("%25 is a percent sign", await q("a=%2541", "a"), "%41");
    // Bytes that are not UTF-8 never throw: each bad byte is U+FFFD (the old code kept the whole text undecoded)
    eq("lone byte FF", await q("a=%FF", "a"), BAD);
    eq("bad continuation", await q("a=%C3%28", "a"), BAD + "(");
    eq("overlong slash", await q("a=%C0%AF", "a"), BAD + BAD);
    eq("encoded surrogate", await q("a=%ED%A0%80", "a"), BAD + BAD + BAD);
    eq("truncated sequence", await q("a=%E2%82", "a"), BAD);
    eq("a lone surrogate in the raw text", await q("a=" + String.fromCharCode(0xd800), "a"), BAD);
    // A leading ? is dropped once (the old code kept it in the name)
    eq("one leading ? is dropped", await q("?a=1", "a"), "1");
    eq("a second ? belongs to the name", await q("??a=1", "?a"), "1");

    // Query: size
    const longValue = "x".repeat(100000);
    eq("100000-character value", (await q("a=" + longValue, "a")) === longValue, true);
    const encodedLong = "%41".repeat(30000);
    eq("30000 escapes", (await q("a=" + encodedLong, "a")) === "A".repeat(30000), true);
    const parts: string[] = [];
    for (let i = 0; i < 5000; i++) {
        parts.push("k" + i + "=v" + i);
    }
    eq("5000 parameters, the last one", await q(parts.join("&"), "k4999"), "v4999");

    // Real request seen by a module (captured sign-in query)
    const login =
        "steamid=76561197960275660&steamname=LarvaMAN&appid=1049880&language=en&ticket=14000000b032fc0c01000000cc26000001001001556b0f6b&action=portallogin";
    eq(
        "captured query",
        [await q(login, "steamid"), await q(login, "action"), await q(login, "ticket")],
        ["76561197960275660", "portallogin", "14000000b032fc0c01000000cc26000001001001556b0f6b"]
    );
    eq("req.query is the raw text", json.parse(bodyText(await call(app, "GET", "/q/a", "a=%zz&b=+"))).v, "%zz");

    // Path segments
    eq("path %20", await p("/p/a%20b"), '200 {"a":"a b"}');
    eq("path keeps +", await p("/p/a+b"), '200 {"a":"a+b"}');
    eq("path multibyte", await p("/p/%C3%A9"), '200 {"a":"' + String.fromCharCode(233) + '"}');
    eq("%2F stays inside one segment", await p("/p/a%2Fb"), '200 {"a":"a/b"}');
    eq("%252F decodes once", await p("/p/%252F"), '200 {"a":"%2F"}');
    eq(
        "wildcard decodes each segment",
        await p("/files/a/b%2Fc/%E4%BD%A0"),
        '200 {"rest":"a/b/c/' + String.fromCharCode(0x4f60) + '"}'
    );
    eq("%25 at the end", await p("/p/a%25"), '200 {"a":"a%"}');
    eq("path hex digits in lower case", await p("/p/%c3%a9"), '200 {"a":"' + String.fromCharCode(233) + '"}');
    eq("path %00 decodes to a NUL character", json.parse(bodyText(await call(app, "GET", "/p/a%00b"))).a.length, 3);
    eq(
        "a long path decodes",
        json.parse(bodyText(await call(app, "GET", "/p/" + "%41".repeat(20000)))).a.length,
        20000
    );
    // Malformed escapes in the path answer 400 (the old code matched them with the text left literal)
    for (const bad of [
        "/p/%",
        "/p/%zz",
        "/p/a%20b%zz",
        "/p/a%2",
        "/p/%FF",
        "/p/%C3%28",
        "/p/%C0%AF",
        "/p/%ED%A0%80",
        "/p/%u0041",
        "/files/a/%zz/b"
    ]) {
        eq("400 for " + bad, await p(bad), "400 " + MALFORMED);
    }
    eq(
        "a guard that answers wins over the path check",
        (await call(guarded, "GET", "/p/%zz", "", [["X-Guard", "1"]])).status,
        200
    );
    eq(
        "a guard that forwards wins over the path check",
        (await call(guarded, "GET", "/p/%zz", "", [["X-Pass", "1"]])).kind,
        "fallthrough"
    );
    eq("without a guard answer the path check applies", (await call(guarded, "GET", "/p/%zz")).status, 400);

    // WebSocket upgrade
    let r = await wsOpen(async () => await app.dispatchWs(), 1, "/room/lobby%201");
    eq("upgrade with an escape", r.decision, "accept");
    r = await wsOpen(async () => await app.dispatchWs(), 2, "/room/%zz");
    eq("upgrade with a malformed escape is refused", [r.decision, r.status], ["respond", 400]);

    // The runtime contract the framework relies on: malformed text throws a URIError that the script can catch
    let caught = "";
    try {
        decodeURIComponent("%zz");
    } catch (e: any) {
        caught = e.name + ":" + e.message;
    }
    eq("decodeURIComponent of a malformed escape is a catchable URIError", caught, "URIError:URI malformed");
    eq(
        "encodeURIComponent is UTF-8 with upper-case hex",
        encodeURIComponent("a b" + String.fromCharCode(233) + "~"),
        "a%20b%C3%A9~"
    );
    eq("URLSearchParams round trip", new URLSearchParams("a=1&a=2&b=x+y").toString(), "a=1&a=2&b=x+y");

    return summarize();
}
