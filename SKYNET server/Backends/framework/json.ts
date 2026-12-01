// JSON helpers on top of the host parser. The runtime has no JSON.parse; stringify is compact only.

export const json = {
    // null when the text is not valid JSON (and for the JSON text "null"): untrusted text is checked by the caller.
    parse: (text: string): any => beJsonParse(text),
    stringify: (value: any): string => JSON.stringify(value),
    // Own keys of an object (for..in also works on host objects).
    keys: (value: any): string[] => {
        const keys: string[] = [];
        if (value == null || typeof value !== "object") {
            return keys;
        }
        for (const key in value) {
            keys.push(key);
        }
        return keys;
    },
    isObject: (value: any): boolean => value != null && typeof value === "object" && !Array.isArray(value),
    // Reads a dotted path ("a.b.0.c"); returns fallback when any step is missing.
    get: (value: any, path: string, fallback: any = null): any => {
        let current: any = value;
        for (const step of path.split(".")) {
            if (current == null) {
                return fallback;
            }
            current = Array.isArray(current) ? current[Number(step)] : current[step];
        }
        return current == null ? fallback : current;
    },
    // Coercions that never use '+' on untyped values.
    asString: (value: any, fallback: string = ""): string => (value == null ? fallback : String(value)),
    asNumber: (value: any, fallback: number = 0): number => {
        if (value == null) {
            return fallback;
        }
        const parsed = Number(value);
        return parsed === parsed ? parsed : fallback;
    }
};
