// A small XML reader and writer for the chat bodies. It reads what BOSH and XMPP stanzas need: elements, attributes,
// text, CDATA, comments and the five predefined entities with numeric references. A DOCTYPE, an entity declaration or a
// processing instruction other than the XML declaration is refused (nothing here expands or fetches anything), and
// depth, node count, name and value sizes are bounded, so a hostile body costs a bounded amount of work.

export interface XmlNode {
    // Local name without the prefix, the prefix as written, and the resolved namespace ("" when none).
    name: string;
    prefix: string;
    ns: string;
    attrs: Record<string, string>;
    children: XmlNode[];
    text: string;
}

const MAX_DEPTH = 12;
const MAX_NODES = 400;
const MAX_ATTRS = 24;
const MAX_NAME = 64;
const MAX_VALUE = 16384;

const NAME_START = /[A-Za-z_]/;
const NAME_CHAR = /[A-Za-z0-9_.:-]/;

class Reader {
    pos = 0;
    nodes = 0;
    src: string;

    constructor(src: string) {
        this.src = src;
    }

    fail(): never {
        throw new Error("xml");
    }

    peek(): string {
        return this.pos < this.src.length ? this.src.charAt(this.pos) : "";
    }

    starts(text: string): boolean {
        return this.src.startsWith(text, this.pos);
    }

    skipSpace(): void {
        while (this.pos < this.src.length) {
            const c = this.src.charAt(this.pos);
            if (c === " " || c === "\n" || c === "\r" || c === "\t") {
                this.pos++;
            } else {
                break;
            }
        }
    }

    name(): string {
        const start = this.pos;
        if (!NAME_START.test(this.peek())) {
            this.fail();
        }
        while (this.pos < this.src.length && NAME_CHAR.test(this.src.charAt(this.pos))) {
            this.pos++;
            if (this.pos - start > MAX_NAME) {
                this.fail();
            }
        }
        return this.src.substring(start, this.pos);
    }
}

function decode(raw: string, reader: Reader): string {
    if (raw.indexOf("&") < 0) {
        return raw;
    }
    let out = "";
    let i = 0;
    while (i < raw.length) {
        const c = raw.charAt(i);
        if (c !== "&") {
            out += c;
            i++;
            continue;
        }
        const end = raw.indexOf(";", i);
        if (end < 0 || end - i > 10) {
            reader.fail();
        }
        const ent = raw.substring(i + 1, end);
        if (ent === "lt") {
            out += "<";
        } else if (ent === "gt") {
            out += ">";
        } else if (ent === "amp") {
            out += "&";
        } else if (ent === "quot") {
            out += '"';
        } else if (ent === "apos") {
            out += "'";
        } else if (/^#[0-9]{1,7}$/.test(ent) || /^#x[0-9A-Fa-f]{1,6}$/.test(ent)) {
            const code = ent.charAt(1) === "x" ? parseInt(ent.substring(2), 16) : parseInt(ent.substring(1), 10);
            // Only characters XML allows; anything else (control codes, surrogates) is refused.
            if (!(
                code === 9 ||
                code === 10 ||
                code === 13 ||
                (code >= 32 && code < 0xd800) ||
                (code >= 0xe000 && code <= 0xfffd)
            )) {
                reader.fail();
            }
            out += String.fromCharCode(code);
        } else {
            reader.fail();
        }
        i = end + 1;
    }
    return out;
}

function readElement(r: Reader, depth: number, scope: Record<string, string>): XmlNode {
    if (depth > MAX_DEPTH || ++r.nodes > MAX_NODES) {
        r.fail();
    }
    r.pos++; // <
    const qname = r.name();
    const attrs: Record<string, string> = {};
    let count = 0;
    for (;;) {
        r.skipSpace();
        const c = r.peek();
        if (c === ">" || c === "/" || c === "") {
            break;
        }
        const key = r.name();
        r.skipSpace();
        if (r.peek() !== "=") {
            r.fail();
        }
        r.pos++;
        r.skipSpace();
        const quote = r.peek();
        if (quote !== '"' && quote !== "'") {
            r.fail();
        }
        const end = r.src.indexOf(quote, r.pos + 1);
        if (end < 0 || end - r.pos > MAX_VALUE || ++count > MAX_ATTRS) {
            r.fail();
        }
        const value = decode(r.src.substring(r.pos + 1, end), r);
        if (attrs[key] !== undefined) {
            r.fail();
        }
        attrs[key] = value;
        r.pos = end + 1;
    }
    // Namespace scope: xmlns and xmlns:p declarations of this element extend the inherited ones.
    const here: Record<string, string> = {};
    for (const k of Object.keys(scope)) {
        here[k] = scope[k];
    }
    for (const k of Object.keys(attrs)) {
        if (k === "xmlns") {
            here[""] = attrs[k];
        } else if (k.startsWith("xmlns:")) {
            here[k.substring(6)] = attrs[k];
        }
    }
    const colon = qname.indexOf(":");
    const prefix = colon < 0 ? "" : qname.substring(0, colon);
    const local = colon < 0 ? qname : qname.substring(colon + 1);
    const node: XmlNode = {
        name: local,
        prefix: prefix,
        ns: here[prefix] === undefined ? "" : here[prefix],
        attrs: attrs,
        children: [],
        text: ""
    };
    if (r.peek() === "/") {
        r.pos++;
        if (r.peek() !== ">") {
            r.fail();
        }
        r.pos++;
        return node;
    }
    if (r.peek() !== ">") {
        r.fail();
    }
    r.pos++;
    for (;;) {
        if (r.pos >= r.src.length) {
            r.fail();
        }
        if (r.starts("</")) {
            r.pos += 2;
            const close = r.name();
            r.skipSpace();
            if (r.peek() !== ">" || close !== qname) {
                r.fail();
            }
            r.pos++;
            return node;
        }
        if (r.starts("<!--")) {
            const end = r.src.indexOf("-->", r.pos + 4);
            if (end < 0) {
                r.fail();
            }
            r.pos = end + 3;
        } else if (r.starts("<![CDATA[")) {
            const end = r.src.indexOf("]]>", r.pos + 9);
            if (end < 0) {
                r.fail();
            }
            node.text += r.src.substring(r.pos + 9, end);
            r.pos = end + 3;
        } else if (r.starts("<!") || r.starts("<?")) {
            r.fail();
        } else if (r.peek() === "<") {
            node.children.push(readElement(r, depth + 1, here));
        } else {
            let end = r.src.indexOf("<", r.pos);
            if (end < 0) {
                end = r.src.length;
            }
            node.text += decode(r.src.substring(r.pos, end), r);
            r.pos = end;
        }
        if (node.text.length > MAX_VALUE * 2) {
            r.fail();
        }
    }
}

// The root element of a document, or null for anything malformed or over a bound.
// True when every character is in the XML 1.0 Char range (no control codes, no U+FFFE or U+FFFF, no lone surrogates).
export function xmlChars(text: string): boolean {
    for (let i = 0; i < text.length; i++) {
        const c = text.charCodeAt(i);
        if (c === 9 || c === 10 || c === 13 || (c >= 32 && c < 0xd800) || (c >= 0xe000 && c <= 0xfffd)) {
            continue;
        }
        if (c >= 0xd800 && c <= 0xdbff && i + 1 < text.length) {
            const d = text.charCodeAt(i + 1);
            if (d >= 0xdc00 && d <= 0xdfff) {
                i++;
                continue;
            }
        }
        return false;
    }
    return true;
}

export function parseXml(text: string): XmlNode | null {
    if (!xmlChars(text)) {
        return null;
    }
    const r = new Reader(text);
    try {
        r.skipSpace();
        if (r.starts("<?xml")) {
            const end = text.indexOf("?>", r.pos);
            if (end < 0) {
                return null;
            }
            r.pos = end + 2;
        }
        r.skipSpace();
        if (r.peek() !== "<" || r.starts("<!") || r.starts("<?")) {
            return null;
        }
        const root = readElement(r, 0, { xml: "http://www.w3.org/XML/1998/namespace" });
        r.skipSpace();
        return r.pos === text.length ? root : null;
    } catch (_e) {
        return null;
    }
}

export function escapeText(text: string): string {
    return text.split("&").join("&amp;").split("<").join("&lt;").split(">").join("&gt;");
}

export function escapeAttr(text: string): string {
    return escapeText(text).split('"').join("&quot;").split("'").join("&apos;");
}

// `<name a="b">inner</name>`; `inner` is already serialized (empty: a self-closing element).
export function element(name: string, attrs: Record<string, string>, inner: string = ""): string {
    let out = "<" + name;
    for (const k of Object.keys(attrs)) {
        out += " " + k + '="' + escapeAttr(attrs[k]) + '"';
    }
    return inner === "" ? out + "/>" : out + ">" + inner + "</" + name + ">";
}

// The node and everything under it as XML text, attribute and text values escaped.
export function serialize(node: XmlNode): string {
    let inner = escapeText(node.text);
    for (const c of node.children) {
        inner += serialize(c);
    }
    return element(node.prefix === "" ? node.name : node.prefix + ":" + node.name, node.attrs, inner);
}

export function childNamed(node: XmlNode, name: string, ns: string | null = null): XmlNode | null {
    for (const c of node.children) {
        if (c.name === name && (ns == null || c.ns === ns)) {
            return c;
        }
    }
    return null;
}
