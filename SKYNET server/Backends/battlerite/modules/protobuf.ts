// Protobuf wire codec for the two RealTimeMessaging messages, written for 64-bit ids: varints are read and written as
// bigint so a uint64 user id keeps every bit (a double would round above 2^53).
//   SubUnsubMessage: 1 userId (uint64), 2 type (enum: SUBSCRIBE 0, UNSUBSCRIBE 1), 3 topic (string)
//   PublishMessage:  1 topic (string), 2 payloadType (string), 3 payload (bytes)
// Unknown fields are skipped (ignore policy on input); a malformed message decodes to null, never throws.
import { enc } from "../../framework/backend";
import { MAX_TOPIC_BYTES } from "./limits";

export const SUBSCRIBE = 0;
export const UNSUBSCRIBE = 1;

export interface SubUnsub {
    userId: bigint;
    // The enum value as sent; -1 when it does not fit an Int32 (an unknown value either way).
    type: number;
    topic: string;
}

export interface Publish {
    topic: string;
    payloadType: string;
    payload: Uint8Array;
}

const ZERO = BigInt(0);
const ONE = BigInt(1);
const BASE = BigInt(128);
const MAX_UINT64 = BigInt("18446744073709551615");
const INT32_LIMIT = BigInt(2147483647);

// Appends the varint of a non-negative value below 2^64.
export function writeVarint(out: number[], value: bigint): void {
    let rest: bigint = value;
    while (rest >= BASE) {
        out.push(Number(rest % BASE) + 128);
        rest = rest / BASE;
    }
    out.push(Number(rest));
}

interface VarintRead {
    value: bigint;
    next: number;
}

// null: truncated, longer than 10 bytes, or above 2^64 - 1.
export function readVarint(data: Uint8Array, start: number): VarintRead | null {
    let value: bigint = ZERO;
    let scale: bigint = ONE;
    let pos = start;
    for (let i = 0; i < 10; i++) {
        if (pos >= data.length) {
            return null;
        }
        const b: number = data[pos];
        pos++;
        value = value + BigInt(b % 128) * scale;
        if (b < 128) {
            if (value > MAX_UINT64) {
                return null;
            }
            return { value: value, next: pos };
        }
        scale = scale * BASE;
    }
    return null;
}

function writeText(out: number[], field: number, bytes: Uint8Array): void {
    writeVarint(out, BigInt(field * 8 + 2));
    writeVarint(out, BigInt(bytes.length));
    for (let i = 0; i < bytes.length; i++) {
        out.push(bytes[i]);
    }
}

export function encodeSubUnsub(message: SubUnsub): Uint8Array {
    const out: number[] = [];
    writeVarint(out, BigInt(1 * 8 + 0));
    writeVarint(out, message.userId);
    writeVarint(out, BigInt(2 * 8 + 0));
    writeVarint(out, BigInt(message.type));
    writeText(out, 3, enc.utf8(message.topic));
    return new Uint8Array(out);
}

export function encodePublish(message: Publish): Uint8Array {
    const out: number[] = [];
    writeText(out, 1, enc.utf8(message.topic));
    writeText(out, 2, enc.utf8(message.payloadType));
    writeText(out, 3, message.payload);
    return new Uint8Array(out);
}

interface RawField {
    field: number;
    wire: number;
    value: bigint;
    bytes: Uint8Array | null;
}

// Splits a message into its fields; unknown wire types 1 and 5 (fixed width) are skipped, groups and field 0 are errors.
function fieldsOf(data: Uint8Array): RawField[] | null {
    const fields: RawField[] = [];
    let pos = 0;
    while (pos < data.length) {
        const key = readVarint(data, pos);
        if (key == null) {
            return null;
        }
        pos = key.next;
        const wire = Number(key.value % BigInt(8));
        const fieldBig = key.value / BigInt(8);
        if (fieldBig < ONE || fieldBig > BigInt(536870911)) {
            return null;
        }
        const field = Number(fieldBig);
        if (wire === 0) {
            const v = readVarint(data, pos);
            if (v == null) {
                return null;
            }
            pos = v.next;
            fields.push({ field: field, wire: wire, value: v.value, bytes: null });
        } else if (wire === 2) {
            const len = readVarint(data, pos);
            if (len == null || len.value > BigInt(data.length)) {
                return null;
            }
            const size = Number(len.value);
            if (len.next + size > data.length) {
                return null;
            }
            fields.push({ field: field, wire: wire, value: ZERO, bytes: data.slice(len.next, len.next + size) });
            pos = len.next + size;
        } else if (wire === 1 || wire === 5) {
            const width = wire === 1 ? 8 : 4;
            if (pos + width > data.length) {
                return null;
            }
            pos += width;
        } else {
            return null;
        }
    }
    return fields;
}

function textOf(raw: RawField): string | null {
    if (raw.bytes == null || raw.bytes.length > MAX_TOPIC_BYTES) {
        return null;
    }
    return enc.utf8Text(raw.bytes);
}

export function decodeSubUnsub(data: Uint8Array): SubUnsub | null {
    const fields = fieldsOf(data);
    if (fields == null) {
        return null;
    }
    const message: SubUnsub = { userId: ZERO, type: 0, topic: "" };
    for (const f of fields) {
        if (f.field === 1) {
            if (f.wire !== 0) {
                return null;
            }
            message.userId = f.value;
        } else if (f.field === 2) {
            if (f.wire !== 0) {
                return null;
            }
            message.type = f.value > INT32_LIMIT ? -1 : Number(f.value);
        } else if (f.field === 3) {
            if (f.wire !== 2) {
                return null;
            }
            const topic = textOf(f);
            if (topic == null) {
                return null;
            }
            message.topic = topic;
        }
    }
    return message;
}

export function decodePublish(data: Uint8Array): Publish | null {
    const fields = fieldsOf(data);
    if (fields == null) {
        return null;
    }
    const message: Publish = { topic: "", payloadType: "", payload: new Uint8Array(0) };
    for (const f of fields) {
        if (f.field >= 1 && f.field <= 3 && f.wire !== 2) {
            return null;
        }
        if (f.field === 1 || f.field === 2) {
            const text = textOf(f);
            if (text == null) {
                return null;
            }
            if (f.field === 1) {
                message.topic = text;
            } else {
                message.payloadType = text;
            }
        } else if (f.field === 3 && f.bytes != null) {
            message.payload = f.bytes;
        }
    }
    return message;
}
