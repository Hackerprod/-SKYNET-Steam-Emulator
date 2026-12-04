// Uint8Array.of and Uint8Array.from on Uint8Array and on a const alias. Sizes stay tiny.
import { check, eq, summarize } from "../lib/check";

const Bytes = Uint8Array;

function bytesOf(value: Uint8Array): number[] {
    const out: number[] = [];
    for (const b of value) {
        out.push(b);
    }
    return out;
}

export async function run(): Promise<string> {
    eq("of converts as the constructor does", bytesOf(Uint8Array.of(1, 300, -1)), [1, 44, 255]);
    eq("from an array with a map function", bytesOf(Uint8Array.from([1, 2, 3], (x: number) => x * 2)), [2, 4, 6]);
    eq("from a Set", bytesOf(Uint8Array.from(new Set<number>([5, 6, 5]))), [5, 6]);
    eq("from a string, one element per code point", bytesOf(Uint8Array.from("12")), [1, 2]);
    eq("of through a const alias", bytesOf(Bytes.of(7, 8)), [7, 8]);
    eq("from through a const alias", bytesOf(Bytes.from([9])), [9]);
    let name = "none";
    try {
        Uint8Array.from(null as any);
    } catch (e: any) {
        name = e instanceof TypeError ? "TypeError" : "other";
    }
    check(`from(null) throws a catchable TypeError (${name})`, name === "TypeError");
    return summarize();
}
