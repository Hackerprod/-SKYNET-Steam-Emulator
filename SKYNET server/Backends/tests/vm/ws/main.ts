import { backend, failure, fallthrough, res } from "../../../framework/backend";
import { check, eq, summarize } from "../lib/check";
import { sentText, sentTexts, wsBinary, wsClosed, wsOpen, wsText } from "../lib/ws";

// Names of the events the "audit" route saw, in order.
const seen: string[] = [];

const app = backend();
app.use((req) => (req.host === "other.example.test" ? fallthrough() : null));

// Echo: greets on open, answers every message, closes on "bye".
app.ws("/echo", {
    open: (c) => {
        c.data.count = 0;
        c.send("hello");
        c.send("second");
    },
    message: (c, m) => {
        c.data.count = c.data.count + 1;
        if (m.isText && m.text === "bye") {
            c.send("closing");
            c.close();
            return;
        }
        if (m.isText) {
            c.send(`text:${m.text}:${m.size}:${c.data.count}`);
        } else if (m.bytes != null) {
            c.sendBinary(m.bytes);
        }
    },
    close: (c, info) => {
        seen.push(`close ${c.id} ${info.code} ${info.reason} ${info.clean} ${c.data.count}`);
    }
});

// Route parameters and the upgrade request are readable from every event.
app.ws("/room/:name", {
    open: (c) => {
        c.data.room = c.req.param("name");
        c.data.agent = c.req.header("User-Agent");
    },
    message: (c, m) => {
        c.send(`${c.data.room}/${c.req.queryParam("who")}/${c.data.agent}/${m.text}`);
    }
});

app.ws("/closer", {
    open: (c) => {
        c.close(4001, "no thanks");
    }
});

app.ws("/closer2", {
    open: (c) => {
        c.send("a");
        c.close(1008, "policy");
        c.send("late");
        c.close(1000, "again");
    }
});

app.ws("/denied", {
    open: () => res.status(403, "no entry")
});
app.ws("/denied-throw", {
    open: () => {
        throw failure(401, "who are you");
    }
});
app.ws("/forward", {
    open: () => fallthrough()
});
app.ws("/boom", {
    open: () => {
        throw "plain";
    }
});
app.ws("/async", {
    open: async (c) => {
        c.data.v = 7;
        c.send("async open");
    },
    message: async (c, m) => {
        c.send(`async ${m.text} ${c.data.v}`);
    }
});
app.ws("/bad-result", {
    open: () => ({ nonsense: true })
});
app.ws("/thrower", {
    message: () => {
        throw "message failed";
    }
});
app.ws("/silent", {});
app.ws("/bin", {
    message: (c, m) => {
        c.send(`${m.isText}:${m.text}:${m.size}`);
    }
});

app.ws("/*rest", {
    open: (c) => {
        seen.push(`catch-all ${c.req.param("rest")}`);
        return res.status(404, "no such socket");
    }
});

const entry = () => app.dispatchWs();

export async function run(): Promise<string> {
    let r = await wsOpen(entry, 1, "/echo");
    eq("open accepts when open returns nothing", r.decision, "accept");
    eq("open frames in call order", sentTexts(r), ["hello", "second"]);
    eq("open sends no close", r.closeCode, null);
    eq("open without faults", r.faults, []);

    r = await wsOpen(entry, 2, "/echo");
    r = await wsText(entry, 1, "a");
    eq("text message", sentTexts(r), ["text:a:1:1"]);
    r = await wsText(entry, 1, "é");
    eq("text size counts UTF-8 bytes, state accumulates", sentTexts(r), ["text:é:2:2"]);
    r = await wsText(entry, 2, "b");
    eq("data of the second connection is separate", sentTexts(r), ["text:b:1:1"]);
    r = await wsText(entry, 1, "c");
    eq("data of the first connection kept", sentTexts(r), ["text:c:1:3"]);

    r = await wsBinary(entry, 1, new Uint8Array([1, 2, 3]));
    eq("binary message echoed", r.sends.length, 1);
    eq("binary echo is binary", r.sends[0].binary, true);
    eq("binary echo bytes", r.sends[0].bytes == null ? [] : Array.from(r.sends[0].bytes), [1, 2, 3]);

    r = await wsText(entry, 1, "bye");
    eq("send then close", sentTexts(r), ["closing"]);
    eq("close default code", r.closeCode, 1000);
    eq("close default reason", r.closeReason, "");
    eq("close with no faults", r.faults, []);

    r = await wsClosed(entry, 1, 1000, "done", true);
    eq("close event handled", r.handled, true);
    eq("close event info and data", seen[seen.length - 1], "close 1 1000 done true 5");
    r = await wsText(entry, 1, "after");
    eq("message after close is not delivered", r.handled, false);
    eq("message after close sends nothing", r.sends.length, 0);
    r = await wsClosed(entry, 1);
    eq("second close event is ignored", r.handled, false);
    r = await wsText(entry, 2, "still");
    eq("other connection unaffected by the close", sentTexts(r), ["text:still:5:2"]);
    r = await wsClosed(entry, 2, 1006, "", false);
    eq("abnormal close info", seen[seen.length - 1], "close 2 1006  false 2");

    r = await wsText(entry, 99, "x");
    eq("unknown connection is ignored", r.handled, false);
    eq("unknown connection sends nothing", r.sends.length, 0);

    // Route parameters, headers, query
    r = await wsOpen(entry, 10, "/room/lobby%201", "who=ann", [["User-Agent", "agent-x"]]);
    eq("param route accepts", r.decision, "accept");
    r = await wsText(entry, 10, "hi");
    eq("route param, query and header readable later", sentTexts(r), ["lobby 1/ann/agent-x/hi"]);

    // Close from open
    r = await wsOpen(entry, 11, "/closer");
    eq("close in open is queued", r.closeCode, 4001);
    eq("close reason in open", r.closeReason, "no thanks");
    eq("close in open still accepts", r.decision, "accept");
    r = await wsOpen(entry, 12, "/closer2");
    eq("only the frames before close are kept", sentTexts(r), ["a"]);
    eq("close after close is a fault", r.faults.length, 2);
    eq("first close wins", r.closeCode, 1008);

    // Rejections
    r = await wsOpen(entry, 20, "/denied");
    eq("res.* rejects", r.decision, "respond");
    eq("rejection status", r.status, 403);
    r = await wsText(entry, 20, "x");
    eq("rejected connection is not registered", r.handled, false);
    r = await wsOpen(entry, 21, "/denied-throw");
    eq("thrown failure rejects", r.decision, "respond");
    eq("thrown failure status", r.status, 401);
    r = await wsOpen(entry, 22, "/forward");
    eq("fallthrough() forwards", r.decision, "fallthrough");
    r = await wsText(entry, 22, "x");
    eq("forwarded connection is not registered", r.handled, false);
    r = await wsOpen(entry, 23, "/bad-result");
    eq("unsupported open result is a 500", r.status, 500);
    eq("unsupported open result responds", r.decision, "respond");

    let thrown = false;
    try {
        await wsOpen(entry, 24, "/boom");
    } catch (_e) {
        thrown = true;
    }
    check("non-failure throw in open propagates to the host", thrown);
    r = await wsText(entry, 24, "x");
    eq("failed open leaves no connection", r.handled, false);

    // Routing
    r = await wsOpen(entry, 30, "/nowhere/deep");
    eq("catch-all route answers", r.status, 404);
    eq("catch-all sees the rest", seen[seen.length - 1], "catch-all nowhere/deep");
    r = await wsOpen(entry, 31, "/echo", "", [], "other.example.test");
    eq("guard from use() forwards the upgrade", r.decision, "fallthrough");
    r = await wsOpen(entry, 32, "/silent");
    eq("route without handlers accepts", r.decision, "accept");
    r = await wsText(entry, 32, "ignored");
    eq("message without handler is ignored", r.sends.length, 0);
    eq("message without handler counts as handled", r.handled, true);

    // Async handlers
    r = await wsOpen(entry, 40, "/async");
    eq("async open", sentTexts(r), ["async open"]);
    r = await wsText(entry, 40, "m");
    eq("async message", sentTexts(r), ["async m 7"]);

    // Message handler failure propagates (the host closes the socket)
    await wsOpen(entry, 50, "/thrower");
    let messageThrown = false;
    try {
        await wsText(entry, 50, "x");
    } catch (_e) {
        messageThrown = true;
    }
    check("non-failure throw in message propagates to the host", messageThrown);

    // Message shape
    await wsOpen(entry, 60, "/bin");
    r = await wsText(entry, 60, "abc");
    eq("text message shape", sentText(r, 0), "true:abc:3");
    r = await wsBinary(entry, 60, new Uint8Array([9, 9]));
    eq("binary message shape", sentText(r, 0), "false:null:2");

    // Outside an event the host faults and the framework still returns
    beTestWsEnd();
    const orphan = backend();
    orphan.ws("/x", {});
    try {
        await orphan.dispatchWs();
    } catch (_e) {
        beTestWsEnd();
    }
    eq("outside an event is a host fault", beTestWsResult().faults.length > 0, true);

    return summarize();
}
