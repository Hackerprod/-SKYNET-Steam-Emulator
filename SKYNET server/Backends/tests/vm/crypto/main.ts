import { crypto, enc, jwt, time } from "../../../framework/backend";
import { check, eq, must, summarize } from "../lib/check";

const RFC7515_KEY = "AyM1SysPpbyDfgZld3umj1qzKObwVMkoqQ-EstJQLr_T-1qS0gZH75aKtMN3Yj0iPS4hcgUuTwjAzZr1Z9CAow";
const RFC7515_TOKEN =
    "eyJ0eXAiOiJKV1QiLA0KICJhbGciOiJIUzI1NiJ9.eyJpc3MiOiJqb2UiLA0KICJleHAiOjEzMDA4MTkzODAsDQogImh0dHA6Ly9leGFtcGxlLmNvbS9pc19yb290Ijp0cnVlfQ.dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
const JWTIO_TOKEN =
    "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIiwibmFtZSI6IkpvaG4gRG9lIiwiaWF0IjoxNTE2MjM5MDIyfQ.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";

export async function run(): Promise<string> {
    // Hashes
    eq(
        "sha256 abc",
        enc.hex(crypto.sha256(enc.utf8("abc"))),
        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
    );
    eq(
        "hmac-sha256 RFC 4231 case 2",
        enc.hex(crypto.hmacSha256(enc.utf8("Jefe"), enc.utf8("what do ya want for nothing?"))),
        "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"
    );

    // Encodings
    eq("utf8 round trip", must(enc.utf8Text(enc.utf8("héllo"))), "héllo");
    eq("base64 Man", enc.base64(enc.utf8("Man")), "TWFu");
    eq("base64 padding", enc.base64(enc.utf8("Ma")), "TWE=");
    eq("fromBase64 padded", must(enc.utf8Text(must(enc.fromBase64("TWE=")))), "Ma");
    eq("fromBase64 unpadded", must(enc.utf8Text(must(enc.fromBase64("TWE")))), "Ma");
    const odd = must(enc.fromHex("fbff3e"));
    eq("base64 standard alphabet", enc.base64(odd), "+/8+");
    eq("base64Url alphabet", enc.base64Url(odd), "-_8-");
    eq("base64Url has no padding", enc.base64Url(enc.utf8("Ma")), "TWE");
    eq("fromBase64 accepts url alphabet", enc.hex(must(enc.fromBase64("-_8-"))), "fbff3e");
    eq("hex round trip", enc.hex(must(enc.fromHex("00ff10"))), "00ff10");

    // Invalid input is a null result, not a failure
    check("fromBase64 of garbage is null", enc.fromBase64("!!!") == null);
    check("fromBase64 of a dangling character is null", enc.fromBase64("A") == null);
    check("fromHex of non-hex is null", enc.fromHex("zz") == null);
    check("fromHex of an odd length is null", enc.fromHex("abc") == null);
    check("utf8Text of invalid UTF-8 is null", enc.utf8Text(must(enc.fromHex("c328"))) == null);
    check("rsaEncrypt with a bad key is null", crypto.rsaEncrypt("not a pem", enc.utf8("x")) == null);

    // Random
    const id = crypto.randomId(22);
    eq("randomId length", id.length, 22);
    let alphabetOk = true;
    for (let i = 0; i < id.length; i++) {
        const c = id.charCodeAt(i);
        if (!((c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122))) {
            alphabetOk = false;
        }
    }
    check("randomId alphabet", alphabetOk, id);
    check("randomId differs", crypto.randomId(22) !== id);
    eq("randomBytes length", crypto.randomBytes(16).length, 16);
    const uuid = crypto.uuid();
    eq("uuid length", uuid.length, 36);
    eq("uuid version nibble", uuid.charAt(14), "4");
    check("uuid variant nibble", "89ab".includes(uuid.charAt(19)), uuid);
    check(
        "uuid dashes",
        uuid.charAt(8) === "-" && uuid.charAt(13) === "-" && uuid.charAt(18) === "-" && uuid.charAt(23) === "-"
    );

    // JWT
    const secret = enc.utf8("your-256-bit-secret");
    const signed = jwt.signHs256({ sub: "1234567890", name: "John Doe", iat: 1516239022 }, secret);
    eq("jwt sign matches known vector", signed, JWTIO_TOKEN);
    const claims = jwt.verifyHs256(JWTIO_TOKEN, secret, false);
    eq("jwt verify claims", claims, { sub: "1234567890", name: "John Doe", iat: 1516239022 });
    check("jwt wrong secret", jwt.verifyHs256(JWTIO_TOKEN, enc.utf8("other")) == null);
    const parts = JWTIO_TOKEN.split(".");
    check("jwt tampered payload", jwt.verifyHs256(`${parts[0]}.${parts[1]}A.${parts[2]}`, secret) == null);
    check("jwt tampered signature", jwt.verifyHs256(`${parts[0]}.${parts[1]}.${parts[2]}A`, secret) == null);
    check("jwt malformed", jwt.verifyHs256("not-a-token", secret) == null);
    check("jwt bad characters", jwt.verifyHs256("a b.c d.e f", secret) == null);
    check("jwt empty part", jwt.verifyHs256("a..c", secret) == null);
    const decoded = jwt.decode(JWTIO_TOKEN);
    eq("jwt decode header", decoded.header, { alg: "HS256", typ: "JWT" });
    eq("jwt decode payload name", decoded.payload.name, "John Doe");
    check("jwt decode garbage", jwt.decode("x.y.z") == null);
    check("jwt decode of parts that are base64url but not UTF-8", jwt.decode("wyg.wyg.wyg") == null);
    check("jwt decode of parts that are not JSON", jwt.decode("YWJj.YWJj.YWJj") == null);

    const rfcKey = must(enc.fromBase64(RFC7515_KEY));
    const rfcClaims = jwt.verifyHs256(RFC7515_TOKEN, rfcKey, false);
    check("jwt RFC 7515 A.1 verifies", rfcClaims != null);
    eq("jwt RFC 7515 A.1 claims", rfcClaims.iss, "joe");
    check("jwt RFC 7515 A.1 expired by default", jwt.verifyHs256(RFC7515_TOKEN, rfcKey) == null);

    const now = time.nowSec();
    const fresh = jwt.signHs256({ key: "k", iat: now, exp: now + 60 }, secret);
    eq("jwt fresh token verifies", jwt.verifyHs256(fresh, secret).key, "k");
    const old = jwt.signHs256({ key: "k", iat: now - 100, exp: now - 10 }, secret);
    check("jwt expired token rejected", jwt.verifyHs256(old, secret) == null);
    eq("jwt expired token accepted without expiry check", jwt.verifyHs256(old, secret, false).key, "k");
    const parts2 = fresh.split(".");
    eq(
        "jwt header part is the compact form",
        must(enc.utf8Text(must(enc.fromBase64(parts2[0])))),
        '{"alg":"HS256","typ":"JWT"}'
    );
    eq(
        "jwt claims keep insertion order",
        must(enc.utf8Text(must(enc.fromBase64(parts2[1])))),
        `{"key":"k","iat":${now},"exp":${now + 60}}`
    );

    // RSA round trip with a key generated by the harness
    const pair = beTestRsaKeyPair();
    const message = enc.utf8("secret-32-bytes-secret-32-bytes!!");
    const c1 = must(crypto.rsaEncrypt(pair.publicPem, message, "pkcs1"));
    eq(
        "rsa pkcs1 round trip",
        must(enc.utf8Text(beTestRsaDecrypt(pair.privatePem, c1, "pkcs1"))),
        "secret-32-bytes-secret-32-bytes!!"
    );
    const c2 = must(crypto.rsaEncrypt(pair.publicPem, enc.utf8("oaep message"), "oaep"));
    eq("rsa oaep round trip", must(enc.utf8Text(beTestRsaDecrypt(pair.privatePem, c2, "oaep"))), "oaep message");
    const c3 = must(crypto.rsaEncrypt(pair.publicPem, enc.utf8("x")));
    eq("rsa default padding is pkcs1", must(enc.utf8Text(beTestRsaDecrypt(pair.privatePem, c3, "pkcs1"))), "x");

    // Time
    check("time.nowMs is current", time.nowMs() > 1700000000000);
    eq("time.iso", time.iso(Number("1781918434515")), "2026-06-20T01:20:34.515Z");
    eq("time.isoNow shape", time.isoNow().length, 24);

    return summarize();
}
