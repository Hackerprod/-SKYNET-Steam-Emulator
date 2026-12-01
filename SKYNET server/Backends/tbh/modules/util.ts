// Small pure helpers shared by the module files: JSON text building, ISO time arithmetic, id decoding, error bodies.
import { BackendResponse, crypto, json, res } from "../../framework/backend";

const HEX = "0123456789abcdef";

// The backend's JSON error shape, with a request id header.
export function backendError(status: number, code: string, message: string): BackendResponse {
    return res.text(
        json.stringify({ code: code, statusCode: status, message: message }),
        status,
        "application/json; charset=utf-8",
        [["X-Request-Id", crypto.uuid()]]
    );
}

// JSON string literal with the escapes of a standard serializer (the runtime's own stringify writes quotes as \u0022).
export function jsonQuote(text: string): string {
    const parts: string[] = ['"'];
    for (let i = 0; i < text.length; i++) {
        const c = text.charAt(i);
        const code = text.charCodeAt(i);
        if (c === '"') {
            parts.push('\\"');
        } else if (c === "\\") {
            parts.push("\\\\");
        } else if (c === "\n") {
            parts.push("\\n");
        } else if (c === "\r") {
            parts.push("\\r");
        } else if (c === "\t") {
            parts.push("\\t");
        } else if (code < 32) {
            parts.push("\\" + "u00" + HEX.charAt(Math.floor(code / 16)) + HEX.charAt(code % 16));
        } else {
            parts.push(c);
        }
    }
    parts.push('"');
    return parts.join("");
}

function daysFromCivil(year: number, month: number, day: number): number {
    const y = month <= 2 ? year - 1 : year;
    const era = Math.floor(y / 400);
    const yearOfEra = y - era * 400;
    const monthPart = (month + 9) % 12;
    const dayOfYear = Math.floor((153 * monthPart + 2) / 5) + day - 1;
    const dayOfEra = yearOfEra * 365 + Math.floor(yearOfEra / 4) - Math.floor(yearOfEra / 100) + dayOfYear;
    return era * 146097 + dayOfEra - 719468;
}

// "yyyy-MM-ddTHH:mm:ssZ" to epoch seconds; the first 19 characters are read, no validation.
export function isoSecondsToEpoch(iso: string): number {
    const days = daysFromCivil(Number(iso.substring(0, 4)), Number(iso.substring(5, 7)), Number(iso.substring(8, 10)));
    return (
        days * 86400 +
        Number(iso.substring(11, 13)) * 3600 +
        Number(iso.substring(14, 16)) * 60 +
        Number(iso.substring(17, 19))
    );
}

// Epoch seconds to "yyyy-MM-ddTHH:mm:ssZ" (no milliseconds).
export function epochToIsoSeconds(seconds: number): string {
    const full = new Date(seconds * 1000).toISOString();
    return `${full.substring(0, 19)}Z`;
}

// Unsigned little-endian bytes to a decimal string (a 64-bit SteamID does not fit a runtime number).
export function leBytesToDecimal(bytes: Uint8Array): string {
    const digits: number[] = [0];
    for (let i = bytes.length - 1; i >= 0; i--) {
        let carry = bytes[i];
        for (let j = 0; j < digits.length; j++) {
            const value = digits[j] * 256 + carry;
            digits[j] = value % 10;
            carry = Math.floor(value / 10);
        }
        while (carry > 0) {
            digits.push(carry % 10);
            carry = Math.floor(carry / 10);
        }
    }
    const out: string[] = [];
    for (let k = digits.length - 1; k >= 0; k--) {
        out.push(String(digits[k]));
    }
    return out.join("");
}

// Random integer in 0 .. 2^31 - 1.
export function randomInt31(): number {
    const b = crypto.randomBytes(4);
    return (b[0] % 128) * 16777216 + b[1] * 65536 + b[2] * 256 + b[3];
}
