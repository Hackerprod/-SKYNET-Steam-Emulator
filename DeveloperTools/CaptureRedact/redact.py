#!/usr/bin/env python3
"""Writes a redacted copy of a capture session folder (flows.jsonl + bodies/). The source is never modified.

  python redact.py SRC_SESSION_DIR DST_DIR     redact a session
  python redact.py --self-test                 run the built-in test on made-up records

Exit code 1 when a collected secret value is still present in the output (a leak) or the self-test fails.
"""
import base64, gzip, json, os, re, shutil, sys, tempfile, zlib

SECRET_KEYS = {"key", "ticket", "token", "accesstoken", "refreshtoken", "sessionid", "session", "password", "email",
               "authorization", "secret", "bearer", "apikey", "auth", "jwt", "cookie"}
ID_KEYS = {"userid", "accountid", "steamid", "steamid64", "id64", "ownerid", "playerid", "friendid", "targetid", "senderid"}
SECRET_HEADERS = {"authorization", "proxy-authorization", "cookie", "set-cookie", "x-api-key"}
STEAM64 = re.compile(rb"7656119\d{10}")
JWT = re.compile(rb"eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]*")
BEARER = re.compile(rb"(?i)bearer\s+[A-Za-z0-9._~+/=\-]{8,}")
EMAIL = re.compile(rb"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")
QUERY = re.compile(rb"(?i)([?&](?:userId|accountId|steamId|sessionId|key|token|ticket|accessToken|refreshToken|gameId)=)[^&\s\"]+")
LONGB64 = re.compile(rb"[A-Za-z0-9+/=_\-]{120,}")
# "name": "value" or "name": 123 anywhere in text, for bodies that are not one valid JSON document
# (CR-separated records, concatenated documents, truncated bodies).
_names = "|".join(sorted(SECRET_KEYS | ID_KEYS, key=len, reverse=True))
KV = re.compile(rb'(?i)("(?:' + _names.encode() + rb')"\s*:\s*)("(?:[^"\\]|\\.)*"|-?\d+)')
ID_NAMES = {k.encode() for k in ID_KEYS}


class Redactor:
    def __init__(self):
        self.secrets = set()
        self.ids = {}

    def pseud(self, v):
        v = str(v)
        self.ids.setdefault(v, "ID%d" % (len(self.ids) + 1))
        return self.ids[v]

    def scrub_json(self, o):
        if isinstance(o, dict):
            out = {}
            for k, v in o.items():
                lk = k.lower()
                if lk in SECRET_KEYS and isinstance(v, (str, int)) and not isinstance(v, bool) and v != "":
                    self.secrets.add(str(v)); out[k] = "<redacted:%s len=%d>" % (k, len(str(v)))
                elif lk in ID_KEYS and isinstance(v, (str, int)) and not isinstance(v, bool):
                    self.secrets.add(str(v)); out[k] = self.pseud(v)
                else:
                    out[k] = self.scrub_json(v)
            return out
        if isinstance(o, list):
            return [self.scrub_json(x) for x in o]
        return o

    def _kv(self, m):
        raw = m.group(2)
        val = raw.strip(b'"').decode("utf-8", "replace")
        name = m.group(1).split(b'"')[1].lower()
        if val == "":
            return m.group(0)
        self.secrets.add(val)
        if name in ID_NAMES:
            rep = self.pseud(val)
            return m.group(1) + (rep.encode() if not raw.startswith(b'"') else b'"' + rep.encode() + b'"')
        return m.group(1) + b'"<redacted>"'

    def scrub_bytes(self, b):
        for rx in (JWT, BEARER, EMAIL, STEAM64, LONGB64):
            for m in rx.findall(b):
                self.secrets.add(m.decode("latin-1"))
        b = BEARER.sub(b"Bearer <redacted>", b)
        b = JWT.sub(b"<redacted-jwt>", b)
        b = EMAIL.sub(b"<redacted-email>", b)
        b = STEAM64.sub(lambda m: self.pseud(m.group(0).decode()).encode(), b)
        b = QUERY.sub(lambda m: m.group(1) + b"<redacted>", b)
        b = KV.sub(self._kv, b)
        b = LONGB64.sub(b"<redacted-long-token>", b)
        return b

    def scrub_text(self, s):
        # Whole text as JSON first, then each CR/LF separated line, then the byte/regex pass for whatever is left.
        try:
            s = json.dumps(self.scrub_json(json.loads(s)), ensure_ascii=False)
        except Exception:
            parts = re.split(r"(\r\n|\r|\n)", s)
            if len(parts) > 1:
                done = []
                for p in parts:
                    try:
                        done.append(json.dumps(self.scrub_json(json.loads(p)), ensure_ascii=False) if p.strip() and p not in "\r\n" else p)
                    except Exception:
                        done.append(p)
                s = "".join(done)
        return self.scrub_bytes(s.encode("utf-8", "replace")).decode("utf-8", "replace")

    def second_pass(self, dst):
        """Replace every collected secret still present anywhere in the output (longest first). Digit strings only as whole numbers."""
        subs = []
        for s in sorted((x for x in self.secrets if len(x) >= 6), key=len, reverse=True):
            if s.isdigit():
                subs.append((re.compile(rb"(?<!\d)" + re.escape(s.encode()) + rb"(?!\d)"), self.pseud(s).encode()))
            else:
                subs.append((re.compile(re.escape(s.encode())), b"<redacted>"))
            subs.append((re.compile(re.escape(base64.b64encode(s.encode()))), b"<redacted-b64>"))
        for root, _, files in os.walk(dst):
            for f in files:
                p = os.path.join(root, f)
                with open(p, "rb") as fh:
                    d = fh.read()
                o = d
                for rx, rep in subs:
                    d = rx.sub(rep, d)
                if d != o:
                    with open(p, "wb") as fh:
                        fh.write(d)

    def leaks(self, dst):
        blob = b""
        for root, _, files in os.walk(dst):
            for f in files:
                with open(os.path.join(root, f), "rb") as fh:
                    blob += fh.read()
        return [s for s in self.secrets if len(s) >= 6 and (s.encode() in blob or base64.b64encode(s.encode()) in blob)]


def decode_body(data, enc):
    enc = (enc or "").lower()
    try:
        if "gzip" in enc:
            return gzip.decompress(data)
        if "deflate" in enc:
            return zlib.decompress(data)
    except Exception:
        pass
    return data


def redact_session(src, dst):
    """Returns (records, secrets collected, leaked values)."""
    r_ = Redactor()
    os.makedirs(os.path.join(dst, "bodies"), exist_ok=True)
    count = 0
    with open(os.path.join(src, "flows.jsonl"), encoding="utf-8") as fi, open(os.path.join(dst, "flows.jsonl"), "w", encoding="utf-8") as fo:
        for line in fi:
            if not line.strip():
                continue
            r = json.loads(line)
            enc = ""
            if "headers" in r:
                hs = []
                for h in r["headers"]:
                    if h[0].lower() == "content-encoding":
                        enc = h[1]
                    if h[0].lower() in SECRET_HEADERS:
                        r_.secrets.add(h[1]); hs.append([h[0], "<redacted len=%d>" % len(h[1])])
                    else:
                        hs.append([h[0], r_.scrub_text(h[1])])
                r["headers"] = hs
            if "url" in r:
                r["url"] = r_.scrub_bytes(r["url"].encode()).decode()
            if "body" in r:
                r["body"] = r_.scrub_text(r["body"])
            if "bodyB64" in r:
                r["bodyB64"] = base64.b64encode(r_.scrub_bytes(base64.b64decode(r["bodyB64"]))).decode()
            if "b64" in r:  # raw chunk (websocket after upgrade, non-HTTP): byte scrub only
                raw = r_.scrub_bytes(base64.b64decode(r["b64"]))
                r["b64"] = base64.b64encode(raw).decode(); r["size"] = len(raw)
            if "bodyFile" in r:
                name = os.path.basename(r["bodyFile"])
                p = os.path.join(src, "bodies", name)
                if os.path.exists(p):
                    with open(p, "rb") as fh:
                        data = decode_body(fh.read(), enc)
                    try:
                        clean = r_.scrub_text(data.decode("utf-8")).encode("utf-8")
                    except UnicodeDecodeError:
                        clean = r_.scrub_bytes(data)
                    with open(os.path.join(dst, "bodies", name), "wb") as fh:
                        fh.write(clean)
            for k in ("client", "pid"):
                r.pop(k, None)
            fo.write(json.dumps(r, ensure_ascii=False) + "\n"); count += 1
    r_.second_pass(dst)
    return count, len(r_.secrets), r_.leaks(dst)


def self_test():
    """Made-up records only. Every marker below must be gone from the output."""
    tmp = tempfile.mkdtemp(prefix="redact-selftest-")
    try:
        src, dst = os.path.join(tmp, "src"), os.path.join(tmp, "dst")
        os.makedirs(os.path.join(src, "bodies"))
        marker = {
            "session": "SESSIONTOKEN-AAAA1111", "refresh": "REFRESHTOKEN-BBBB2222", "ticket": "TICKETVALUE-CCCC3333",
            "jwt": "eyJhbGciOiJub25lIn0.eyJzdWIiOiJmYWtlIn0.c2lnbmF0dXJl", "steam": "76561190000012345", "uid": "9000001234",
            "mail": "nobody.fake@example.invalid", "q": "QUERYSECRET-DDDD4444", "cookie": "COOKIEVALUE-EEEE5555", "bearer": "BEARERVALUE-FFFF6666",
            "b64": "RAWSECRET-GGGG7777",
        }
        m = marker
        # CR-separated login records (not one JSON document): the case that used to leak.
        cr_body = ('{"sessionID":"%s","userId":%s}\r{"refreshToken":"%s","userId":%s}\r{"ok":true}' % (m["session"], m["uid"], m["refresh"], m["uid"]))
        records = [
            {"kind": "req", "seq": 1, "method": "POST", "url": "/login?token=%s&userId=%s" % (m["q"], m["uid"]), "client": "1.2.3.4:5", "pid": 7,
             "headers": [["Authorization", "Bearer " + m["bearer"]], ["Cookie", "sid=" + m["cookie"]], ["Content-Type", "application/json"]],
             "body": cr_body},
            {"kind": "res", "seq": 2, "headers": [["Set-Cookie", "sid=" + m["cookie"]]],
             "body": json.dumps({"ticket": m["ticket"], "jwt": m["jwt"], "owner": {"steamID": m["steam"], "email": m["mail"]}, "list": [{"accountId": m["uid"]}]})},
            {"kind": "res", "seq": 3, "headers": [], "body": "plain text with %s and %s and %s inside, id=%s" % (m["steam"], m["mail"], m["jwt"], m["steam"])},
            {"kind": "raw", "dir": "c2s", "b64": base64.b64encode(("junk " + m["b64"] + " " + m["steam"]).encode()).decode(), "size": 1},
            {"kind": "res", "seq": 4, "headers": [["Content-Encoding", "gzip"]], "bodyFile": "bodies/b4.bin"},
            {"kind": "req", "seq": 5, "headers": [], "url": "/x", "body": '{"sessionID":"%s","note":"truncated body' % m["session"]},
        ]
        with open(os.path.join(src, "flows.jsonl"), "w", encoding="utf-8") as fh:
            for r in records:
                fh.write(json.dumps(r) + "\n")
        with open(os.path.join(src, "bodies", "b4.bin"), "wb") as fh:
            fh.write(gzip.compress(('{"token":"%s"}\n{"userId":%s,"mail":"%s"}' % (m["ticket"] + "-sidecar", m["uid"], m["mail"])).encode()))
        count, secrets, leaks = redact_session(src, dst)
        blob = b""
        for root, _, files in os.walk(dst):
            for f in files:
                with open(os.path.join(root, f), "rb") as fh:
                    blob += fh.read()
        ok = True
        for name, value in list(marker.items()) + [("ticket-sidecar", m["ticket"] + "-sidecar")]:
            present = value.encode() in blob or base64.b64encode(value.encode()) in blob
            print(("FAIL" if present else "PASS"), "does not survive:", name)
            ok = ok and not present
        for tail in ("jwt payload", "jwt signature"):
            part = m["jwt"].split(".")[1 if tail == "jwt payload" else 2]
            present = part.encode() in blob
            print(("FAIL" if present else "PASS"), "does not survive:", tail)
            ok = ok and not present
        print(("PASS" if count == len(records) and not leaks else "FAIL"), "records %d, secrets collected %d, leaks reported %d" % (count, secrets, len(leaks)))
        ok = ok and count == len(records) and not leaks
        print("self-test:", "OK" if ok else "FAILED")
        return ok
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def main(argv):
    if argv[1:] == ["--self-test"]:
        return 0 if self_test() else 1
    if len(argv) != 3:
        print(__doc__)
        return 2
    count, secrets, leaks = redact_session(argv[1], argv[2])
    print("records", count, "secrets collected", secrets, "LEAKS", len(leaks))
    return 1 if leaks else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
