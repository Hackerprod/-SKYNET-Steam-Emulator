// Encoding and crypto helpers. Everything heavy runs in the host; the VM only moves values around.

const RANDOM_ID_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

// Removes trailing '='. A loop instead of replace(/=+$/, ""): a regular expression literal that starts with '=' does not
// lex in the runtime (roadmap RT-19).
function stripPadding(text: string): string {
    let end = text.length;
    while (end > 0 && text.charAt(end - 1) === "=") {
        end--;
    }
    return text.substring(0, end);
}

export const enc = {
    utf8: (text: string): Uint8Array => new TextEncoder().encode(text),
    // null when the bytes are not valid UTF-8.
    utf8Text: (bytes: Uint8Array): string | null => beUtf8Decode(bytes),
    base64: (bytes: Uint8Array): string => beBase64Encode(bytes, false),
    // Both alphabets, padding optional; null when the text is not base64.
    fromBase64: (text: string): Uint8Array | null => beBase64Decode(text),
    // URL-safe alphabet without padding (the form used by JWT), whatever the host returns.
    base64Url: (bytes: Uint8Array): string => {
        const raw: string = beBase64Encode(bytes, true);
        return stripPadding(raw.replaceAll("+", "-").replaceAll("/", "_"));
    },
    hex: (bytes: Uint8Array): string => beHexEncode(bytes),
    // null when the text is not an even number of hex digits.
    fromHex: (text: string): Uint8Array | null => beHexDecode(text)
};

export const crypto = {
    sha256: (data: Uint8Array): Uint8Array => beSha256(data),
    hmacSha256: (key: Uint8Array, data: Uint8Array): Uint8Array => beHmacSha256(key, data),
    randomBytes: (count: number): Uint8Array => beRandomBytes(count),
    // Random identifier made of [A-Za-z0-9]; bytes that would bias the alphabet are skipped.
    randomId: (length: number): string => {
        const chars: string[] = [];
        let guard = 0;
        while (chars.length < length && guard < 64) {
            const bytes = beRandomBytes(length * 2 + 8);
            for (const value of bytes) {
                if (value < 248 && chars.length < length) {
                    chars.push(RANDOM_ID_ALPHABET.charAt(value % 62));
                }
            }
            guard++;
        }
        return chars.join("");
    },
    // Random (version 4) UUID text built from random bytes.
    uuid: (): string => {
        const bytes = new Uint8Array(beRandomBytes(16));
        bytes[6] = (bytes[6] & 15) | 64;
        bytes[8] = (bytes[8] & 63) | 128;
        const hex: string = beHexEncode(bytes);
        return `${hex.substring(0, 8)}-${hex.substring(8, 12)}-${hex.substring(12, 16)}-${hex.substring(16, 20)}-${hex.substring(20, 32)}`;
    },
    // padding: "pkcs1" (RSAES-PKCS1-v1_5) or "oaep" (OAEP with SHA-1). null when the key is not a usable public key or the data is too long for it.
    rsaEncrypt: (publicKeyPem: string, data: Uint8Array, padding: string = "pkcs1"): Uint8Array | null =>
        beRsaEncrypt(publicKeyPem, data, padding)
};
