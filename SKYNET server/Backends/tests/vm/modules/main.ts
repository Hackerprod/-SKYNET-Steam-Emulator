// Module linking: same-named exports in several files, functions passed as values, constants that depend on other files.
import { backend } from "../../../framework/backend";
import { bodyText, call, eq, summarize } from "../lib/check";
import { describe as describeFirst, FIRST_LIMIT, handle as handleFirst } from "./first";
import { describe as describeSecond, handle as handleSecond, SECOND_LIMIT } from "./second";

const app = backend();
app.get("/first", handleFirst);
app.get("/second", handleSecond);

const limitAtLoad = SECOND_LIMIT;

export async function run(): Promise<string> {
    const first = await call(app, "GET", "/first");
    const second = await call(app, "GET", "/second");
    eq("imported function as a handler (first)", bodyText(first), "first");
    eq("same exported name in another file (second)", bodyText(second), "second");
    eq("same private name in two files (first)", describeFirst(), "first-private");
    eq("same private name in two files (second)", describeSecond(), "second-private");
    eq("const imported from another file (inlined literal, not an ordering check)", FIRST_LIMIT, 41);
    eq("const chain across three files at module load", limitAtLoad, 42);
    return summarize();
}
