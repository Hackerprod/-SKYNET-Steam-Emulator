import { backend, failure, fallthrough, res } from "../../../framework/backend";
import { bodyText, call, check, eq, summarize, headerOf } from "../lib/check";

let moduleCounter = 0;

class Fielded {
    count: number = 3;
    list: number[] = [];
}

const app = backend();
app.get("/hello", () => res.json({ hello: "world", n: 3 }));
app.get("/users/:id", (req) => res.json({ id: req.param("id") }));
app.get("/users/:id/items/:item", (req) => res.json({ id: req.param("id"), item: req.param("item") }));
app.get("/files/*rest", (req) => res.text(req.param("rest")));
app.post("/echo", (req) => res.json({ got: req.json(), len: req.body.length, ct: req.header("CONTENT-type") }));
app.post("/twice", (req) => {
    const first = req.text();
    const second = req.text();
    return res.json({ same: first === second, text: first, parsed: req.json() });
});
app.get("/guarded-async", async () => res.text("async ok"));
app.post("/maybe", (req) => res.json({ parsed: req.json() == null ? "none" : "some" }));
app.post("/need", (req) => res.json({ x: req.jsonOrFail().x }));
app.get("/pass", () => fallthrough());
app.get("/nothing", () => undefined as any);
app.get("/boom", () => {
    throw failure(409, "conflict here");
});
app.get("/async", async (req) => res.text(`async ${req.queryParam("a")}`));
app.get("/throw", () => {
    throw "plain";
});
app.get("/asyncfail", async () => {
    throw failure(422, "late");
});
app.get("/bad", () => ({ nonsense: true }) as any);
app.any("/any", (req) => res.text(req.method));
app.put("/bytes", () => res.bytes(new TextEncoder().encode("raw"), "application/octet-stream", 201, [["X-A", "1"]]));
app.get("/empty", () => res.empty());
app.get("/q", (req) => res.json({ a: req.queryParam("a"), b: req.queryParam("b c"), none: req.queryParam("zz") }));
app.get("/dup", () => res.text("first"));
app.get("/dup", () => res.text("second"));
app.get("/hdr", () =>
    res.json({ ok: true }, 200, [
        ["Content-Type", "text/custom"],
        ["Etag", "x"]
    ])
);

export async function run(): Promise<string> {
    let d = await call(app, "GET", "/hello");
    eq("hello status", d.status, 200);
    eq("hello body", bodyText(d), '{"hello":"world","n":3}');
    eq("hello content-type", headerOf(d, "content-type"), "application/json; charset=utf-8");

    d = await call(app, "GET", "/users/42");
    eq("param", bodyText(d), '{"id":"42"}');
    d = await call(app, "GET", "/users/a%20b");
    eq("param percent-decoded", bodyText(d), '{"id":"a b"}');
    d = await call(app, "GET", "/users/7/items/9/");
    eq("two params, trailing slash", bodyText(d), '{"id":"7","item":"9"}');
    d = await call(app, "GET", "/users");
    eq("missing param segment falls through", d.kind, "fallthrough");
    d = await call(app, "GET", "/files/a/b/c.txt");
    eq("wildcard tail", bodyText(d), "a/b/c.txt");
    d = await call(app, "GET", "/files");
    eq("wildcard empty tail", bodyText(d), "");

    d = await call(app, "POST", "/echo", "", [["content-type", "application/json"]], '{"x":[1,2,{"y":"z"}]}');
    eq("json body", bodyText(d), '{"got":{"x":[1,2,{"y":"z"}]},"len":21,"ct":"application/json"}');
    d = await call(app, "GET", "/echo");
    eq("method mismatch falls through", d.kind, "fallthrough");

    d = await call(app, "POST", "/twice", "", [], '{"a":1}');
    eq("text() is read once and json() uses it", bodyText(d), '{"same":true,"text":"{\\"a\\":1}","parsed":{"a":1}}');
    d = await call(app, "POST", "/twice", "", [], "");
    eq("text() of an empty body is the empty string", bodyText(d), '{"same":true,"text":"","parsed":null}');
    d = await call(app, "GET", "/guarded-async");
    eq("an async handler typed as a response", bodyText(d), "async ok");

    d = await call(app, "POST", "/maybe", "", [], "{broken");
    eq("req.json() of invalid JSON is null, the handler answers", bodyText(d), '{"parsed":"none"}');
    d = await call(app, "POST", "/need", "", [], '{"x":5}');
    eq("req.jsonOrFail() of valid JSON", bodyText(d), '{"x":5}');
    d = await call(app, "POST", "/need", "", [], "{broken");
    eq("req.jsonOrFail() of invalid JSON answers 400", d.status, 400);
    eq("req.jsonOrFail() 400 body", bodyText(d), '{"error":"invalid JSON body"}');
    d = await call(app, "POST", "/need");
    eq("req.jsonOrFail() of an empty body answers 400", d.status, 400);

    d = await call(app, "GET", "/pass");
    eq("explicit fallthrough", d.kind, "fallthrough");
    d = await call(app, "GET", "/nothing");
    eq("undefined result falls through", d.kind, "fallthrough");
    d = await call(app, "GET", "/nope");
    eq("no route falls through", d.kind, "fallthrough");

    d = await call(app, "GET", "/boom");
    eq("failure status", d.status, 409);
    eq("failure body", bodyText(d), '{"error":"conflict here"}');
    d = await call(app, "GET", "/bad");
    eq("unsupported handler value -> 500", d.status, 500);

    let rethrown = false;
    try {
        await call(app, "GET", "/throw");
    } catch (_e) {
        rethrown = true;
    }
    check("non-failure throw propagates to the host", rethrown);
    d = await call(app, "GET", "/asyncfail");
    eq("failure thrown by async handler", d.status, 422);

    d = await call(app, "GET", "/async", "a=1");
    eq("async handler", bodyText(d), "async 1");

    d = await call(app, "DELETE", "/any");
    eq("any method", bodyText(d), "DELETE");
    d = await call(app, "PUT", "/bytes");
    eq("bytes status", d.status, 201);
    eq("bytes body", bodyText(d), "raw");
    eq("bytes content-type", headerOf(d, "content-type"), "application/octet-stream");
    eq("bytes extra header", headerOf(d, "x-a"), "1");
    d = await call(app, "GET", "/empty");
    eq("empty status", d.status, 204);
    check("empty has no body", d.body == null);
    check("empty has no content-type", headerOf(d, "content-type") == null);

    d = await call(app, "GET", "/q", "a=%C3%A9&b%20c=x+y&flag");
    eq("query params", bodyText(d), `{"a":"${String.fromCharCode(233)}","b":"x y","none":null}`);
    d = await call(app, "GET", "/dup");
    eq("first registered route wins", bodyText(d), "first");
    d = await call(app, "GET", "/hdr");
    eq("module content-type kept", headerOf(d, "content-type"), "text/custom");
    eq("module header kept", headerOf(d, "etag"), "x");

    const guarded = backend();
    guarded.use((req) => (req.header("x-block") != null ? res.status(403, "blocked") : undefined));
    guarded.get("/g", () => res.text("ok"));
    d = await call(guarded, "GET", "/g");
    eq("middleware continues", bodyText(d), "ok");
    d = await call(guarded, "GET", "/g", "", [["X-Block", "1"]]);
    eq("middleware stops", d.status, 403);

    moduleCounter++;
    moduleCounter++;
    eq("i++ on a module-level let updates it", moduleCounter, 2);
    const fielded = new Fielded();
    const other = new Fielded();
    fielded.list.push(1);
    eq(
        "class field initialisers run for each instance",
        [fielded.count, fielded.list.length, other.list.length],
        [3, 1, 0]
    );
    eq(
        "indexOf honours the start index",
        ["abcabc".indexOf("b", 2), "abcabc".indexOf("b"), "abcabc".indexOf("z", 1), [1, 2, 1].indexOf(1, 1)],
        [4, 1, -1, 2]
    );

    return summarize();
}
