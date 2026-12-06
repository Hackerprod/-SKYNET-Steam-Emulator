// Codec of the RealTimeMessaging messages with real 64-bit values. The ids are produced at run time (json.parse of an
// integer token beyond 2^53 gives an exact Int64, BigInt parses text), never written as number literals.
import { enc, json, store } from "../../../framework/backend";
import {
    decodePublish,
    decodeSubUnsub,
    encodePublish,
    encodeSubUnsub,
    readVarint,
    SUBSCRIBE,
    UNSUBSCRIBE,
    writeVarint
} from "../../../battlerite/modules/protobuf";
import { check, eq, must, summarize } from "../lib/check";

function hex(bytes: Uint8Array): string {
    return enc.hex(bytes);
}

function bytesOf(values: number[]): Uint8Array {
    return new Uint8Array(values);
}

function topicHex(topic: string): string {
    return hex(enc.utf8(topic));
}

export async function run(): Promise<string> {
    // An Int64 that a double cannot hold: 2^62 + 1.
    const runtimeInt64: number = json.parse("4611686018427387905");
    const id: bigint = BigInt(runtimeInt64);
    eq("the runtime integer keeps its digits", json.stringify(runtimeInt64), "4611686018427387905");
    eq("BigInt of the runtime integer is exact", String(id), "4611686018427387905");

    // Varint of 2^62 + 1: nine bytes, 0x81 then seven 0x80 then 0x40.
    const out: number[] = [];
    writeVarint(out, id);
    eq("varint bytes of 2^62 + 1", hex(bytesOf(out)), "818080808080808040");
    const back = must(readVarint(bytesOf(out), 0));
    eq("varint round trip is exact", String(back.value), "4611686018427387905");
    eq("varint read consumed nine bytes", back.next, 9);

    // The largest uint64 (text parsed at run time).
    const maxId = BigInt("18446744073709551615");
    const maxOut: number[] = [];
    writeVarint(maxOut, maxId);
    eq("varint bytes of 2^64 - 1", hex(bytesOf(maxOut)), "ffffffffffffffffff01");
    eq("varint of 2^64 - 1 round trips", String(must(readVarint(bytesOf(maxOut), 0)).value), "18446744073709551615");
    check(
        "a varint above 2^64 - 1 is refused",
        readVarint(bytesOf([255, 255, 255, 255, 255, 255, 255, 255, 255, 2]), 0) == null
    );
    check(
        "an eleven byte varint is refused",
        readVarint(bytesOf([128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 1]), 0) == null
    );
    check("a truncated varint is refused", readVarint(bytesOf([128, 128]), 0) == null);

    // SubUnsubMessage with the Int64 user id.
    const topic = "4611686018427387905_omni_auth";
    const sub = encodeSubUnsub({ userId: id, type: SUBSCRIBE, topic: topic });
    eq("SubUnsubMessage bytes", hex(sub), "08818080808080808040" + "1000" + "1a1d" + topicHex(topic));
    const decoded = must(decodeSubUnsub(sub));
    eq("SubUnsubMessage user id round trip", String(decoded.userId), "4611686018427387905");
    check("the decoded id equals BigInt of the runtime integer", decoded.userId === id);
    eq("SubUnsubMessage type", decoded.type, SUBSCRIBE);
    eq("SubUnsubMessage topic", decoded.topic, topic);
    const decodedMax = must(
        decodeSubUnsub(encodeSubUnsub({ userId: maxId, type: UNSUBSCRIBE, topic: "server_announcement" }))
    );
    eq("uint64 maximum user id round trip", String(decodedMax.userId), "18446744073709551615");
    eq("UNSUBSCRIBE type", decodedMax.type, UNSUBSCRIBE);

    // The layout agrees with the slice 0 probe (userId 1000, SUBSCRIBE).
    eq(
        "SubUnsubMessage layout of a small id",
        hex(encodeSubUnsub({ userId: BigInt("1000"), type: SUBSCRIBE, topic: "1000_omni_auth" })),
        "08e8071000" + "1a0e" + topicHex("1000_omni_auth")
    );

    // An Int64 through the store keeps every bit too.
    store.put("t", "x", { id: runtimeInt64 });
    const stored = store.get("t", "x");
    check("an Int64 survives the store", BigInt(stored.id) === id);

    // PublishMessage.
    const payload = '{"gameType":3,"sessionId":"X"}';
    const pub = encodePublish({ topic: "1000_omni_auth", payloadType: "omni_auth", payload: enc.utf8(payload) });
    eq(
        "PublishMessage bytes",
        hex(pub),
        "0a0e" +
            topicHex("1000_omni_auth") +
            "1209" +
            topicHex("omni_auth") +
            "1a" +
            hex(bytesOf([enc.utf8(payload).length])) +
            hex(enc.utf8(payload))
    );
    const pubBack = must(decodePublish(pub));
    eq("PublishMessage topic", pubBack.topic, "1000_omni_auth");
    eq("PublishMessage payload type", pubBack.payloadType, "omni_auth");
    eq("PublishMessage payload", must(enc.utf8Text(pubBack.payload)), payload);

    // Unknown fields are skipped (ignore policy): varint 9, fixed64 10, length-delimited 11, fixed32 12.
    const extra: number[] = [];
    for (let i = 0; i < sub.length; i++) {
        extra.push(sub[i]);
    }
    for (const b of [0x48, 0x07, 0x51, 1, 2, 3, 4, 5, 6, 7, 8, 0x5a, 0x02, 0x41, 0x42, 0x65, 1, 2, 3, 4]) {
        extra.push(b);
    }
    const withExtra = must(decodeSubUnsub(bytesOf(extra)));
    eq("unknown fields are ignored", String(withExtra.userId) + withExtra.topic, "4611686018427387905" + topic);
    const emptyDecoded = must(decodeSubUnsub(bytesOf([])));
    eq(
        "an empty message has the defaults",
        String(emptyDecoded.userId) + ":" + emptyDecoded.type + ":" + emptyDecoded.topic,
        "0:0:"
    );
    const lastWins = must(decodeSubUnsub(bytesOf([0x08, 5, 0x08, 6])));
    eq("a repeated field keeps the last value", String(lastWins.userId), "6");
    const unknownEnum = must(decodeSubUnsub(bytesOf([0x08, 1, 0x10, 7])));
    eq("an unknown enum value is delivered as it is", unknownEnum.type, 7);
    const hugeEnum = must(decodeSubUnsub(bytesOf([0x08, 1, 0x10, 255, 255, 255, 255, 255, 255, 255, 255, 255, 1])));
    eq("an enum above Int32 is reported as -1", hugeEnum.type, -1);

    // Malformed input is an ordinary null, never a throw.
    check("truncated length-delimited field", decodeSubUnsub(bytesOf([0x1a, 0x05, 0x41])) == null);
    check("truncated varint field", decodeSubUnsub(bytesOf([0x08, 0x80])) == null);
    check("varint overflow", decodeSubUnsub(bytesOf([0x08, 255, 255, 255, 255, 255, 255, 255, 255, 255, 2])) == null);
    check("group wire type 3", decodeSubUnsub(bytesOf([0x0b])) == null);
    check("group wire type 4", decodeSubUnsub(bytesOf([0x0c])) == null);
    check("wire type 6", decodeSubUnsub(bytesOf([0x0e])) == null);
    check("field number 0", decodeSubUnsub(bytesOf([0x00, 0x01])) == null);
    check("fixed64 cut short", decodeSubUnsub(bytesOf([0x09, 1, 2, 3])) == null);
    check("wrong wire type for the user id", decodeSubUnsub(bytesOf([0x0a, 0x01, 0x01])) == null);
    check("wrong wire type for the topic", decodeSubUnsub(bytesOf([0x18, 0x01])) == null);
    check("topic that is not UTF-8", decodeSubUnsub(bytesOf([0x1a, 0x02, 0xc3, 0x28])) == null);
    const longTopic = new Uint8Array(3 + 300);
    longTopic[0] = 0x1a;
    longTopic[1] = 0xac;
    longTopic[2] = 0x02;
    for (let i = 3; i < longTopic.length; i++) {
        longTopic[i] = 0x61;
    }
    check("topic over the cap", decodeSubUnsub(longTopic) == null);
    check(
        "length above the data",
        decodeSubUnsub(bytesOf([0x1a, 255, 255, 255, 255, 255, 255, 255, 255, 127])) == null
    );
    check("PublishMessage with a varint topic", decodePublish(bytesOf([0x08, 0x01])) == null);
    check("PublishMessage truncated", decodePublish(bytesOf([0x0a, 0x09, 0x41])) == null);
    return summarize();
}
