// HS256 JSON Web Tokens. Compact output: header {"alg":"HS256","typ":"JWT"} then the claims in insertion order.
import { crypto, enc } from "./crypto";
import { time } from "./time";

const HEADER_TEXT = '{"alg":"HS256","typ":"JWT"}';

// True when every character belongs to the base64url alphabet.
function isBase64UrlText(text: string): boolean {
    if (text.length === 0 || text.length % 4 === 1) {
        return false;
    }
    for (let i = 0; i < text.length; i++) {
        const c = text.charCodeAt(i);
        const ok = (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122) || c === 45 || c === 95;
        if (!ok) {
            return false;
        }
    }
    return true;
}

function sameText(a: string, b: string): boolean {
    if (a.length !== b.length) {
        return false;
    }
    let diff = 0;
    for (let i = 0; i < a.length; i++) {
        diff = diff | (a.charCodeAt(i) ^ b.charCodeAt(i));
    }
    return diff === 0;
}

// Decodes one token part into a parsed object, or null when it is not a base64url JSON object.
function partToObject(part: string): any {
    if (!isBase64UrlText(part)) {
        return null;
    }
    const bytes = enc.fromBase64(part);
    const text = bytes == null ? null : enc.utf8Text(bytes);
    if (text == null) {
        return null;
    }
    const trimmed = text.trim();
    if (!trimmed.startsWith("{") || !trimmed.endsWith("}")) {
        return null;
    }
    return beJsonParse(trimmed);
}

export const jwt = {
    signHs256: (claims: any, secret: Uint8Array): string => {
        const head: string = enc.base64Url(enc.utf8(HEADER_TEXT));
        const body: string = enc.base64Url(enc.utf8(JSON.stringify(claims)));
        const input = `${head}.${body}`;
        const signature: string = enc.base64Url(crypto.hmacSha256(secret, enc.utf8(input)));
        return `${input}.${signature}`;
    },
    // Returns the claims, or null when the token is malformed, signed with another key, not HS256, or (by default)
    // expired (numeric "exp" in seconds).
    verifyHs256: (token: string, secret: Uint8Array, checkExpiry: boolean = true): any => {
        const parts = token.split(".");
        if (parts.length !== 3) {
            return null;
        }
        if (!isBase64UrlText(parts[0]) || !isBase64UrlText(parts[1]) || !isBase64UrlText(parts[2])) {
            return null;
        }
        const expected: string = enc.base64Url(crypto.hmacSha256(secret, enc.utf8(`${parts[0]}.${parts[1]}`)));
        if (!sameText(expected, parts[2])) {
            return null;
        }
        const headBytes = enc.fromBase64(parts[0]);
        const headText = headBytes == null ? null : enc.utf8Text(headBytes);
        if (headText == null || !headText.includes('"alg":"HS256"')) {
            return null;
        }
        const claims: any = partToObject(parts[1]);
        if (claims == null) {
            return null;
        }
        if (checkExpiry && typeof claims.exp === "number" && claims.exp <= time.nowSec()) {
            return null;
        }
        return claims;
    },
    // Reads header and claims without checking the signature: { header, payload } or null.
    decode: (token: string): any => {
        const parts = token.split(".");
        if (parts.length !== 3) {
            return null;
        }
        const header: any = partToObject(parts[0]);
        const payload: any = partToObject(parts[1]);
        if (header == null || payload == null) {
            return null;
        }
        return { header: header, payload: payload };
    }
};
