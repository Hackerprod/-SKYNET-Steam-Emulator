#!/usr/bin/env python3
"""Writes a redacted copy of a capture session folder (flows.jsonl + bodies/). The source is never modified.

  python redact.py SRC_SESSION_DIR DST_DIR     redact a session
  python redact.py --self-test                 run the built-in test on made-up records

Exit code 1 when a collected secret value or a secret-looking key with a value is still present in the output (also inside
base64/gzip layers), when a gzip layer cannot be decoded, or when the self-test fails.
"""
import base64, functools, gzip, json, os, re, shutil, sys, tempfile, time, urllib.parse, zlib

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
DIGESTRESP = re.compile(r"(?i)(\bresponse\W{0,4})([0-9a-f]{16,})")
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
                r"""(?P<val>\\?"(?:[^"\\]|\\.){0,8192}?\\?"|'[^']{0,8192}'|-?\d+(?![\w\-]*\s*[:=])|(?![\w\-]+\s*[:=])[^\s;,&"'}\]\\]+)""")


@functools.lru_cache(maxsize=4096)
def norm(name):
    n = re.sub(r"[_\-\s]", "", name).lower()
    for tail in ("base64", "b64", "hex", "value", "string"):  # ticket_b64, tokenHex, keyValue
        if n.endswith(tail) and len(n) > len(tail):
            return n[:-len(tail)]
    return n


LAST_WORDS = {"pw", "pwd", "sig", "hmac", "signature", "nonce", "verifier", "credential", "credentials", "secret", "token", "ticket", "password", "passwd",
              "passphrase", "sid", "otp", "cookie", "jwt", "auth", "key", "session", "apikey"}


@functools.lru_cache(maxsize=4096)
def is_secret_key(name):
    n = norm(name)
    if n in SECRET_KEYS:
        return True
    words = re.findall(r"[A-Z]?[a-z0-9]+|[A-Z]+(?![a-z])", name)
    if words and words[-1].lower() in LAST_WORDS:  # user_pw, x_pw, hmac_sig, userPw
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
        self.decoded = False
        self._ops = 0
        self._last_check = 0
        self._deadline = time.monotonic() + self.TIME_LIMIT

    def pseud(self, v):
        v = str(v)
        self.ids.setdefault(v, "ID%d" % (len(self.ids) + 1))
        return self.ids[v]

    def add_header(self, v):
        """Collect the secret part of a header value (not 'Bearer ' or cookie attributes), so the lookup stays made of tokens."""
        m = re.match(r"(?is)\s*(bearer|basic|digest|token|negotiate)\s+(.+)$", v)
        if m:
            v = m.group(2)
        if re.search(r"[;=]", v):
            for part in v.split(";"):
                k, _, val = part.partition("=")
                if val and k.strip().lower() not in ("path", "expires", "domain", "max-age", "samesite", "secure", "httponly", "version"):
                    self.add(val.strip())
            return
        self.add(v)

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
                self.add(m.split()[-1] if rx is BEARER else m)
        for m in AUTHBASIC.finditer(b):
            self.add(m.group(0).split()[-1])
        b = AUTHBASIC.sub(lambda m: m.group(1) + m.group(2) + " <redacted>", b)
        for m in DIGESTRESP.finditer(b):
            self.add(m.group(2))
        b = DIGESTRESP.sub(lambda m: m.group(1) + "<redacted>", b)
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
        """k=v&k=v bodies: URL-decode before matching; secret keys and ids replaced, other values scrubbed. Untouched pairs keep their text."""
        out = []
        for piece in s.strip().split("&"):
            k, eq, raw = piece.partition("=")
            k = urllib.parse.unquote_plus(k)
            v = urllib.parse.unquote_plus(raw)
            if v and is_secret_key(k):
                self.add(v); new = "<redacted>"
            elif v and is_id_key(k):
                self.add(v); new = self.pseud(v)
            else:
                new = self.scrub_str(v)
            out.append(piece if new == v else urllib.parse.quote(k, safe="") + eq + urllib.parse.quote(new, safe="<>:"))
        return "&".join(out)

    MULTIPART = re.compile(r"(?is)(content-disposition:\s*form-data\s*;[^\r\n]*?\bname\s*=\s*(?:\"(?P<n>[^\"]*)\"|'(?P<n3>[^']*)'|(?P<n2>[^\s;\"']+))[^\r\n]*\r?\n(?:[^\r\n]+\r?\n)*\r?\n)(?P<v>.*?)(?=\r?\n--)")

    def _part(self, m):
        n, v = m.group("n") or m.group("n3") or m.group("n2") or "", m.group("v")
        if v.strip() and (is_secret_key(n) or is_id_key(n)):
            self.add(v.strip())
            return m.group(1) + ("<redacted>" if is_secret_key(n) else self.pseud(v.strip()))
        return m.group(1) + self.scrub_str(v)

    def scrub_multipart(self, s):
        return self.MULTIPART.sub(self._part, s)

    def inflate(self, data, wbits, budget):
        """Stream-decompress with a hard cap on the output. Returns (output, trailing bytes after the stream end, stream ended).
        Raises Oversize beyond the budget. Always makes progress: stops at the end of the stream or when a pass yields nothing."""
        d = zlib.decompressobj(wbits)
        out = bytearray()
        buf = data
        while True:
            chunk = d.decompress(buf, 1 << 20)
            out += chunk
            if len(out) > budget:
                raise Oversize()
            if d.eof:
                return bytes(out), d.unused_data, True
            buf = d.unconsumed_tail
            if not buf or not chunk:
                return bytes(out), b"", False

    @staticmethod
    def _texty(data):
        head = data[:256]
        if not head:
            return True
        try:
            head.decode("utf-8")
        except UnicodeDecodeError as e:
            if e.start < len(head) - 4:
                return False
        return sum(1 for c in head if c >= 32 or c in (9, 10, 13)) >= 0.95 * len(head)

    def unwrap(self, data, what="body", enc=""):
        """Decode gzip/zlib/raw-deflate layers (magic bytes, Content-Encoding hint, and a probe on binary data). All layers together
        are capped at max_out. Undecodable layers, oversize layers and trailing bytes after a stream are remembered and reported by leaks()."""
        budget = self.max_out
        enc = (enc or "").lower()
        for depth in range(4):
            try:
                if data[:2] == b"\x1f\x8b":
                    out, rest = b"", data
                    while True:  # concatenated members are one stream
                        try:
                            o, tr, eof = self.inflate(rest, 31, budget - len(out))
                        except Oversize:
                            raise
                        except Exception:
                            if not out:
                                self.undecodable.append(what + ": undecodable gzip layer")
                                return data
                            self.undecodable.append(what + ": corrupt gzip member after decoded data")
                            break
                        out += o
                        if not eof and not o and not out:
                            self.undecodable.append(what + ": undecodable gzip layer")
                            return data
                        if not eof:
                            self.undecodable.append(what + ": truncated or corrupt gzip stream (decoded part kept)")
                            break
                        if tr[:2] == b"\x1f\x8b":
                            rest = tr
                            continue
                        if tr:
                            self.undecodable.append(what + ": %d trailing byte(s) after a gzip stream" % len(tr))
                        break
                    data, budget = out, budget - len(out)
                    self.decoded = True
                    continue
                if data[:1] == b"\x78" and data[1:2] in (b"\x01", b"\x5e", b"\x9c", b"\xda"):
                    wb, probe = 15, False
                elif "deflate" in enc and depth == 0:
                    wb, probe = -15, False
                elif data and not self._texty(data):
                    wb, probe = -15, True
                else:
                    break
                try:
                    out, tr, eof = self.inflate(data, wb, budget)
                except Oversize:
                    raise
                except Exception:
                    break
                if probe and (not eof or tr or not out):
                    break  # not a deflate stream
                if not eof:
                    self.undecodable.append(what + ": truncated compressed stream (decoded part kept)")
                if tr:
                    self.undecodable.append(what + ": %d trailing byte(s) after a compressed stream" % len(tr))
                data, budget = out, budget - len(out)
                self.decoded = True
            except Oversize:
                self.undecodable.append(what + ": oversize layer (more than %d MB decompressed), dropped" % (self.max_out >> 20))
                return b"<oversize decompressed layer dropped>"
        return data

    def scrub_blob(self, data, what, enc=""):
        self.decoded = False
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
            elif re.fullmatch(r"[A-Za-z0-9_.\-%\[\]+]+=[^\s/]*(?:&[A-Za-z0-9_.\-%\[\]+]+=[^\s/]*)*", s.strip()):
                s = self.scrub_form(s)
        return self.scrub_str(s)

    HARD = rb"\s\"'<>,;&{}\[\]\\"
    TOK = re.compile(rb"[^" + HARD + rb"]{6,}")
    SOFT = re.compile(rb"([=:/?#]+)")

    TIME_LIMIT = 120.0    # seconds for the substring scans of one run; beyond it the scan stops and the run fails (exit 1) instead of hanging
    DIGITS = re.compile(rb"\d{6,}")
    B64RUN = re.compile(rb"[A-Za-z0-9+/_\-]{16,400}={0,2}")
    _URLSAFE = bytes.maketrans(b"-_", b"+/")

    def tables(self):
        """Lookups of every collected value, bucketed by length: {L: {value: replacement}}, digit-only ids, and one regex for values that
        contain a delimiter (spaces, quotes ...). Variants: percent-encoded and base64 (standard/urlsafe, with and without padding)."""
        if self._tab is not None and self._tab[0] == len(self.secrets):
            return self._tab
        byl, digits, complex_ = {}, {}, []
        for s in self.secrets:
            if len(s) < 6:
                continue
            e = s.encode("utf-8", "replace")
            variants = {e: (self.pseud(s).encode() if s.isdigit() else b"<redacted>")}
            if not s.isdigit():
                q = urllib.parse.quote(s, safe="").encode()
                variants[q] = b"<redacted>"
            for raw in (e,):
                b64 = base64.b64encode(raw)
                for v in (b64, b64.rstrip(b"="), base64.urlsafe_b64encode(raw), base64.urlsafe_b64encode(raw).rstrip(b"=")):
                    variants.setdefault(v, b"<redacted-b64>")
            for v, r in variants.items():
                if len(v) < 6:
                    continue
                if v.isdigit():
                    digits[v] = r
                elif self.TOK.fullmatch(v) is None:
                    complex_.append(v)
                else:
                    byl.setdefault(len(v), {})[v] = r
        lens = sorted(byl)
        rxs = []
        complex_.sort(key=len, reverse=True)
        for i in range(0, len(complex_), 2000):
            rxs.append(re.compile(b"|".join(re.escape(c) for c in complex_[i:i + 2000])))
        exact = {}
        for L in lens:
            exact.update(byl[L])
        # Index by the first P characters (P = shortest value): one window set over a token finds every candidate, whatever the number of lengths.
        self._P = lens[0] if lens else 0
        pd = {}
        for L in lens:
            for v in byl[L]:
                pd.setdefault(v[:self._P], {}).setdefault(L, set()).add(v)
        self._pdict = pd
        self._tab = (len(self.secrets), byl, lens, digits, rxs, exact)
        return self._tab

    def _tick(self, n):
        self._ops += n
        if self._ops - self._last_check > 2_000_000:
            self._last_check = self._ops
            if time.monotonic() > self._deadline:
                raise Oversize()

    def _locate(self, t, byl, lens, digits):
        """Collected values found anywhere inside the token t (substring match). One window set of the shortest length P finds the
        candidate positions; each candidate is checked against the values that start with that window."""
        hits = set()
        m = len(t)
        P = self._P
        if P and m >= P:
            n = m - P + 1
            pd = self._pdict
            self._tick(n)
            for start in range(0, n, 1 << 16):
                end = min(start + (1 << 16), n)
                found = {t[i:i + P] for i in range(start, end)} & pd.keys()
                for w in found:
                    pos = t.find(w, start, end + P - 1)
                    while pos != -1 and pos < end:
                        for L, bucket in pd[w].items():
                            cand = t[pos:pos + L]
                            if cand in bucket:
                                hits.add(cand)
                        pos = t.find(w, pos + 1, end + P - 1)
        if digits and m >= 6:
            for dm in self.DIGITS.finditer(t):
                if dm.group(0) in digits:
                    hits.add(dm.group(0))
        return hits

    def _repl(self, hit, byl, digits):
        return digits[hit] if hit in digits else byl[len(hit)][hit]

    def _b64_views(self, t):
        """Decoded views of base64-looking runs inside the token t (3 alignments, standard and urlsafe)."""
        for rm in self.B64RUN.finditer(t):
            run = rm.group(0).rstrip(b"=").translate(self._URLSAFE)
            for off in (0, 1, 2, 3):
                sub = run[off:]
                sub = sub[:len(sub) // 4 * 4]
                if len(sub) < 12:
                    continue
                try:
                    yield rm, base64.b64decode(sub)
                except Exception:
                    pass

    def _b64_bad(self, rm_dec, byl, lens, digits):
        """True when a decoded base64 view holds a collected value or a secret-looking key with a value."""
        dec = rm_dec
        if self._locate(dec, byl, lens, digits):
            return True
        if sum(1 for c in dec if 32 <= c < 127 or c in (9, 10, 13)) >= 0.9 * len(dec):
            for km in KV.finditer(dec.decode("latin-1")):
                v = _bare(km.group("val"))
                if (is_secret_key(km.group("name")) or is_id_key(km.group("name"))) and not _skip_value(v):
                    return True
        return False

    def apply_secrets(self, d):
        """Replace every collected value anywhere in d, also glued inside longer strings, and redact base64 runs that hide one.
        Linear: one pass over the tokens, one window set per distinct secret length."""
        _, byl, lens, digits, rxs, exact = self.tables()

        def cb(m):
            t = m.group(0)
            r = exact.get(t)
            if r is not None:
                return r
            hits = self._locate(t, byl, lens, digits)
            for h in sorted(hits, key=len, reverse=True):
                t = t.replace(h, self._repl(h, byl, digits))
            if len(t) >= 16:
                for rm, dec in self._b64_views(t):
                    if self._b64_bad(dec, byl, lens, digits):
                        t = t.replace(rm.group(0), b"<redacted-b64>")
                        break
            return t

        try:
            d = self.TOK.sub(cb, d)
        except Oversize:
            self.undecodable.append("secret scan time limit exceeded (input too large for the substring scan); output not fully scrubbed")
            return d
        for rx in rxs:
            d = rx.sub(b"<redacted>", d)
        return d

    def find_secrets(self, d):
        """Same logic as apply_secrets, but only reports: anything it finds in the output is a survivor."""
        _, byl, lens, digits, rxs, exact = self.tables()
        out = []
        try:
            for m in self.TOK.finditer(d):
                t = m.group(0)
                hits = self._locate(t, byl, lens, digits)
                out += [h[:12] for h in hits]
                if len(t) >= 16 and not hits:
                    for rm, dec in self._b64_views(t):
                        if self._b64_bad(dec, byl, lens, digits):
                            out.append(b"base64:" + rm.group(0)[:12])
                            break
        except Oversize:
            out.append(b"secret scan time limit exceeded")
        for rx in rxs:
            if rx.search(d):
                out.append(b"complex secret")
        return [h.decode("latin-1") for h in out]

    def second_pass(self, dst):
        self._deadline = time.monotonic() + self.TIME_LIMIT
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
        self._deadline = time.monotonic() + self.TIME_LIMIT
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
                        r_.add_header(h[1]); hs.append([h[0], "<redacted len=%d>" % len(h[1])])
                    else:
                        hs.append([h[0], r_.scrub_text(h[1])])
                r["headers"] = hs
            if "url" in r:
                r["url"] = r_.scrub_str(r["url"])
            if "body" in r:
                r["body"] = r_.scrub_text(r["body"])
            if "bodyB64" in r:
                raw = base64.b64decode(r["bodyB64"])
                clean = r_.scrub_blob(raw, "bodyB64 of record", enc)
                if r_.decoded:
                    r["bodyDecoded"] = True  # stored decompressed
                r["bodyB64"] = base64.b64encode(clean).decode()
            if "b64" in r:  # raw chunk (websocket after upgrade, non-HTTP): byte scrub only
                raw = r_.scrub_blob(base64.b64decode(r["b64"]), "b64 of record", enc)
                r["b64"] = base64.b64encode(raw).decode(); r["size"] = len(raw)
            if "bodyFile" in r:
                name = os.path.basename(r["bodyFile"])
                p = os.path.join(src, "bodies", name)
                if os.path.exists(p):
                    with open(p, "rb") as fh:
                        data = fh.read()
                    clean = r_.scrub_blob(data, "bodies/" + name, enc)
                    if r_.decoded:
                        r["bodyDecoded"] = True
                    with open(os.path.join(dst, "bodies", name), "wb") as fh:
                        fh.write(clean)
            if r.get("bodyDecoded"):  # the stored body is no longer compressed
                r["headers"] = [h for h in r.get("headers", []) if h[0].lower() != "content-encoding"]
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
        ok = ok and round4_tests(tmp)
        ok = ok and round5_tests(tmp)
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


def round4_tests(tmp):
    import threading, time
    ok = True

    def check(cond, what):
        nonlocal ok
        print("PASS" if cond else "FAIL", what)
        ok = ok and cond

    def go(name, records, bodies=None, timeout=60):
        src, dst = os.path.join(tmp, name + "-src"), os.path.join(tmp, name + "-dst")
        os.makedirs(os.path.join(src, "bodies"))
        with open(os.path.join(src, "flows.jsonl"), "w", encoding="utf-8") as fh:
            for r in records:
                fh.write(json.dumps(r) + "\n")
        for n, d in (bodies or {}).items():
            with open(os.path.join(src, "bodies", n), "wb") as fh:
                fh.write(d)
        box = []
        t = threading.Thread(target=lambda: box.append(redact_session(src, dst)), daemon=True)
        t0 = time.time()
        t.start(); t.join(timeout)
        return (box[0] if box else None), time.time() - t0, dst

    def output(dst):
        blob = b""
        for root, _, files in os.walk(dst):
            for f in files:
                with open(os.path.join(root, f), "rb") as fh:
                    d = fh.read()
                for v in Redactor()._views(d, f, []):
                    blob += v + b"\n"
        return blob

    # 1. trailing bytes after a stream used to loop forever
    z2 = zlib.compressobj(1, zlib.DEFLATED, 31)
    body = z2.compress(bytes(2 << 20)) + z2.flush()
    for name, blobv in (("trail-pad", body + bytes(10)), ("trail-text", body + b"\r\nappended"), ("trail-nested", gzip.compress(body + b"text"))):
        res, secs, _ = go(name, [{"kind": "res", "seq": 1, "headers": [], "bodyB64": base64.b64encode(blobv).decode()}], timeout=30)
        check(res is not None and any("trailing" in x for x in res[2]) and secs < 20, "%s: no hang, trailing data reported (%.1f s)" % (name, secs))
    res, secs, _ = go("trail-file", [{"kind": "res", "seq": 1, "headers": [["Content-Encoding", "gzip"]], "bodyFile": "bodies/t.bin"}], {"t.bin": body + bytes(5000)}, timeout=30)
    check(res is not None and any("trailing" in x for x in res[2]), "trailing bytes after a gzip body file reported (%.1f s)" % secs)

    # 2. a collected value glued into longer strings, in every place
    S = "GLUESECRET-ABCD5566"
    q = urllib.parse.quote(S, safe="")
    junk = os.urandom(300) + S.encode() + os.urandom(300)
    shapes = ["prefix_%s_suffix" % S, "long%stail" % S, "abc" + S, S + "abc123", "x-%s-y" % S, "a.%s.b" % S, "a+%s+b" % S, "a|%s|b" % S, "~%s~" % S,
              "(%s)" % S, "*%s*" % S, "$%s$" % S, "a%%20%s%%20b" % S, "q=a%%3D%s%%26b" % S, "abc%sabc%sabc" % (S, S), "/api/v1/abc%sdef/x" % S, "a=b;%s;c=d" % S, "z=pre%spost" % S]
    records = [{"kind": "res", "seq": 0, "headers": [], "body": json.dumps({"sessionID": S})}]
    for i, sh in enumerate(shapes):
        records.append({"kind": "res", "seq": i + 1, "headers": [["X-Note", sh]], "url": "/p?v=" + sh, "body": json.dumps({"a": sh, "t": sh})})
    records.append({"kind": "res", "seq": 90, "headers": [], "body": json.dumps({"a": "x" + S}) + json.dumps({"a": S + "y"})})
    records.append({"kind": "res", "seq": 91, "headers": [], "body": json.dumps({"wrap": json.dumps({"a": "a%sb" % S})})})
    records.append({"kind": "res", "seq": 92, "headers": [], "body": "enc %s and %s" % (q, S.lower())})
    records.append({"kind": "res", "seq": 93, "headers": [], "bodyFile": "bodies/j.bin"})
    res, secs, dst = go("glued", records, {"j.bin": junk})
    out = output(dst)
    check(res is not None and not res[2], "glued secrets: scan reports no survivors (%d records)" % len(records))
    check(S.encode() not in out and q.encode() not in out, "glued secrets: the value does not survive in any shape (headers, urls, bodies, nested JSON, binary file)")

    # 3. a collected value inside base64 TEXT, three alignments, std and urlsafe
    plain = "hello world %s trailing" % S
    encs = []
    for pre in ("", "a", "ab", "abc"):
        raw = (pre + plain).encode()
        encs += [base64.b64encode(raw).decode().rstrip("="), base64.urlsafe_b64encode(raw).decode().rstrip("=")]
    records = [{"kind": "res", "seq": 0, "headers": [], "body": json.dumps({"sessionID": S})}]
    for i, e in enumerate(encs):
        records.append({"kind": "res", "seq": i + 1, "headers": [], "body": json.dumps({"blob": "pad" + e, "n": 1})})
        records.append({"kind": "res", "seq": 50 + i, "headers": [], "bodyB64": base64.b64encode(("x=" + e).encode()).decode()})
    res, secs, dst = go("b64text", records)
    out = output(dst)
    check(res is not None and not res[2] and all(e.encode() not in out for e in encs), "base64 text holding a collected value is redacted at all alignments (%d variants)" % len(encs))
    res, secs, dst = go("b64text2", [{"kind": "res", "seq": 1, "headers": [], "body": json.dumps({"blob": base64.b64encode(b"user=bob&password=hunter2hunter2").decode()})}])
    check(res is not None and b"aHVudGVyMmh1bnRlcjI" not in output(dst), "base64 text holding a secret-looking key is redacted")

    # 4. raw deflate (headerless)
    def raw_deflate(data):
        c = zlib.compressobj(9, zlib.DEFLATED, -15)
        return c.compress(data) + c.flush()
    rd = raw_deflate(json.dumps({"password": "RAWDEFLATEPW-1234", "k": "v" * 50}).encode())
    res, secs, dst = go("rawdef", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": base64.b64encode(rd).decode()},
                                   {"kind": "res", "seq": 2, "headers": [["Content-Encoding", "deflate"]], "bodyB64": base64.b64encode(rd).decode()}])
    out = output(dst)
    check(res is not None and b"RAWDEFLATEPW-1234" not in out and b'"k"' in out, "raw deflate bodyB64 (with and without header) is inflated and scrubbed")
    c = zlib.compressobj(9, zlib.DEFLATED, -15)
    bomb = b"".join(c.compress(bytes(1 << 20)) for _ in range(1024)) + c.flush()
    res, secs, dst = go("rawbomb", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": base64.b64encode(bomb).decode()}], timeout=60)
    check(res is not None and any("oversize" in x for x in res[2]) and secs < 30, "raw deflate bomb is capped and reported (%.1f s)" % secs)

    # 5. key spellings, multipart spacing, Digest response
    mp = lambda head, v: "--B\r\n%s\r\n\r\n%s\r\n--B--\r\n" % (head, v)
    vals = {"u": "USERPWVALUE-1111", "x": "XPWVALUE-2222", "h": "HMACSIGVALUE-3333", "m1": "MPSINGLEQ-4444", "m2": "MPSPACED-5555", "m3": "MPNOSPACE-6666", "d1": "0123456789abcdef0123456789abcdef"}
    records = [
        {"kind": "res", "seq": 1, "headers": [], "body": json.dumps({"user_pw": vals["u"], "x_pw": vals["x"], "hmac_sig": vals["h"], "userPw": vals["u"] + "2"})},
        {"kind": "req", "seq": 2, "headers": [], "body": mp("Content-Disposition: form-data; name='ticket'", vals["m1"])},
        {"kind": "req", "seq": 3, "headers": [], "body": mp('Content-Disposition: form-data; name = "ticket"', vals["m2"])},
        {"kind": "req", "seq": 4, "headers": [], "body": mp("Content-Disposition: form-data;name=ticket", vals["m3"])},
        {"kind": "req", "seq": 5, "headers": [], "body": 'Digest username="u", realm="r", nonce="abcdefabcdef1234", response="%s", qop=auth' % vals["d1"]},
        {"kind": "req", "seq": 6, "headers": [], "body": json.dumps({"response": vals["d1"] + "0"})},
        {"kind": "req", "seq": 7, "headers": [["Authorization", 'Digest username="u", response="%s"' % vals["d1"]]]},
    ]
    res, secs, dst = go("keys4", records)
    out = output(dst)
    check(res is not None and not res[2] and all(v.encode() not in out for v in vals.values()), "user_pw, x_pw, hmac_sig, multipart name variants and Digest response are redacted")
    return ok


def round5_tests(tmp):
    import time, tracemalloc
    ok = True

    def check(cond, what):
        nonlocal ok
        print("PASS" if cond else "FAIL", what)
        ok = ok and cond

    def run(name, records, bodies=None, trace=False):
        src, dst = os.path.join(tmp, name + "-src"), os.path.join(tmp, name + "-dst")
        os.makedirs(os.path.join(src, "bodies"), exist_ok=True)
        with open(os.path.join(src, "flows.jsonl"), "w", encoding="utf-8") as fh:
            for r in records:
                fh.write(json.dumps(r) + "\n")
        for n, d in (bodies or {}).items():
            with open(os.path.join(src, "bodies", n), "wb") as fh:
                fh.write(d)
        if trace:
            tracemalloc.start()
        t = time.time()
        res = redact_session(src, dst)
        secs = time.time() - t
        peak = 0
        if trace:
            peak = tracemalloc.get_traced_memory()[1] >> 20
            tracemalloc.stop()
        return res, secs, peak, dst

    def gz(data):
        return gzip.compress(data, 1)

    b64 = lambda b: base64.b64encode(b).decode()
    # memory: the key/value regex must not cost hundreds of bytes per character
    cases = [
        ("2 MB zeros gz body", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": b64(gz(bytes(2 << 20)))}]),
        ("6 MB JSON string", [{"kind": "res", "seq": 1, "headers": [], "body": json.dumps({"data": "ab cd " * (1 << 20)})}]),
        ("1 MB random bodyB64", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": b64(os.urandom(1 << 20))}]),
        ("3 x 2 MB concatenated gzip members", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": b64(gz(bytes(2 << 20)) * 3)}]),
    ]
    for what, recs in cases:
        res, secs, peak, _ = run("mem", recs, trace=True)
        check(secs < 40 and peak < 300, "%s: %.1f s, peak %d MB" % (what, secs, peak))
        shutil.rmtree(os.path.join(tmp, "mem-src"), ignore_errors=True); shutil.rmtree(os.path.join(tmp, "mem-dst"), ignore_errors=True)
    res, secs, peak, _ = run("rnd8", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": b64(os.urandom(8 << 20))}])
    check(secs < 60 and res[0] == 1, "8 MB random bodyB64 finishes: %.1f s" % secs)

    # time: dotted tokens (no whitespace) with many distinct secret lengths must neither hang nor fail spuriously
    for what, size, count, nbodies, lengths in (("8 MB dotted token, 60 secret lengths", 8 << 20, 1, 1, 60), ("2 MB dotted token, 200 secret lengths", 2 << 20, 1, 1, 200),
                                                ("10 x 1 MB dotted bodies, 40 secret lengths", 1 << 20, 10, 1, 40)):
        recs = [{"kind": "res", "seq": 0, "headers": [], "body": json.dumps({"sessionID": "Z%dz" % L + "q" * (L - 3)}) } for L in range(6, 6 + lengths)]
        bodies = {}
        for i in range(count):
            recs.append({"kind": "res", "seq": 10 + i, "headers": [], "bodyFile": "bodies/d%d.txt" % i})
            bodies["d%d.txt" % i] = (b"a1b2c3d4e." * (size // 10 + 1))[:size]
        res, secs, peak, _ = run("dot", recs, bodies)
        check(secs < 60 and not res[2], "%s: %.1f s, no spurious leaks" % (what, secs))
        shutil.rmtree(os.path.join(tmp, "dot-src"), ignore_errors=True); shutil.rmtree(os.path.join(tmp, "dot-dst"), ignore_errors=True)

    # structure of harmless data is kept; a stored decompressed body loses Content-Encoding; truncated/corrupt gzip is reported
    res, secs, peak, dst = run("keep", [
        {"kind": "res", "seq": 1, "headers": [["Location", "/next?x=1"], ["Content-Type", "text/plain"]], "body": "/next?x=1"},
        {"kind": "res", "seq": 2, "headers": [["Content-Encoding", "gzip"], ["X-A", "b"]], "bodyB64": b64(gz(b'{"n":1}'))},
        {"kind": "req", "seq": 3, "headers": [], "body": "mode=ok&page=2&name=bob"}])
    recs = [json.loads(l) for l in open(os.path.join(dst, "flows.jsonl"), encoding="utf-8")]
    check(recs[0]["headers"][0][1] == "/next?x=1" and recs[0]["body"] == "/next?x=1" and recs[2]["body"] == "mode=ok&page=2&name=bob", "harmless values (Location, k=v&k=v) are left untouched")
    check(recs[1].get("bodyDecoded") and all(h[0].lower() != "content-encoding" for h in recs[1]["headers"]) and json.loads(base64.b64decode(recs[1]["bodyB64"])) == {"n": 1},
          "a decompressed body is stored without Content-Encoding (bodyDecoded set)")
    full = gz(b'{"a":"b"}' * 1000)
    for what, blob in (("truncated gzip", full[:len(full) // 2]), ("corrupt second member", full + full[:12] + b"\x00" * 5), ("valid member then truncated member", full + full[:len(full) // 2])):
        res, secs, peak, _ = run("trunc", [{"kind": "res", "seq": 1, "headers": [], "bodyB64": b64(blob)}])
        check(bool(res[2]), "%s is reported as a leak (exit 1)" % what)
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
