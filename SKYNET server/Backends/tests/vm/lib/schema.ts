// Conformance check of a JSON document against the committed Battlerite web protocol schema
// (battlerite/schema/web-protocol.json, read through the suite's "schema" fixture alias). Property names match
// case-insensitively like the game's JSON reader. An extra field, a missing field or a wrong JSON type is an error.
// `strict` (responses) rejects undeclared fields; a declared field may be absent unless `requireAll` is set (the real
// service omits defaults, nulls and base fields; the exact field sets are checked by the replay suite).
import { fixtures } from "../../../framework/backend";

interface SchemaType {
    base?: string;
    kind?: string;
    wire?: string;
    members?: string[];
    fields?: Record<string, string>;
}

interface Schema {
    endpoints: Record<string, { request: string; response: string }>;
    types: Record<string, SchemaType>;
}

let cached: Schema | null = null;

export function schema(): Schema {
    if (cached == null) {
        cached = fixtures.json("schema/web-protocol.json") as Schema;
    }
    return cached as Schema;
}

export function endpointOf(method: string, path: string): { request: string; response: string } | null {
    const code = method === "GET" ? "1" : method === "POST" ? "2" : method === "PUT" ? "3" : "4";
    const found = schema().endpoints[path + "#" + code];
    return found == null ? null : found;
}

function fieldsOf(typeName: string): Record<string, string> {
    const all: Record<string, string> = {};
    let name: string | undefined = typeName;
    let guard = 0;
    while (name != null && guard < 10) {
        const t: SchemaType | undefined = schema().types[name];
        if (t == null) {
            break;
        }
        if (t.fields != null) {
            for (const key of Object.keys(t.fields)) {
                if (all[key] === undefined) {
                    all[key] = t.fields[key];
                }
            }
        }
        name = t.base;
        guard++;
    }
    return all;
}

function splitTop(text: string): string[] {
    const parts: string[] = [];
    let depth = 0;
    let start = 0;
    for (let i = 0; i < text.length; i++) {
        const ch = text.charAt(i);
        if (ch === "<") {
            depth++;
        } else if (ch === ">") {
            depth--;
        } else if (ch === "," && depth === 0) {
            parts.push(text.substring(start, i).trim());
            start = i + 1;
        }
    }
    parts.push(text.substring(start).trim());
    return parts;
}

function isWhole(value: any): boolean {
    return typeof value === "number" && Math.floor(value) === value;
}

let requireAll = false;

function checkValue(typeText: string, value: any, where: string, strict: boolean, errors: string[]): void {
    let t = typeText.replace(/ \[[^\]]*\]$/, "").trim();
    const stringEnum = typeText.indexOf("[stringEnum]") >= 0;
    if (t.startsWith("Nullable<")) {
        if (value === null) {
            return;
        }
        t = t.substring(9, t.length - 1);
    }
    if (t === "String") {
        if (typeof value !== "string") {
            errors.push(`${where}: expected string`);
        }
        return;
    }
    if (t === "Boolean") {
        if (typeof value !== "boolean") {
            errors.push(`${where}: expected boolean`);
        }
        return;
    }
    if (t === "Int32" || t === "Int64" || t === "UInt32" || t === "UInt64" || t === "Int16" || t === "Byte") {
        const unsigned = t.startsWith("U");
        // 64-bit ids are JSON strings in the real responses: a decimal string is accepted for them
        if ((t === "UInt64" || t === "Int64") && typeof value === "string" && /^[0-9]{1,20}$/.test(value)) {
            return;
        }
        if (!isWhole(value) || (unsigned && (value as number) < 0)) {
            errors.push(`${where}: expected ${t}`);
        } else if (t === "Int32" && Math.abs(value as number) > 2147483647) {
            errors.push(`${where}: Int32 out of range`);
        } else if (t === "UInt32" && (value as number) > 4294967295) {
            errors.push(`${where}: UInt32 out of range`);
        }
        return;
    }
    if (t === "Single" || t === "Double") {
        if (typeof value !== "number") {
            errors.push(`${where}: expected number`);
        }
        return;
    }
    if (t.startsWith("List<") || t.startsWith("Array<")) {
        if (!Array.isArray(value)) {
            errors.push(`${where}: expected array`);
            return;
        }
        const inner = t.substring(t.indexOf("<") + 1, t.length - 1);
        for (let i = 0; i < value.length; i++) {
            checkValue(stringEnum ? inner + " [stringEnum]" : inner, value[i], `${where}[${i}]`, strict, errors);
        }
        return;
    }
    if (t.startsWith("Dictionary<")) {
        const args = splitTop(t.substring(11, t.length - 1));
        if (!json_isObject(value)) {
            errors.push(`${where}: expected object`);
            return;
        }
        const map = value as Record<string, any>;
        for (const key of Object.keys(map)) {
            checkValue(args[1], map[key], `${where}.${key}`, strict, errors);
        }
        return;
    }
    if (t.startsWith("enum:")) {
        const name = t.substring(5);
        const def = schema().types[name];
        if (def == null) {
            errors.push(`${where}: unknown enum ${name}`);
        } else if (def.wire === "string") {
            if (typeof value !== "string" || def.members == null || def.members.indexOf(value) < 0) {
                errors.push(`${where}: expected a member of ${name}`);
            }
        } else if (!isWhole(value)) {
            errors.push(`${where}: expected enum number ${name}`);
        }
        return;
    }
    if (schema().types[t] == null) {
        errors.push(`${where}: unknown type ${t}`);
        return;
    }
    checkObject(t, value, where, strict, errors);
}

function json_isObject(value: any): boolean {
    return value != null && typeof value === "object" && !Array.isArray(value);
}

function checkObject(typeName: string, value: any, where: string, strict: boolean, errors: string[]): void {
    if (!json_isObject(value)) {
        errors.push(`${where}: expected object ${typeName}`);
        return;
    }
    const obj = value as Record<string, any>;
    const declared = fieldsOf(typeName);
    const byLower: Record<string, string> = {};
    for (const key of Object.keys(declared)) {
        byLower[key.toLowerCase()] = key;
    }
    const seen: Record<string, boolean> = {};
    for (const key of Object.keys(obj)) {
        const canonical = byLower[key.toLowerCase()];
        if (canonical == null) {
            if (strict) {
                errors.push(`${where}.${key}: field not declared by ${typeName}`);
            }
            continue;
        }
        seen[canonical] = true;
        checkValue(declared[canonical], obj[key], `${where}.${key}`, strict, errors);
    }
    if (strict && requireAll) {
        for (const key of Object.keys(declared)) {
            if (!seen[key]) {
                errors.push(`${where}.${key}: declared field missing`);
            }
        }
    }
}

// Errors of a response document against the response class of the endpoint ([] when it conforms exactly).
export function responseErrors(method: string, path: string, body: any, all: boolean = false): string[] {
    const ep = endpointOf(method, path);
    if (ep == null) {
        return [`no endpoint ${method} ${path} in the schema`];
    }
    const errors: string[] = [];
    requireAll = all;
    checkObject(ep.response, body, "response", true, errors);
    requireAll = false;
    return errors;
}

// Errors of a request document: declared fields must have the right types, unknown fields are allowed (input policy).
export function requestErrors(method: string, path: string, body: any): string[] {
    const ep = endpointOf(method, path);
    if (ep == null) {
        return [`no endpoint ${method} ${path} in the schema`];
    }
    const errors: string[] = [];
    checkObject(ep.request, body, "request", false, errors);
    return errors;
}
