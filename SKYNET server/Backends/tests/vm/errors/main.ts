// Error values: the runtime has Error, class extends Error and instanceof across files (RT-12). The text of name,
// message and String(e) is what the modules and logs see. JSON.parse failures keep the names json.parse relies on to
// answer null (framework/json.ts).
import { Failure, failure, isFailure, json } from "../../../framework/backend";
import { check, eq, summarize } from "../lib/check";
import { Boom, explode, explodeSub, isBoom, SubBoom } from "./boom";

export async function run(): Promise<string> {
    const plain = new Error("m");
    eq("new Error name", plain.name, "Error");
    eq("new Error message", plain.message, "m");
    eq("String(new Error)", String(plain), "Error: m");
    eq("an Error serialises to an empty object (message is not enumerable)", JSON.stringify(plain), "{}");

    let caught: any = null;
    try {
        explode(404);
    } catch (e: any) {
        caught = e;
    }
    check("a class from another file is caught", caught != null);
    check("instanceof the class of another file", caught instanceof Boom);
    check("instanceof Error", caught instanceof Error);
    check("not an instance of the subclass", !(caught instanceof SubBoom));
    eq("message from super()", caught.message, "boom 404");
    eq("own field", caught.code, 404);
    eq("name of a subclass is Error", caught.name, "Error");
    eq("String of a subclass", String(caught), "Error: boom 404");
    eq("only own fields serialise", JSON.stringify(caught), '{"code":404}');
    check("instanceof inside the declaring file", isBoom(caught));

    let sub: any = null;
    try {
        explodeSub();
    } catch (e: any) {
        sub = e;
    }
    check("subclass is a Boom", sub instanceof Boom);
    check("subclass is a SubBoom", sub instanceof SubBoom);
    eq("subclass keeps the code of the base constructor", sub.code, 7);

    // JSON.parse failures, the text json.parse matches on
    let syntaxName = "";
    let syntaxMessage = "";
    try {
        JSON.parse("{");
    } catch (e: any) {
        syntaxName = e.name;
        syntaxMessage = e.message;
    }
    eq("JSON.parse of invalid text is a SyntaxError", syntaxName, "SyntaxError");
    eq("JSON.parse of invalid text, message", syntaxMessage, "Invalid JSON document");
    let rangeName = "";
    try {
        JSON.parse("[".repeat(100));
    } catch (e: any) {
        rangeName = e.name;
    }
    eq("JSON.parse beyond the depth limit is a RangeError", rangeName, "RangeError");
    eq("json.parse answers null for invalid text", json.parse("{"), null);
    eq("json.parse answers null beyond the depth limit", json.parse("[".repeat(100)), null);
    eq("json.parse of valid text", json.parse('{"a":1}'), { a: 1 });

    let uriText = "";
    try {
        decodeURIComponent("%zz");
    } catch (e: any) {
        uriText = String(e);
    }
    eq("URIError text", uriText, "URIError: URI malformed");

    // the framework's own failure is a class that extends Error (S-20), tested with instanceof in the router
    let failed: any = null;
    try {
        throw failure(404, "unknown thing");
    } catch (e: any) {
        failed = e;
    }
    check("failure() is a Failure", failed instanceof Failure);
    check("a Failure is an Error", failed instanceof Error);
    check("isFailure on a Failure", isFailure(failed));
    check("isFailure on a plain Error", !isFailure(new Error("m")));
    check("isFailure on a plain object", !isFailure({ kind: "failure", status: 1, message: "m" }));
    check("isFailure on null", !isFailure(null));
    eq("status of a failure", failed.status, 404);
    eq("message of a failure", failed.message, "unknown thing");
    check("a Boom is not a Failure", !(new Boom(1, "m") instanceof Failure));
    return summarize();
}
