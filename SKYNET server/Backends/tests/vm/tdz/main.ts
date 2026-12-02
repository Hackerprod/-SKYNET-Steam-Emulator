// A `let` arrow function used before its initialiser is a catchable ReferenceError (RT-58). The forms that behave like
// JavaScript: a call after the initialiser and a closure that runs after it.
/* eslint-disable prefer-const -- the suite uses `let` on purpose, it tests the let binding */
import { eq, summarize } from "../lib/check";

function early(): number {
    // @ts-expect-error -- the use before the initialiser is what the suite tests (tsc rejects it too)
    const r = later();
    let later = () => 1;
    return r + later();
}

function ordered(): number {
    let ready = () => 41;
    return ready() + 1;
}

function closure(): number {
    const run = () => helper() + 1;
    let helper = () => 1;
    return run();
}

function closureTooEarly(): number {
    const run = () => helper() + 1;
    const r = run();
    let helper = () => 1;
    return r + helper();
}

export async function run(): Promise<string> {
    let name = "";
    let message = "";
    let isReference = false;
    try {
        early();
    } catch (e: any) {
        name = e.name;
        message = e.message;
        isReference = e instanceof ReferenceError;
    }
    eq("name of the error", name, "ReferenceError");
    eq("message of the error", message, "Cannot access 'later' before initialization");
    eq("instanceof ReferenceError", isReference, true);
    eq("a let arrow called after its initialiser", ordered(), 42);
    eq("a closure created before, called after the initialiser", closure(), 2);

    let again = "";
    try {
        closureTooEarly();
    } catch (e: any) {
        again = e.name;
    }
    eq("a closure called before the initialiser throws", again, "ReferenceError");
    eq("the error is catchable more than once", ordered(), 42);
    return summarize();
}
