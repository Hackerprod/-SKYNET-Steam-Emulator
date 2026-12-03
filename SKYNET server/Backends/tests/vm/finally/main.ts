// try/finally with exits (RT-73): `finally` runs on return, break and continue; a break or continue leaves no stale
// handler behind, and a throw inside catch still runs the finally.
import { check, eq, summarize } from "../lib/check";

let counter = 0;

function returnsFromTry(): number {
    try {
        return 1;
    } finally {
        counter += 10;
    }
}

function finallyOverridesNothing(log: string[]): string {
    try {
        log.push("try");
        return "value";
    } finally {
        log.push("finally");
    }
}

function throwsInCatch(log: string[]): void {
    try {
        throw new Error("first");
    } catch (_e) {
        throw new Error("second");
    } finally {
        log.push("finally");
    }
}

function breakDropsHandler(): string {
    for (let i = 0; i < 10000; i++) {
        try {
            break;
        } catch (_e) {
            return "stale handler";
        }
    }
    try {
        throw new Error("outside");
    } catch (e: any) {
        return e.message;
    }
}

function continueDropsHandler(): string {
    let runs = 0;
    for (let i = 0; i < 10000; i++) {
        try {
            runs++;
            continue;
        } catch (_e) {
            return "stale handler";
        }
    }
    try {
        throw new Error(`outside after ${runs}`);
    } catch (e: any) {
        return e.message;
    }
}

function leavesNoHandlerBehind(): string {
    for (let i = 0; i < 10000; i++) {
        try {
            continue;
        } catch (_e) {
            return "stale handler";
        }
    }
    throw new Error("escaped");
}

async function awaitInTry(log: string[]): Promise<number> {
    try {
        await Promise.resolve(1);
        return 5;
    } finally {
        log.push("finally");
    }
}

export async function run(): Promise<string> {
    eq("return from try", returnsFromTry(), 1);
    eq("finally ran on return", counter, 10);

    const order: string[] = [];
    eq("return value is kept", finallyOverridesNothing(order), "value");
    eq("finally runs after the return expression", order, ["try", "finally"]);

    let continues = 0;
    const perLoop: string[] = [];
    outer: for (let i = 0; i < 3; i++) {
        for (let j = 0; j < 3; j++) {
            try {
                if (j === 1) {
                    continue outer;
                }
                continues++;
            } finally {
                perLoop.push(`${i}${j}`);
            }
        }
    }
    eq("labelled continue out of try", continues, 3);
    eq("finally runs for each labelled continue", perLoop, ["00", "01", "10", "11", "20", "21"]);

    eq("break out of try leaves no handler", breakDropsHandler(), "outside");
    eq("continue out of try leaves no handler", continueDropsHandler(), "outside after 10000");
    let escaped = "";
    try {
        leavesNoHandlerBehind();
    } catch (e: any) {
        escaped = e.message;
    }
    eq("a throw after 10000 try/continue is not caught by a stale catch", escaped, "escaped");

    const log: string[] = [];
    let message = "";
    try {
        throwsInCatch(log);
    } catch (e: any) {
        message = e.message;
    }
    eq("a throw in catch propagates", message, "second");
    eq("a throw in catch runs the finally", log, ["finally"]);

    const asyncLog: string[] = [];
    eq("return after await in try", await awaitInTry(asyncLog), 5);
    eq("finally runs after await", asyncLog, ["finally"]);

    check("end", true);
    return summarize();
}
