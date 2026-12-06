#!/usr/bin/env python3
"""Writes a redacted copy of a capture session folder (flows.jsonl + bodies/). The source is never modified.

  python redact.py SRC_SESSION_DIR DST_DIR     redact a session
  python redact.py --self-test                 run the built-in test on made-up records

Exit code 1 when a collected secret value or a secret-looking key with a value is still present in the output (also inside
base64/gzip layers), when a gzip layer cannot be decoded, or when the self-test fails.
"""
import base64, functools, gzip, json, os, re, shutil, sys, tempfile, urllib.parse, zlib

MAX_OUT = 64 * 1024 * 1024    # total decompressed bytes allowed per body, all nested layers together
MAX_BODY = 32 * 1024 * 1024   # a body (after decoding) larger than this is not scrubbed but dropped and reported


class Oversize(Exception):
    pass


SECRET_KEYS = {"key", "ticket", "token", "accesstoken", "refreshtoken", "sessionid", "session", "password", "passwd", "pass", "email",
               "authorization", "secret", "bearer", "apikey", "auth", "jwt", "cookie", "sid", "pwd", "pw", "pin", "passphrase", "otp", "signature", "nonce"}
SECRET_SUFFIXES = ("token", "ticket", "secret", "password", "passwd", "session", "key", "auth", "cookie", "jwt", "pwd", "passphrase", "signature", "nonce", "credential", "credentials", "verifier", "hmac", "passwordhash", "authcode", "otpcode")
ID_KEYS = {"userid", "accountid", "steamid", "steamid64", "id64", "ownerid", "playerid", "friendid", "targetid", "senderid"}
ID_SUFFIXES = ("userid", "accountid", "steamid", "steamid64", "userids", "accountids", "steamids", "playerids", "friendids", "ids")
SECRET_HEADER_PARTS = ("auth", "token", "ticket", "session", "cookie", "key", "secret")
STEAM64 = re.compile(r"7656119\d{10}")
JWT = re.compile(r"eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]*")
AUTHBASIC = re.compile(r"(?i)(authorization\W{0,6})(basic|digest)\s+[A-Za-z0-9+/=_\-]{6,}")
BEARER = re.compile(r"(?i)bearer\s+[A-Za-z0-9._~+/=\-]{8,}")
EMAIL = re.compile(r"(?<![A-Za-z0-9._%+\-])[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")
QUERY = re.compile(r"(?i)([?&](?:userId|accountId|steamId|sessionId|key|token|ticket|accessToken|refreshToken|gameId)=)[^&\s\"]+")
PATHSEG = re.compile(r"(?i)(/(?:sessions?|tickets?|tokens?|keys?|auth|sid|secret|password|pwd|apikey|access_token|refresh_token)/)([^/?#\s\"'&\\]{6,})")
# "name": [scalar, scalar] for secret or id keys
ARR = re.compile(r"""(?<![A-Za-z0-9_\-])(?P<pre>(?P<q>\\?["']?)(?P<name>[A-Za-z][A-Za-z0-9_\-]{1,40})(?P=q)\s*[:=]\s*)\[(?P<items>[^\[\]{}]{0,4000})\]""")
LONGB64 = re.compile(r"[A-Za-z0-9+/=_\-]{120,}")
# name <sep> value in any text: JSON ("a":"b"), escaped JSON (\\"a\\":\\"b\\"), single quoted, unquoted (a = b; a: b), query strings (a=b&c=d).
KV = re.compile(r"""(?<![A-Za-z0-9_\-])(?P<pre>(?P<q>\\?["']?)(?P<name>[A-Za-z][A-Za-z0-9_\-]{1,40})(?P=q)\s*[:=]\s*)"""
                r"""(?P<val>\\?"(?:[^"\\]|\\.)*?\\?"|'[^']*'|-?\d+(?![\w\-]*\s*[:=])|(?![\w\-]+\s*[:=])[^\s;,&"'}\]\\]+)""")


@functools.lru_cache(maxsize=4096)
def norm(name):
    n = re.sub(r"[_\-\s]", "", name).lower()
    for tail in ("base64", "b64", "hex", "value", "string"):  # ticket_b64, tokenHex, keyValue
        if n.endswith(tail) and len(n) > len(tail):
            return n[:-len(tail)]
    return n


@functools.lru_cache(maxsize=4096)
def is_secret_key(name):
    n = norm(name)
    if n in SECRET_KEYS:
        return True
    return n.endswith(SECRET_SUFFIXES) or (n.startswith("auth") and not n.startswith("author")) or "session" in n


@functools.lru_cache(maxsize=4096)
def is_id_key(name):
    n = norm(name)
    return n in ID_KEYS or n in ("ids",) or n.endswith(ID_SUFFIXES)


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
        self.undecodable = []
        self.max_out = MAX_OUT
        self._tab = None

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
                if (is_secret_key(k) or is_id_key(k)) and isinstance(v, list) and v and all(isinstance(x, (str, int)) and not isinstance(x, bool) and x != "" for x in v):
                    out[k] = [self._scalar(k, x) for x in v]
                elif is_secret_key(k) and isinstance(v, (str, int)) and not isinstance(v, bool) and v != "":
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

    def _scalar(self, key, v):
        self.add(v)
        if is_secret_key(key):
            return "<redacted:%s len=%d>" % (key, len(str(v)))
        return self.pseud(v)

    def _arr(self, m):
        name = m.group("name")
        if not (is_secret_key(name) or is_id_key(name)):
            return m.group(0)
        items = []
        for it in m.group("items").split(","):
            v = _bare(it.strip())
            if _skip_value(v):
                items.append(it)
                continue
            self.add(v)
            rep_ = "<redacted>" if is_secret_key(name) else self.pseud(v)
            items.append(it.replace(v, rep_) if v in it else it)
        return m.group("pre") + "[" + ",".join(items) + "]"

    def _path(self, m):
        v = m.group(2)
        if _skip_value(v) or not (any(c.isdigit() for c in v) or len(v) >= 16):
            return m.group(0)
        self.add(v)
        return m.group(1) + "<redacted>"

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
        for m in AUTHBASIC.finditer(b):
            self.add(m.group(0).split()[-1])
        b = AUTHBASIC.sub(lambda m: m.group(1) + m.group(2) + " <redacted>", b)
        b = BEARER.sub("Bearer <redacted>", b)
        b = JWT.sub("<redacted-jwt>", b)
        b = EMAIL.sub("<redacted-email>", b)
        b = STEAM64.sub(lambda m: self.pseud(m.group(0)), b)
        b = QUERY.sub(lambda m: m.group(1) + "<redacted>", b)
        b = PATHSEG.sub(self._path, b)
        b = ARR.sub(self._arr, b)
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

    MULTIPART = re.compile(r"(?is)(content-disposition:\s*form-data;[^\r\n]*?\bname=(?:\"(?P<n>[^\"]*)\"|(?P<n2>[^\s;\"]+))[^\r\n]*\r?\n(?:[^\r\n]+\r?\n)*\r?\n)(?P<v>.*?)(?=\r?\n--)")

    def _part(self, m):
        n, v = m.group("n") or m.group("n2") or "", m.group("v")
        if v.strip() and (is_secret_key(n) or is_id_key(n)):
            self.add(v.strip())
            return m.group(1) + ("<redacted>" if is_secret_key(n) else self.pseud(v.strip()))
        return m.group(1) + self.scrub_str(v)

    def scrub_multipart(self, s):
        return self.MULTIPART.sub(self._part, s)

    def inflate(self, data, wbits, budget):
        """Stream-decompress with a hard cap on the output; raises Oversize beyond the budget (never holds more than budget bytes)."""
        d = zlib.decompressobj(wbits)
        out = bytearray()
        buf = data
        while True:
            chunk = d.decompress(buf, 1 << 20)
            out += chunk
            if len(out) > budget:
                raise Oversize()
            buf = d.unconsumed_tail
            if not buf:
                break
        out += d.flush()
        if len(out) > budget:
            raise Oversize()
        return bytes(out)

    def unwrap(self, data, what="body", enc=""):
        """Decode gzip/zlib layers by magic bytes (and the Content-Encoding hint). The output of all layers together is capped at max_out.
        A layer that cannot be decoded, or that exceeds the cap, is dropped or kept and reported by leaks()."""
        budget = self.max_out
        enc = (enc or "").lower()
        for _ in range(4):
            try:
                if data[:2] == b"\x1f\x8b":
                    wb = 31
                elif data[:1] == b"\x78" and data[1:2] in (b"\x01", b"\x5e", b"\x9c", b"\xda"):
                    wb = 15
                elif "deflate" in enc and _ == 0:
                    wb = -15
                else:
                    break
                try:
                    out = self.inflate(data, wb, budget)
                except Oversize:
                    raise
                except Exception:
                    part = b""
                    try:
                        d = zlib.decompressobj(wb)
                        part = d.decompress(data, 1 << 20)  # truncated stream: what decodes is scrubbed, the missing tail is not in the output
                    except Exception:
                        pass
                    if wb != 31 or not part:
                        if wb == 31:
                            self.undecodable.append(what + ": undecodable gzip layer")
                        break
                    out = part
                budget -= len(out)
                data = out
            except Oversize:
                self.undecodable.append(what + ": oversize layer (more than %d MB decompressed), dropped" % (self.max_out >> 20))
                return b"<oversize decompressed layer dropped>"
        return data

    def scrub_blob(self, data, what, enc=""):
        data = self.unwrap(data, what, enc)
        if len(data) > MAX_BODY:
            self.undecodable.append(what + ": body larger than %d MB not scrubbed, dropped" % (MAX_BODY >> 20))
            return b"<oversize body dropped>"
        try:
            return self.scrub_text(data.decode("utf-8")).encode("utf-8")
        except UnicodeDecodeError:
            return self.scrub_bytes(data)

    def scrub_text(self, s):
        if re.search(r"(?i)content-disposition:\s*form-data", s):
            s = self.scrub_multipart(s)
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

    HARD = rb"\s\"'<>,;&{}\[\]\\"
    TOK = re.compile(rb"[^" + HARD + rb"]{6,}")
    SOFT = re.compile(rb"([=:/?#]+)")

    def tables(self):
        """Lookup of every collected value (and its base64 form). Values holding a delimiter go into one alternation regex."""
        if self._tab is not None and self._tab[0] == len(self.secrets):
            return self._tab
        table, complex_ = {}, []
        for s in self.secrets:
            if len(s) < 6:
                continue
            e = s.encode("utf-8", "replace")
            table[e] = self.pseud(s).encode() if s.isdigit() else b"<redacted>"
            table[base64.b64encode(e)] = b"<redacted-b64>"
            if self.TOK.fullmatch(e) is None:
                complex_.append(e)
        rx = re.compile(b"|".join(re.escape(c) for c in sorted(complex_, key=len, reverse=True))) if complex_ else None
        self._tab = (len(self.secrets), table, rx)
        return self._tab

    def apply_secrets(self, d):
        """One linear scan: every token of d that is a collected value is replaced. No per-value rescans."""
        _, table, rx = self.tables()

        def cb(m):
            t = m.group(0)
            r = table.get(t)
            if r is not None:
                return r
            if self.SOFT.search(t):
                return b"".join(table.get(p, p) if i % 2 == 0 else p for i, p in enumerate(self.SOFT.split(t)))
            return t

        d = self.TOK.sub(cb, d)
        if rx is not None:
            d = rx.sub(b"<redacted>", d)
        return d

    def find_secrets(self, d):
        _, table, rx = self.tables()
        hits = []
        for m in self.TOK.finditer(d):
            t = m.group(0)
            if t in table:
                hits.append(t[:12])
            elif self.SOFT.search(t):
                hits += [p[:12] for p in self.SOFT.split(t) if p in table]
        if rx is not None and rx.search(d):
            hits.append(b"complex secret")
        return [h.decode("latin-1") for h in hits]

    def second_pass(self, dst):
        """Replace every collected secret still present anywhere in the output, in one linear scan per file (also inside jsonl base64 fields)."""
        for root, _, files in os.walk(dst):
            for f in files:
                p = os.path.join(root, f)
                with open(p, "rb") as fh:
                    d = fh.read()
                o = d
                if f.endswith(".jsonl"):
                    d = self._jsonl_apply(d)
                d = self.apply_secrets(d)
                if d != o:
                    with open(p, "wb") as fh:
                        fh.write(d)

    def _jsonl_apply(self, d):
        """Apply the substitutions inside base64 fields too (a secret inside bodyB64/b64 is not visible as text)."""
        out = []
        for line in d.split(b"\n"):
            try:
                r = json.loads(line)
                for k in ("bodyB64", "b64"):
                    if isinstance(r.get(k), str):
                        r[k] = base64.b64encode(self.apply_secrets(base64.b64decode(r[k]))).decode()
                line = json.dumps(r, ensure_ascii=False).encode("utf-8")
            except Exception:
                pass
            out.append(line)
        return b"\n".join(out)

    def _views(self, d, name, bad):
        """Text views of one output file: the text itself, and every decoded base64/gzip layer of the records in a jsonl file."""
        yield d
        if name.endswith(".jsonl"):
            for line in d.split(b"\n"):
                try:
                    r = json.loads(line)
                except Exception:
                    continue
                for k in ("bodyB64", "b64"):
                    if isinstance(r.get(k), str):
                        try:
                            raw = base64.b64decode(r[k])
                        except Exception:
                            bad.append("%s: invalid base64 layer" % k)
                            continue
                        raw = self.unwrap(raw, k)
                        yield raw
        elif d[:2] == b"\x1f\x8b":
            yield self.unwrap(d, name)

    def leaks(self, dst):
        """Collected values still present, plus secret-looking key names that still hold a value that is not redacted."""
        bad = []
        for root, _, files in os.walk(dst):
            for f in files:
                with open(os.path.join(root, f), "rb") as fh:
                    d = fh.read()
                for view in self._views(d, f, bad):
                    bad += self.find_secrets(view)
                    t = view.decode("latin-1")
                    for m in KV.finditer(t):
                        v = _bare(m.group("val"))
                        if (is_secret_key(m.group("name")) or is_id_key(m.group("name"))) and not _skip_value(v):
                            bad.append("%s=%s" % (m.group("name"), v[:12]))
                    for m in ARR.finditer(t):
                        if is_secret_key(m.group("name")) or is_id_key(m.group("name")):
                            bad += ["%s=[%s" % (m.group("name"), _bare(i.strip())[:12]) for i in m.group("items").split(",") if not _skip_value(_bare(i.strip()))]
                    bad += ["path-secret %s" % m.group(2)[:12] for m in PATHSEG.finditer(t) if not _skip_value(m.group(2)) and (any(c.isdigit() for c in m.group(2)) or len(m.group(2)) >= 16)]
        bad += self.undecodable
        return bad


def redact_session(src, dst, max_out=None):
    """Returns (records, secrets collected, leaked values)."""
    r_ = Redactor()
    r_.max_out = max_out or MAX_OUT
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
                raw = base64.b64decode(r["bodyB64"])
                clean = r_.scrub_blob(raw, "bodyB64 of record")
                if clean != raw and raw[:2] in (b"\x1f\x8b", b"\x78\x9c"):
                    r["bodyDecoded"] = True  # stored decompressed
                r["bodyB64"] = base64.b64encode(clean).decode()
            if "b64" in r:  # raw chunk (websocket after upgrade, non-HTTP): byte scrub only
                raw = r_.scrub_blob(base64.b64decode(r["b64"]), "b64 of record")
                r["b64"] = base64.b64encode(raw).decode(); r["size"] = len(raw)
            if "bodyFile" in r:
                name = os.path.basename(r["bodyFile"])
                p = os.path.join(src, "bodies", name)
                if os.path.exists(p):
                    with open(p, "rb") as fh:
                        data = fh.read()
                    clean = r_.scrub_blob(data, "bodies/" + name, enc)
                    with open(os.path.join(dst, "bodies", name), "wb") as fh:
                        fh.write(clean)
            for k in ("client", "pid"):
                r.pop(k, None)
            fo.write(json.dumps(r, ensure_ascii=False) + "\n"); count += 1
    r_.second_pass(dst)
    leaks = r_.leaks(dst)
    return count, len(r_.secrets), leaks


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
            {"kind": "raw", "dir": "c2s", "b64": base64.b64encode(("junk token=" + m["b64"] + " " + m["steam"]).encode()).decode(), "size": 1},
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
        # Round 2 shapes: compressed bodyB64 (with and without Content-Encoding), multipart, URL path segments, more key spellings, id arrays.
        e2 = {
            "gz_rt": "GZREFRESH-AAAA3101", "gz_cs": "GZCLIENTSECRET-BBBB3102", "gz2": "GZNOHEADER-CCCC3103", "mp_ticket": "MPTICKET-DDDD3104",
            "mp_pw": "MPPASSWORD-EEEE3105", "path_s": "PATHSESSION-FFFF3106", "path_t": "PATHTICKET-GGGG3107", "ticket_b64": "TICKETB64VAL-HHHH3108",
            "sid": "SIDVALUE-IIII3109", "pwd": "PWDVALUE-JJJJ3110", "pin": "PINVALUE-KKKK3111", "passphrase": "PASSPHRASE-LLLL3112",
            "otp": "OTPVALUE-MMMM3113", "signature": "SIGNATURE-NNNN3114", "nonce": "NONCEVALUE-OOOO3115", "id_a": "9000005678", "id_b": "9000005679",
            "id_c": "9000005680", "txt_arr": "9000005681",
        }
        marker.update(e2)
        z = e2
        gz = lambda o: base64.b64encode(gzip.compress(json.dumps(o).encode())).decode()
        mp = ("--XB\r\nContent-Disposition: form-data; name=\"ticket\"\r\n\r\n%s\r\n--XB\r\nContent-Disposition: form-data; name=\"password\"\r\n\r\n%s\r\n"
              "--XB\r\nContent-Disposition: form-data; name=\"note\"\r\n\r\nhello\r\n--XB--\r\n" % (z["mp_ticket"], z["mp_pw"]))
        records += [
            {"kind": "res", "seq": 12, "headers": [["Content-Encoding", "gzip"]], "bodyB64": gz({"refresh_token": z["gz_rt"], "clientSecret": z["gz_cs"]})},
            {"kind": "res", "seq": 13, "headers": [], "bodyB64": gz({"auth": {"token": z["gz2"]}})},
            {"kind": "req", "seq": 14, "headers": [["Content-Type", "multipart/form-data; boundary=XB"]], "body": mp},
            {"kind": "req", "seq": 15, "url": "/api/session/%s/ticket/%s/info" % (z["path_s"], z["path_t"]), "headers": []},
            {"kind": "res", "seq": 16, "headers": [], "body": json.dumps({"ticket_b64": z["ticket_b64"], "sid": z["sid"], "pwd": z["pwd"], "pin": z["pin"], "passphrase": z["passphrase"],
                                                                         "otp": z["otp"], "signature": z["signature"], "nonce": z["nonce"]})},
            {"kind": "res", "seq": 17, "headers": [], "body": json.dumps({"ids": [int(z["id_a"]), int(z["id_b"])], "accountIds": [z["id_c"]]})},
            {"kind": "res", "seq": 18, "headers": [], "body": 'text "ids":[%s] and ticket_b64=%s' % (z["txt_arr"], z["ticket_b64"])},
        ]
        # Round 3 shapes: more key names, unquoted multipart name, Authorization Basic inside body text.
        e3 = {"cred": "CREDVALUE-PPPP4101", "pw": "PWVALUE-QQQQ4102", "ver": "VERIFIER-RRRR4103", "oav": "OAUTHVER-SSSS4104", "hmac": "HMACVALUE-TTTT4105",
              "pwh": "PWHASHVAL-UUUU4106", "mpq": "MPUNQUOTED-VVVV4107", "basic": "QmFzaWNDcmVkVmFsdWVYWTQxMDg=", "authcode": "AUTHCODE-WWWW4109"}
        marker.update(e3)
        records += [
            {"kind": "res", "seq": 19, "headers": [], "body": json.dumps({"credential": e3["cred"], "credentials": {"x": 1}, "pw": e3["pw"], "verifier": e3["ver"],
                                                                         "oauth_verifier": e3["oav"], "hmac": e3["hmac"], "password_hash": e3["pwh"], "auth_code": e3["authcode"]})},
            {"kind": "req", "seq": 20, "headers": [], "body": "--B\r\nContent-Disposition: form-data; name=ticket\r\n\r\n%s\r\n--B--\r\n" % e3["mpq"]},
            {"kind": "req", "seq": 21, "headers": [], "body": "debug dump: Authorization: Basic %s end" % e3["basic"]},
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
                    fh.seek(0)
                    for view in Redactor()._views(fh.read(), f, []):  # also the decoded base64/gzip layers
                        blob += view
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
        ok = ok and perf_and_bomb_tests(tmp)
        # A gzip layer that cannot be decoded must make the run fail (exit 1), not pass silently.
        src2, dst2 = os.path.join(tmp, "src2"), os.path.join(tmp, "dst2")
        os.makedirs(src2)
        with open(os.path.join(src2, "flows.jsonl"), "w") as fh:
            fh.write(json.dumps({"kind": "res", "seq": 1, "headers": [], "bodyB64": base64.b64encode(b"\x1f\x8b\x08\x00garbage-not-gzip refresh_token=ZZZZZZ").decode()}) + "\n")
        _, _, bad = redact_session(src2, dst2)
        print(("PASS" if bad else "FAIL"), "undecodable gzip layer is reported as a leak:", bad)
        ok = ok and bool(bad)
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


def perf_and_bomb_tests(tmp):
    import time, tracemalloc, random
    ok = True

    def check(cond, what):
        nonlocal ok
        print("PASS" if cond else "FAIL", what)
        ok = ok and cond

    def session(name, records, bodies=None):
        src, dst = os.path.join(tmp, name + "-src"), os.path.join(tmp, name + "-dst")
        os.makedirs(os.path.join(src, "bodies"))
        with open(os.path.join(src, "flows.jsonl"), "w", encoding="utf-8") as fh:
            for r in records:
                fh.write(json.dumps(r) + "\n")
        for n, d in (bodies or {}).items():
            with open(os.path.join(src, "bodies", n), "wb") as fh:
                fh.write(d)
        return src, dst

    def run(name, records, bodies=None, max_out=None, trace=False):
        src, dst = session(name, records, bodies)
        t = time.time()
        if trace:
            tracemalloc.start()
        res = redact_session(src, dst, max_out)
        peak = 0
        if trace:
            peak = tracemalloc.get_traced_memory()[1]
            tracemalloc.stop()
        return res, time.time() - t, peak, dst

    def gz_zeros(total, level=1, prefix=b"", pad=0):
        c = zlib.compressobj(level, zlib.DEFLATED, 31)
        out = bytearray(c.compress(prefix))
        z = bytes(1 << 20)
        for _ in range(total >> 20):
            out += c.compress(z)
        out += c.flush()
        return bytes(out) + bytes(pad)

    # decompression bomb: ~1 MB gzip that expands to 1 GB
    bomb = gz_zeros(1 << 30, level=9)
    (n, _, leaks), secs, peak, dst = run("bomb", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": base64.b64encode(bomb).decode()}], trace=True)
    check(len(bomb) < 2 << 20 and any("oversize" in x for x in leaks) and secs < 30 and peak < 300 << 20,
          "gzip bomb (%d KB -> 1 GB) is capped and reported: %.1f s, peak %d MB" % (len(bomb) >> 10, secs, peak >> 20))
    (n, _, leaks), secs, peak, dst = run("bombf", [{"kind": "res", "seq": 1, "headers": [["Content-Encoding", "gzip"]], "bodyFile": "bodies/b.bin"}], {"b.bin": bomb}, trace=True)
    check(any("oversize" in x for x in leaks) and secs < 30 and peak < 300 << 20, "gzip bomb in a body file is capped and reported: %.1f s, peak %d MB" % (secs, peak >> 20))
    # nested: the outer layer decodes to a gzip layer followed by padding; the total over both layers exceeds the cap
    inner = gz_zeros(5 << 20, pad=4 << 20)
    outer = gzip.compress(inner)
    (n, _, leaks), secs, peak, dst = run("nest", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": base64.b64encode(outer).decode()}], max_out=8 << 20)
    check(any("oversize" in x for x in leaks) and secs < 30, "nested gzip layers share one cap (8 MB test cap): %.1f s" % secs)
    (n, _, leaks), secs, peak, dst = run("smallgz", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": base64.b64encode(gzip.compress(b'{"token":"SMALLGZTOKEN-1234"}')).decode()}])
    check(not leaks, "a normal gzip body is not affected by the cap")

    # 20,000 small records
    recs = []
    for i in range(20000):
        recs.append({"kind": "req" if i % 2 == 0 else "res", "seq": i, "url": "/v1/item/%d?x=%d" % (i, i), "headers": [["Authorization", "Bearer TOK%06dXYZABC" % i], ["Host", "h.test"]],
                     "body": json.dumps({"sessionID": "SESS%08dAAAA" % i, "userId": 9100000000 + i, "name": "item%d" % i, "email": "u%d@example.invalid" % i})})
    (n, secrets, leaks), secs, peak, dst = run("many", recs)
    check(n == 20000 and not leaks and secs < 20, "20000 records: %.1f s, %d secrets collected, no leaks" % (secs, secrets))

    # 6 MB single JSON string and 8 MB body file, with long base64-like runs, many 'eyJ', 'a@' and quote-heavy text
    rnd = random.Random(7)
    alpha = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
    run6 = "".join(rnd.choice(alpha) for _ in range(1 << 16))
    big = ("eyJ" + run6) * 46 + "a@" * 20000 + ' "key": ' * 5000 + "x" * 100
    body = json.dumps({"data": big[:6 << 20], "token": "BIGTOKENVALUE-1234"})
    (n, _, leaks), secs, peak, dst = run("big6", [{"kind": "res", "seq": 1, "headers": [], "body": body}])
    check(not leaks and secs < 60, "6 MB single JSON string body: %.1f s" % secs)
    filetext = ("line password=SECRETPW%d and text with \"quotes\" and a=b&c=d " % 1) * 20000
    filetext = (filetext + run6 * 100)[:8 << 20]
    (n, _, leaks), secs, peak, dst = run("file8", [{"kind": "res", "seq": 1, "headers": [], "bodyFile": "bodies/f.txt"}], {"f.txt": filetext.encode()})
    check(not leaks and secs < 60, "8 MB body file: %.1f s" % secs)
    return ok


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
