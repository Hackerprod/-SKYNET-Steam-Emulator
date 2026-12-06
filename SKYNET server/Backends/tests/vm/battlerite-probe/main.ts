// Slice 0 probes for the Battlerite module: Int64 round trip, protobuf wire layouts of the RealTimeMessaging messages
// and whether a test can move the clock. No module code, sizes stay tiny.
import { json, time } from "../../../framework/backend";
import { check, eq, summarize } from "../lib/check";

// Minimal protobuf writer and reader for the two message layouts (varint and length-delimited fields only).
function varint(value: number): number[] {
    const out: number[] = [];
    let rest = value;
    while (rest >= 128) {
        out.push((rest % 128) + 128);
        rest = Math.floor(rest / 128);
    }
    out.push(rest);
    return out;
}

function lengthDelimited(field: number, bytes: number[]): number[] {
    return [...varint(field * 8 + 2), ...varint(bytes.length), ...bytes];
}

function textBytes(text: string): number[] {
    const out: number[] = [];
    const raw = new TextEncoder().encode(text);
    for (let i = 0; i < raw.length; i++) {
        out.push(raw[i]);
    }
    return out;
}

// SubUnsubMessage: 1 userId (uint64 varint), 2 type (enum varint: SUBSCRIBE 0, UNSUBSCRIBE 1), 3 topic (string).
function encodeSubUnsub(userId: number, type: number, topic: string): Uint8Array {
    const bytes = [
        ...varint(1 * 8 + 0),
        ...varint(userId),
        ...varint(2 * 8 + 0),
        ...varint(type),
        ...lengthDelimited(3, textBytes(topic))
    ];
    return new Uint8Array(bytes);
}

// PublishMessage: 1 topic (string), 2 payloadType (string), 3 payload (bytes, JSON text).
function encodePublish(topic: string, payloadType: string, payload: string): Uint8Array {
    const bytes = [
        ...lengthDelimited(1, textBytes(topic)),
        ...lengthDelimited(2, textBytes(payloadType)),
        ...lengthDelimited(3, textBytes(payload))
    ];
    return new Uint8Array(bytes);
}

interface Field {
    field: number;
    wire: number;
    number: number;
    bytes: Uint8Array | null;
}

function readVarint(data: Uint8Array, start: number): { value: number; next: number } | null {
    let value = 0;
    let scale = 1;
    let pos = start;
    for (let i = 0; i < 10; i++) {
        if (pos >= data.length) {
            return null;
        }
        const b = data[pos];
        pos++;
        value += (b % 128) * scale;
        if (b < 128) {
            return { value, next: pos };
        }
        scale *= 128;
    }
    return null;
}

function decode(data: Uint8Array): Field[] | null {
    const fields: Field[] = [];
    let pos = 0;
    while (pos < data.length) {
        const key = readVarint(data, pos);
        if (key == null) {
            return null;
        }
        pos = key.next;
        const field = Math.floor(key.value / 8);
        const wire = key.value % 8;
        if (wire === 0) {
            const v = readVarint(data, pos);
            if (v == null) {
                return null;
            }
            pos = v.next;
            fields.push({ field, wire, number: v.value, bytes: null });
        } else if (wire === 2) {
            const len = readVarint(data, pos);
            if (len == null || len.next + len.value > data.length) {
                return null;
            }
            fields.push({ field, wire, number: 0, bytes: data.slice(len.next, len.next + len.value) });
            pos = len.next + len.value;
        } else {
            return null;
        }
    }
    return fields;
}

function textOf(field: Field | undefined): string | null {
    if (field == null || field.bytes == null) {
        return null;
    }
    return beUtf8Decode(field.bytes);
}

function hex(data: Uint8Array): string {
    return beHexEncode(data);
}

export async function run(): Promise<string> {
    // G3: Int64 round trip through json.parse and json.stringify, documented exact up to 2^63.
    const text = '{"userID":4611686018427387905,"steamId":76561197960265729,"big":9223372036854775807}';
    const parsed = json.parse(text);
    eq("int64 round trip keeps every digit", json.stringify(parsed), text);
    eq("int64 userID keeps its digits", json.stringify(parsed.userID), "4611686018427387905");
    eq("int64 max keeps its digits", json.stringify(parsed.big), "9223372036854775807");

    // SubUnsubMessage layout.
    const sub = encodeSubUnsub(1000, 0, "1000_omni_auth");
    eq("SubUnsubMessage bytes", hex(sub), "08e8071000" + "1a0e" + hex(new Uint8Array(textBytes("1000_omni_auth"))));
    const subFields = decode(sub);
    check("SubUnsubMessage decodes", subFields != null);
    if (subFields != null) {
        eq("SubUnsubMessage field count", subFields.length, 3);
        eq(
            "SubUnsubMessage field 1 is userId",
            subFields[0].field + ":" + subFields[0].wire + ":" + subFields[0].number,
            "1:0:1000"
        );
        eq("SubUnsubMessage field 2 is type SUBSCRIBE", subFields[1].field + ":" + subFields[1].number, "2:0");
        eq("SubUnsubMessage field 3 is topic", subFields[2].field + ":" + textOf(subFields[2]), "3:1000_omni_auth");
    }
    const unsub = decode(encodeSubUnsub(7, 1, "server_announcement"));
    check("UNSUBSCRIBE carries type 1", unsub != null && unsub[1].number === 1);

    // A userId above 2^53 as a varint (uint64 field).
    const bigId: number = json.parse("4611686018427387905");
    const bigBytes = varint(bigId);
    const bigBack = readVarint(new Uint8Array(bigBytes), 0);
    eq("uint64 userId varint length", bigBytes.length, 9);
    check("uint64 userId above 2^53 round trips through the varint", bigBack != null && bigBack.value === bigId);

    // PublishMessage layout.
    const publish = encodePublish("1000_omni_auth", "omni_auth", '{"gameType":"Arena","sessionId":"x"}');
    const pubFields = decode(publish);
    check("PublishMessage decodes", pubFields != null);
    if (pubFields != null) {
        eq("PublishMessage field count", pubFields.length, 3);
        eq("PublishMessage field 1 is topic", textOf(pubFields[0]), "1000_omni_auth");
        eq("PublishMessage field 2 is payloadType", textOf(pubFields[1]), "omni_auth");
        eq("PublishMessage field 3 is the JSON payload", textOf(pubFields[2]), '{"gameType":"Arena","sessionId":"x"}');
        eq("PublishMessage field numbers", pubFields.map((f) => f.field).join(","), "1,2,3");
    }

    // Malformed input is an ordinary null, never a throw.
    eq("truncated length-delimited field decodes to null", decode(new Uint8Array([0x1a, 0x05, 0x41])), null);
    eq(
        "varint overflow decodes to null",
        decode(new Uint8Array([0x08, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 1])),
        null
    );
    eq("unsupported wire type decodes to null", decode(new Uint8Array([0x0d, 1, 2, 3, 4])), null);

    // G10: the clock. Date.now() is the host wall clock; the harness offers no function to move it.
    const a = time.nowMs();
    const b = Date.now();
    check("time.nowMs follows Date.now", b >= a && b - a < 5000);
    return summarize();
}
