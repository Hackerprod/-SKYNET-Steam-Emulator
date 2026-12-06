# CaptureRedact

Writes a redacted copy of a server capture session (`flows.jsonl` and `bodies/`) so it can be shared. The source folder is never modified.

    python redact.py SRC_SESSION_DIR DST_DIR     # exit 1 if a collected secret is still present
    python redact.py --self-test                 # made-up records only

What it removes: values of token/ticket/session/refresh/password/email/authorization style keys, user and account ids (replaced by stable `IDn` pseudonyms), Steam64 ids, JWTs, bearer tokens, emails, secret query values, cookies, very long base64-like strings. It handles gzip bodies, raw chunks, and bodies that are not one JSON document (CR-separated or truncated records). A second pass replaces every collected value that is still present anywhere in the output, then the tool checks again.

What it cannot catch: display names, chat text, game names, anything secret that has no recognisable key or shape. Read the output before sharing it.
