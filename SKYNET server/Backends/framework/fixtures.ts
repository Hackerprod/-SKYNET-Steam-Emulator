// Files under the module's fixtures folder (read-only, relative paths with '/').
import { failure } from "./errors";
import { json } from "./json";

function checkPath(path: string): void {
    if (path.length === 0 || path.startsWith("/") || path.includes("\\") || path.includes("..") || path.includes(":")) {
        throw failure(500, `invalid fixture path '${path}'`);
    }
}

// A fixture that is not UTF-8 text or JSON is a module authoring error: the request ends in the 500 path.
function textOf(path: string): string {
    const text = beUtf8Decode(beFixtureBytes(path));
    if (text == null) {
        throw failure(500, `fixture '${path}' is not UTF-8 text`);
    }
    return text;
}

export const fixtures = {
    exists: (path: string): boolean => {
        checkPath(path);
        return beFixtureExists(path);
    },
    bytes: (path: string): Uint8Array => {
        checkPath(path);
        return beFixtureBytes(path);
    },
    text: (path: string): string => {
        checkPath(path);
        return textOf(path);
    },
    json: (path: string): any => {
        checkPath(path);
        const value = json.parse(textOf(path));
        if (value == null) {
            throw failure(500, `fixture '${path}' is not valid JSON`);
        }
        return value;
    }
};

// Shortcut: parsed JSON for *.json files, text for everything else.
export function fixture(path: string): any {
    return path.endsWith(".json") ? fixtures.json(path) : fixtures.text(path);
}
