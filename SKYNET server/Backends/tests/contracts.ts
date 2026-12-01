// Type-level contract of the module API: compiled by tsc only (npm run typecheck), never run.
import {
    backend,
    BackendRequest,
    BackendResponse,
    Fallthrough,
    Handler,
    fallthrough,
    res,
    store,
    time
} from "../framework/backend";

const sync: Handler = (req: BackendRequest) => res.json({ method: req.method, id: req.param("id") });
const asyncHandler: Handler = async (req: BackendRequest) => res.text(req.header("x-a") ?? "");
const pass: Handler = () => fallthrough();

const response: BackendResponse = res.empty();
const next: Fallthrough = fallthrough();
const stamp: number = time.nowMs();
const rows: unknown[] = store.list("c", "p", 10);

backend()
    .get("/a/:id", sync)
    .post("/b", asyncHandler)
    .any("/*rest", pass)
    .use(() => undefined);

export const contract = { response, next, stamp, rows };
