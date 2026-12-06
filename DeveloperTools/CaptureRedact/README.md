# CaptureRedact

Writes a redacted copy of a server capture session (`flows.jsonl` and `bodies/`) so it can be shared. The source folder is never modified.

    python redact.py SRC_SESSION_DIR DST_DIR     # exit 1 if a collected secret is still present
    python redact.py --self-test                 # made-up records only

What it removes: values of token/ticket/session/refresh/password/email/authorization style keys, user and account ids (replaced by stable `IDn` pseudonyms), Steam64 ids, JWTs, bearer tokens, emails, secret query values, cookies, very long base64-like strings. Key names are matched ignoring case, `_` and `-`, with suffix matching (access_token, sessionKey, authTicket), also inside JSON nested in strings, escaped JSON, form bodies and unquoted `token = x` text; header names containing auth/token/ticket/session/cookie/key/secret are redacted. After redaction the output is scanned again and the tool exits 1 if a secret-looking key still holds a value or a collected value is still visible to the scan. It handles gzip bodies, raw chunks, and bodies that are not one JSON document (CR-separated or truncated records). A second pass replaces every collected value that is still present anywhere in the output, then the tool checks again.

What it cannot catch. **The redacted output must be reviewed by a human before it is shared**: a clean exit only covers what the tool can see.

- display names, chat text, game names, any free-text secret without a recognisable key or shape;
- values in unknown custom headers (only header names containing auth/token/ticket/session/cookie/key/secret are redacted);
- values under the key `code` (status codes are common; `auth_code`, `otp_code` are handled);
- values of 5 characters or fewer, which are never redacted or collected;
- short base64 or code-like values under a non-secret key name;
- a collected value written in a form the scan does not try: hex, `0x...`, `\xNN`, HTML entities, fully percent-encoded or double percent-encoded, `\uXXXX` outside a JSON string value, upper/lower-cased copies, base64 of gzip or UTF-16 of the value, reversed, split across values or separated by spaces/dashes;
- numeric ids glued inside longer digit strings (digit ids are matched as whole digit runs).

What it does: a collected value is replaced as a substring (glued inside longer strings, percent-encoded with `quote`, or inside base64 text of any alignment, standard or urlsafe), and the final scan repeats the same search. Gzip, zlib and raw deflate layers are decoded, stored decompressed (`bodyDecoded`, `Content-Encoding` removed). Trailing bytes after a stream, truncated or corrupt gzip, an undecodable layer and an oversize layer are reported as leaks (exit 1).

Limits: decompressed output is capped at 64 MB per body (all layers together); a decoded body over 32 MB is dropped, not scrubbed. Both are reported (exit 1). The substring scans have a 120 s time limit per phase; an input too large for it is reported (exit 1) instead of hanging.
