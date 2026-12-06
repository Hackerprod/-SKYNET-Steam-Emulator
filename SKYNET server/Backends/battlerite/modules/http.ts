// Response shapes of the real hosts (measured on real traffic): JSON answers carry no-cache headers and an Expires of
// "now"; the gateway answers 401 and 404 in plain text/HTML, the application answers other errors as {code, message}.
import { BackendResponse, HeaderPairs, res, time } from "../../framework/backend";

const DAYS = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

function two(n: number): string {
    return n < 10 ? "0" + String(n) : String(n);
}

// RFC 1123 date ("Sun, 06 Dec 2026 14:14:36 GMT") from epoch milliseconds, by arithmetic only.
export function httpDate(ms: number): string {
    const seconds = Math.floor(ms / 1000);
    const days = Math.floor(seconds / 86400);
    const rest = seconds - days * 86400;
    // civil date from days since 1970-01-01 (proleptic Gregorian)
    const z = days + 719468;
    const era = Math.floor(z / 146097);
    const doe = z - era * 146097;
    const yoe = Math.floor((doe - Math.floor(doe / 1460) + Math.floor(doe / 36524) - Math.floor(doe / 146096)) / 365);
    const doy = doe - (365 * yoe + Math.floor(yoe / 4) - Math.floor(yoe / 100));
    const mp = Math.floor((5 * doy + 2) / 153);
    const day = doy - Math.floor((153 * mp + 2) / 5) + 1;
    const month = mp < 10 ? mp + 3 : mp - 9;
    const year = yoe + era * 400 + (month <= 2 ? 1 : 0);
    const weekday = (((days + 4) % 7) + 7) % 7;
    const hh = Math.floor(rest / 3600);
    const mm = Math.floor((rest % 3600) / 60);
    const ss = rest % 60;
    return `${DAYS[weekday]}, ${two(day)} ${MONTHS[month - 1]} ${year} ${two(hh)}:${two(mm)}:${two(ss)} GMT`;
}

export function noCacheHeaders(): HeaderPairs {
    return [
        ["Expires", httpDate(time.nowMs())],
        ["Cache-Control", "max-age=0, no-cache, no-store"],
        ["Pragma", "no-cache"]
    ];
}

// A success answer: the payload only, content type "application/json" (no charset), no-cache headers.
export function ok(doc: unknown): BackendResponse {
    return res.text(JSON.stringify(doc), 200, "application/json", noCacheHeaders());
}

// The Steam login answer: two CR-terminated JSON objects, the queue position first, then the session.
export function okStream(docs: unknown[]): BackendResponse {
    let body = "";
    for (const doc of docs) {
        body += JSON.stringify(doc) + "\r";
    }
    return res.text(body, 200, "application/json", noCacheHeaders());
}

// Missing or invalid bearer: the gateway's plain-text 401.
export function unauthorized(): BackendResponse {
    return res.text("Credentials are required to access this resource.", 401, "text/plain", [
        ["WWW-Authenticate", 'Token, Bearer realm="realm"'],
        ...noCacheHeaders()
    ]);
}

// Unknown path on the API host.
export function notFoundHtml(): BackendResponse {
    return res.text("404 - File not found", 404, "text/html");
}

// Wrong method on a known path.
export function methodNotAllowed(): BackendResponse {
    return res.text(JSON.stringify({ code: 405, message: "HTTP 405 Method Not Allowed" }), 405, "application/json");
}

// Application error: {code, message}, code = HTTP status.
export function errorReply(status: number, message: string): BackendResponse {
    return res.text(JSON.stringify({ code: status, message: message }), status, "application/json", noCacheHeaders());
}

// Missing object on the static hosts (S3 behind a CDN): AccessDenied XML.
export function accessDenied(): BackendResponse {
    return res.text(
        '<?xml version="1.0" encoding="UTF-8"?>\n<Error><Code>AccessDenied</Code><Message>Access Denied</Message></Error>',
        403,
        "application/xml"
    );
}
