// Conversions of a number to an integer inside the runtime (array index, string and array method arguments, bitwise
// operators, timestamps): NaN, Infinity and values outside the Int32 range give the same answer on every .NET runtime.
// The answers are the JavaScript ones, array indexes included: a NaN, negative or fractional index reads undefined and a
// write to it throws a TypeError (RT-45).
import { check, summarize } from "../lib/check";

const text: string = "abcdef";

function same(name: string, actual: unknown, expected: unknown): void {
    check(name, actual === expected, `expected ${JSON.stringify(expected)} got ${JSON.stringify(actual)}`);
}

export async function run(): Promise<string> {
    const big: number = 1e10;
    const nan: number = 0 / 0;
    const inf: number = 1 / 0;
    const items: number[] = [10, 20, 30];

    same("array index above Int32 is absent", items[big], undefined);
    same("array index below Int32 is absent", items[-big], undefined);
    same("array index Infinity is absent", items[inf], undefined);
    same("string index above Int32 is absent", text[big], undefined);
    same("array index NaN is absent", items[nan], undefined);
    same("array index -1 is absent", items[-1], undefined);
    same("array index 1.5 is absent", items[1.5], undefined);
    same("array index 2 still reads", items[2], 30);

    let negativeWrite: string = "no throw";
    try {
        items[-1] = 1;
    } catch (e: any) {
        negativeWrite = e.name;
    }
    same("write to index -1 throws a TypeError", negativeWrite, "TypeError");
    let fractionWrite: string = "no throw";
    try {
        items[1.5] = 1;
    } catch (e: any) {
        fractionWrite = e.name;
    }
    same("write to index 1.5 throws a TypeError", fractionWrite, "TypeError");
    same("the failed writes changed nothing", JSON.stringify(items), "[10,20,30]");

    same("slice(big)", text.slice(big), "");
    same("slice(-big)", text.slice(-big), "abcdef");
    same("slice(0, big)", text.slice(0, big), "abcdef");
    same("slice(0, -big)", text.slice(0, -big), "");
    same("substring(big)", text.substring(big), "");
    same("substring(-big)", text.substring(-big), "abcdef");
    same("charAt(big)", text.charAt(big), "");
    same("indexOf from -big", text.indexOf("c", -big), 2);
    same("indexOf from big", text.indexOf("c", big), -1);
    same("array slice(big) is empty", items.slice(big).length, 0);
    same("array slice(-big) is whole", items.slice(-big).length, 3);
    same("array slice(Infinity) is empty", items.slice(inf).length, 0);
    same("array slice(-Infinity) is whole", items.slice(-inf).length, 3);

    same("slice(NaN)", text.slice(nan), "abcdef");
    same("slice(0, NaN)", text.slice(0, nan), "");
    same("substring(NaN)", text.substring(nan), "abcdef");
    same("charAt(NaN)", text.charAt(nan), "a");
    same("indexOf from NaN", text.indexOf("c", nan), 2);
    same("array slice(NaN) is whole", items.slice(nan).length, 3);

    same("1e10 | 0 wraps modulo 2^32", big | 0, 1410065408);
    same("NaN | 0", nan | 0, 0);
    same("Infinity | 0", inf | 0, 0);
    same("2147483648 | 0", (2147483648 as number) | 0, -2147483648);
    same("-2147483649 | 0", (-2147483649 as number) | 0, 2147483647);
    same("NaN >>> 0", nan >>> 0, 0);
    same("Infinity >>> 0", inf >>> 0, 0);

    const millis: number = 1700000000123;
    same("seconds from epoch milliseconds", Math.floor(millis / 1000) | 0, 1700000000);
    same("date from epoch milliseconds", new Date(millis).toISOString(), "2023-11-14T22:13:20.123Z");
    return summarize();
}
