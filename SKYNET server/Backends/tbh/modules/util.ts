// Small pure helpers shared by the module files: ISO time arithmetic, id decoding, error bodies.
import { BackendResponse, crypto, json, res } from "../../framework/backend";

// The backend's JSON error shape, with a request id header.
export function backendError(status: number, code: string, message: string): BackendResponse {
    return res.text(
        json.stringify({ code: code, statusCode: status, message: message }),
        status,
        "application/json; charset=utf-8",
        [["X-Request-Id", crypto.uuid()]]
    );
}

// "yyyy-MM-ddTHH:mm:ssZ" to epoch seconds.
export function isoSecondsToEpoch(iso: string): number {
    return Date.parse(iso) / 1000;
}

// Epoch seconds to "yyyy-MM-ddTHH:mm:ssZ" (no milliseconds).
export function epochToIsoSeconds(seconds: number): string {
    const full = new Date(seconds * 1000).toISOString();
    return `${full.substring(0, 19)}Z`;
}

// Unsigned little-endian bytes to a decimal string (a 64-bit SteamID does not fit a number).
export function leBytesToDecimal(bytes: Uint8Array): string {
    let value = 0n;
    for (let i = bytes.length - 1; i >= 0; i--) {
        value = (value << 8n) | BigInt(bytes[i]);
    }
    return String(value);
}

// Random integer in 0 .. 2^31 - 1.
export function randomInt31(): number {
    const b = crypto.randomBytes(4);
    return (b[0] % 128) * 16777216 + b[1] * 65536 + b[2] * 256 + b[3];
}
