// A literal passed to push or unshift of a typed array takes the element type (nested objects, optional properties,
// tuples), the way a declaration does. The compile-error half (a wrong literal is rejected) is not assertable from this harness.
import { eq, summarize } from "../lib/check";

interface Inner {
    id: number;
    tags: string[];
}

interface Entry {
    name: string;
    inner: Inner;
    note?: string;
}

export async function run(): Promise<string> {
    const entries: Entry[] = [];
    entries.push({ name: "a", inner: { id: 1, tags: ["x", "y"] } });
    entries.push({ name: "b", inner: { id: 2, tags: [] }, note: "n" });
    entries.unshift({ name: "z", inner: { id: 0, tags: ["t"] } });
    eq(
        "object literals pushed to a typed array",
        entries.map((e) => e.name),
        ["z", "a", "b"]
    );
    eq("nested literal keeps its fields", entries[1].inner.tags, ["x", "y"]);
    eq("omitted optional property", entries[1].note === undefined, true);
    eq("given optional property", entries[2].note, "n");

    const pairs: [string, number][] = [];
    pairs.push(["a", 1]);
    pairs.push(["b", 2]);
    eq("tuple literals pushed to a typed array", pairs, [
        ["a", 1],
        ["b", 2]
    ]);
    eq("tuple element types", pairs[1][0] + String(pairs[1][1] + 1), "b3");
    return summarize();
}
