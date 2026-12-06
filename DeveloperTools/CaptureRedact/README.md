# CaptureRedact

Writes a redacted copy of a server capture session (`flows.jsonl` and `bodies/`) so it can be shared. The source folder is never modified.

    python redact.py SRC_SESSION_DIR DST_DIR     # exit 1 if a collected secret is still present
    python redact.py --self-test                 # made-up records only

What it removes: values of token/ticket/session/refresh/password/email/authorization style keys, user and account ids (replaced by stable `IDn` pseudonyms), Steam64 ids, JWTs, bearer tokens, emails, secret query values, cookies, very long base64-like strings. Key names are matched ignoring case, `_` and `-`, with suffix matching (access_token, sessionKey, authTicket), also inside JSON nested in strings, escaped JSON, form bodies and unquoted `token = x` text; header names containing auth/token/ticket/session/cookie/key/secret are redacted. After redaction the output is scanned again and the tool exits 1 if a secret-looking key still holds a value. It handles gzip bodies, raw chunks, and bodies that are not one JSON document (CR-separated or truncated records). A second pass replaces every collected value that is still present anywhere in the output, then the tool checks again.

What it cannot catch (read the output before sharing it):

- display names, chat text, game names, any free-text secret without a recognisable key or shape;
- values in unknown custom headers (only header names containing auth/token/ticket/session/cookie/key/secret are redacted);
- values under the key `code` (status codes are common; `auth_code`, `otp_code` are handled);
- values of 5 characters or fewer, which are never redacted or collected;
- short base64 or code-like values under a non-secret key name.

Collected values are replaced as substrings (also glued inside longer strings, percent-encoded, or inside base64 text of any alignment), and the final scan uses the same logic, so a survivor means exit 1.

Gzip, zlib and raw deflate layers are decoded; trailing bytes after a compressed stream are reported too. A gzip layer that cannot be decoded is reported as a leak (exit 1), since its content cannot be checked. Decoded gzip bodies are stored decompressed (`bodyDecoded`). multipart/form-data parts and URL path segments after session/ticket/token/key/auth/sid words are redacted.

Limits: decompressed output is capped at 64 MB per body (all layers together) and a body over 32 MB is dropped; either is reported as a leak (exit 1). Processing is linear in the size of the session.
The substring scan has a work budget; an input too large for it is reported (exit 1) instead of hanging.
