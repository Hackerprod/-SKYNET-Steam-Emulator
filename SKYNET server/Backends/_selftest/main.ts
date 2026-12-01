// Sample module: the smallest useful use of the framework. It is disabled and its folder starts with "_", so the server
// never lets it claim traffic; the module compile checks (tools/run-vm-tests.ps1, --verify-backends) build it on every run.
// To try it, copy the folder to <id>, set "id" in backend.json to <id> and "enabled" to true.
import { backend, failure, fixture, res, store, time } from "../framework/backend";

const app = backend();

app.get("/hello", () => res.json(fixture("hello.json")));

app.get("/time", () => res.json({ utcTime: time.isoNow() }));

// Counts calls in the module's durable storage.
app.get("/counter", () => {
    const row = store.get("counters", "calls");
    const calls = row == null ? 1 : row.n + 1;
    store.put("counters", "calls", { n: calls });
    return res.json({ calls: calls });
});

// Echoes a JSON body; a body that is not JSON answers 400.
app.post("/echo", (req) => res.json({ got: req.jsonOrFail(), id: req.queryParam("id") }));

app.get("/items/:id", (req) => {
    const item = store.get("items", req.param("id"));
    if (item == null) {
        throw failure(404, "unknown item");
    }
    return res.json(item);
});

export async function handle(): Promise<boolean> {
    return await app.dispatch();
}
