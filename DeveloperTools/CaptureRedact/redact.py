#!/usr/bin/env python3
"""Writes a redacted copy of a capture session folder (flows.jsonl + bodies/). The source is never modified.

  python redact.py SRC_SESSION_DIR DST_DIR     redact a session
  python redact.py --self-test                 run the built-in test on made-up records

Exit code 1 when a collected secret value is still present in the output (a leak) or the self-test fails.
"""
import base64, gzip, json, os, re, shutil, sys, tempfile, urllib.parse, zlib

SECRET_KEYS = {"key", "ticket", "token", "accesstoken", "refreshtoken", "sessionid", "session", "password", "passwd", "pass", "email",
               "authorization", "secret", "bearer", "apikey", "auth", "jwt", "cookie"}
SECRET_SUFFIXES = ("token", "ticket", "secret", "password", "passwd", "session", "key", "auth", "cookie", "jwt")
ID_KEYS = {"userid", "accountid", "steamid", "steamid64", "id64", "ownerid", "playerid", "friendid", "targetid", "senderid"}
ID_SUFFIXES = ("userid", "accountid", "steamid", "steamid64")
SECRET_HEADER_PARTS = ("auth", "token", "ticket", "session", "cookie", "key", "secret")
STEAM64 = re.compile(r"7656119\d{10}")
JWT = re.compile(r"eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]*")
BEARER = re.compile(r"(?i)bearer\s+[A-Za-z0-9._~+/=\-]{8,}")
EMAIL = re.compile(r"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")
QUERY = re.compile(r"(?i)([?&](?:userId|accountId|steamId|sessionId|key|token|ticket|accessToken|refreshToken|gameId)=)[^&\s\"]+")
LONGB64 = re.compile(r"[A-Za-z0-9+/=_\-]{120,}")
# name <sep> value in any text: JSON ("a":"b"), escaped JSON (\\"a\\":\\"b\\"), single quoted, unquoted (a = b; a: b), query strings (a=b&c=d).
KV = re.compile(r"""(?P<pre>(?P<q>\\?["']?)(?P<name>[A-Za-z][A-Za-z0-9_\-]{1,40})(?P=q)\s*[:=]\s*)"""
                r"""(?P<val>\\?"(?:[^"\\]|\\.)*?\\?"|'[^']*'|-?\d+(?![\w\-]*\s*[:=])|(?![\w\-]+\s*[:=])[^\s;,&"'}\]\\]+)""")


def norm(name):
    return re.sub(r"[_\-\s]", "", name).lower()


def is_secret_key(name):
    n = norm(name)
    if n in SECRET_KEYS:
        return True
    return n.endswith(SECRET_SUFFIXES) or (n.startswith("auth") and not n.startswith("author")) or "session" in n


def is_id_key(name):
    n = norm(name)
    return n in ID_KEYS or n.endswith(ID_SUFFIXES)


def is_secret_header(name):
    n = norm(name)
    return any(p in n for p in SECRET_HEADER_PARTS)


def _skip_value(v):
    return v == "" or "redacted" in v or v in ("true", "false", "null") or v[:1] in "{[" or re.fullmatch(r"ID\d+", v) is not None


def _bare(raw):
    return raw.strip("\\\"'")


class Redactor:
    def __init__(self):
        self.secrets = set()
        self.ids = {}

    def pseud(self, v):
        v = str(v)
        self.ids.setdefault(v, "ID%d" % (len(self.ids) + 1))
        return self.ids[v]

    def add(self, v):
        v = str(v)
        self.secrets.add(v)
        if "%" in v:
            self.secrets.add(urllib.parse.unquote(v))

    def scrub_json(self, o):
        if isinstance(o, dict):
            out = {}
            for k, v in o.items():
                if is_secret_key(k) and isinstance(v, (str, int)) and not isinstance(v, bool) and v != "":
                    self.add(v); out[k] = "<redacted:%s len=%d>" % (k, len(str(v)))
                elif is_id_key(k) and isinstance(v, (str, int)) and not isinstance(v, bool):
                    self.add(v); out[k] = self.pseud(v)
                else:
                    out[k] = self.scrub_json(v)
            return out
        if isinstance(o, list):
            return [self.scrub_json(x) for x in o]
        if isinstance(o, str) and o[:1] in "{[":
            try:
                return json.dumps(self.scrub_json(json.loads(o)), ensure_ascii=False)  # JSON nested in a string value
            except Exception:
                pass
        return o

    def _kv(self, m):
        raw = m.group("val")
        val = _bare(raw)
        name = m.group("name")
        if _skip_value(val):
            return m.group(0)
        sec, idk = is_secret_key(name), is_id_key(name)
        if not (sec or idk):
            return m.group(0)
        self.add(val)
        rep = self.pseud(val) if idk and not sec else "<redacted>"
        if raw.startswith('\\"'):
            rep = '\\"' + rep + '\\"'
        elif raw.startswith('"'):
            rep = '"' + rep + '"'
        elif raw.startswith("'"):
            rep = "'" + rep + "'"
        elif sec:
            rep = "<redacted>"
        return m.group("pre") + rep

    def scrub_str(self, b):
        for rx in (JWT, BEARER, EMAIL, STEAM64, LONGB64):
            for m in rx.findall(b):
                self.add(m)
        b = BEARER.sub("Bearer <redacted>", b)
        b = JWT.sub("<redacted-jwt>", b)
        b = EMAIL.sub("<redacted-email>", b)
        b = STEAM64.sub(lambda m: self.pseud(m.group(0)), b)
        b = QUERY.sub(lambda m: m.group(1) + "<redacted>", b)
        b = KV.sub(self._kv, b)
        b = LONGB64.sub("<redacted-long-token>", b)
        return b

    def scrub_bytes(self, b):
        return self.scrub_str(b.decode("latin-1")).encode("latin-1", "replace")

    def scrub_form(self, s):
        """k=v&k=v bodies: URL-decode before matching; secret keys and ids replaced, other values scrubbed."""
        out = []
        for k, v in urllib.parse.parse_qsl(s.strip(), keep_blank_values=True):
            if v and is_secret_key(k):
                self.add(v); v = "<redacted>"
            elif v and is_id_key(k):
                self.add(v); v = self.pseud(v)
            else:
                v = self.scrub_str(v)
            out.append(urllib.parse.quote(k, safe="") + "=" + urllib.parse.quote(v, safe="<>:"))
        return "&".join(out)

    def scrub_text(self, s):
        # Whole text as JSON first, then each CR/LF separated line, then form bodies, then the regex pass for whatever is left.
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
            elif re.fullmatch(r"[^\s{}\"']+=[^\s]*", s.strip()):
                s = self.scrub_form(s)
        return self.scrub_str(s)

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
        """Collected values still present, plus secret-looking key names that still hold a value that is not redacted."""
        blob = b""
        texts = []
        for root, _, files in os.walk(dst):
            for f in files:
                with open(os.path.join(root, f), "rb") as fh:
                    d = fh.read()
                blob += d
                texts.append(d.decode("latin-1"))
        bad = [s for s in self.secrets if len(s) >= 6 and (s.encode() in blob or base64.b64encode(s.encode()) in blob)]
        for t in texts:
            for m in KV.finditer(t):
                v = _bare(m.group("val"))
                if (is_secret_key(m.group("name")) or is_id_key(m.group("name"))) and not _skip_value(v):
                    bad.append("%s=%s" % (m.group("name"), v[:12]))
        return bad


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
                    if is_secret_header(h[0]):
                        r_.add(h[1]); hs.append([h[0], "<redacted len=%d>" % len(h[1])])
                    else:
                        hs.append([h[0], r_.scrub_text(h[1])])
                r["headers"] = hs
            if "url" in r:
                r["url"] = r_.scrub_str(r["url"])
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
        # Other shapes: snake_case and camelCase keys, JSON nested in strings, form bodies, unusual headers, unquoted text.
        extra = {
            "access_token": "ACCESSTOK-HHHH8888", "refresh_token": "REFRESHTOK-IIII9999", "session_id": "SESSIONID-JJJJ1010",
            "sessionKey": "SESSIONKEY-KKKK1111", "authTicket": "AUTHTICKET-LLLL1212", "nested": "NESTEDTOK-MMMM1313",
            "escaped": "ESCAPEDTOK-NNNN1414", "form_pw": "FORMPASS-OOOO1515", "form_sid": "FORMSID-PPPP1616", "form_rt": "FORMRT-QQQQ1717",
            "h_auth": "XAUTHTOKEN-RRRR1818", "h_sess": "XSESSTOKEN-SSSS1919", "h_tick": "XSTEAMTICKET-TTTT2020",
            "unq_tok": "UNQUOTEDTOK-UUUU2121", "unq_pw": "UNQUOTEDPW-VVVV2222", "sq": "SINGLEQ-WWWW2323", "form_mail": "formuser.fake@example.invalid",
        }
        marker.update(extra)
        e = extra
        records += [
            {"kind": "res", "seq": 6, "headers": [], "body": json.dumps({"access_token": e["access_token"], "refresh_token": e["refresh_token"], "session_id": e["session_id"],
                                                                         "sessionKey": e["sessionKey"], "authTicket": e["authTicket"]})},
            {"kind": "res", "seq": 7, "headers": [], "body": json.dumps({"data": json.dumps({"token": e["nested"], "inner": json.dumps({"ticket": e["escaped"]})})})},
            {"kind": "res", "seq": 8, "headers": [], "body": "log line {\\\"refresh_token\\\":\\\"%s\\\"} end" % e["escaped"]},
            {"kind": "req", "seq": 9, "headers": [["Content-Type", "application/x-www-form-urlencoded"]],
             "body": "sessionid=%s&refresh_token=%s&password=%s&email=%s&mode=ok" % (e["form_sid"], e["form_rt"], e["form_pw"], e["form_mail"].replace("@", "%40"))},
            {"kind": "req", "seq": 10, "url": "/a", "headers": [["X-Auth-Token", e["h_auth"]], ["X-Session-Token", e["h_sess"]], ["X-Steam-Ticket", e["h_tick"]]]},
            {"kind": "res", "seq": 11, "headers": [], "body": "debug: token = %s; password: %s; user='bob' secret='%s'" % (e["unq_tok"], e["unq_pw"], e["sq"])},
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
        # The final scan must flag a secret-looking key that still holds a value.
        probe = os.path.join(tmp, "probe"); os.makedirs(probe)
        with open(os.path.join(probe, "x.txt"), "w") as fh:
            fh.write('{"auth_ticket":"NOTREDACTED-XXXX"} and password=LEFTOVER-YYYY and "token":"<redacted>"')
        hits = Redactor().leaks(probe)
        print(("PASS" if len(hits) == 2 else "FAIL"), "final scan flags leftover secret-looking keys:", hits)
        ok = ok and len(hits) == 2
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
