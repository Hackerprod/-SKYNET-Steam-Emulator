// Type-level contract of the module API: compiled by tsc only (npm run typecheck), never run.
import {
    backend,
    BackendRequest,
    BackendResponse,
    Fallthrough,
    Guard,
    Handler,
    fallthrough,
    res,
    store,
    time
} from "../framework/backend";

const sync: Handler = (req: BackendRequest) => res.json({ method: req.method, id: req.param("id") });
const asyncHandler: Handler = async (req: BackendRequest) => res.text(req.header("x-a") ?? "");
const pass: Handler = () => fallthrough();
// A handler returns a response or fallthrough(), sync or async; a guard may also return null or undefined to continue.
const guard: Guard = (req: BackendRequest) => (req.host === "x" ? res.status(403) : null);
const asyncGuard: Guard = async () => undefined;
// @ts-expect-error a handler cannot return a plain value
const wrong: Handler = () => ({ nonsense: true });
// @ts-expect-error a handler cannot return null: only a guard can
const nothing: Handler = () => null;

const response: BackendResponse = res.empty();
const next: Fallthrough = fallthrough();
const stamp: number = time.nowMs();
const rows: unknown[] = store.list("c", "p", 10);

backend()
    .get("/a/:id", sync)
    .post("/b", asyncHandler)
    .any("/*rest", pass)
    .use(() => undefined)
    .use(guard)
    .use(asyncGuard);

export const contract = { response, next, stamp, rows, wrong, nothing };
