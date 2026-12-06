#!/usr/bin/env python3
"""Derive the x86 stack size N and the return class of every row of SKYNET.Hook/specs/*.txt from the type table
SKYNET.Hook/abi/abi_types.txt and the rules of the x86 interface-object ABI, then compare with the wrapper rows that
flat_wrappers.py extracts from Valve's own flat-API wrappers.

Rules: every parameter takes round4(size32) stack bytes (8-byte values 8, float 4, double 8, pointers 4, by-value structs
round4(size)); a hidden return pointer adds 4; a destructor row (`~X`) has N = 4; `unknown_ret*` rows have N = 0 and are
ABI-UNKNOWN. Return class: void / EAX / EDX:EAX / ST0 float / ST0 double / hidden (pod=0 in the table, or larger than 8 bytes;
the 2-byte Controller/Input DigitalActionData_t structs are pod=0 because Valve's wrappers return them through a hidden pointer).

A wrapper value NEVER overwrites a derived value. Status per row: `verified` (a clean wrapper of the same spec version and
slot agrees on N and hidden, and no wrapper of that version disagrees), `derived` (everything else derivable), `ABI-UNKNOWN`
(a type with no known width, or an unknown_ret row, and no verifying wrapper). Every disagreement is written to
flat_wrapper_review.tsv.

Two more ways to `verified`, both recorded in the row's note and never a guess: (1) call-site evidence (callsite_evidence.tsv: a call of
the DLL's own code through the vtable, whose pushed bytes are N; checked against the DLL bytes); (2) a sibling version: the same
family, same slot, same name, same parameter and return text and the same derived N/return class as a row that (1) or a wrapper
verified (Valve only appends or removes methods between interface versions, so an unchanged slot keeps its ABI).

Outputs (in this folder): flat_wrapper_abi.tsv, flat_wrapper_review.tsv, abi_coverage.txt.
Usage: python -I derive_n.py
"""
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.dont_write_bytecode = True
import callsite_evidence as ce  # noqa: E402
import flat_wrappers as fw  # noqa: E402

REPO = os.path.abspath(os.path.join(HERE, "..", "..", ".."))
SPEC_DIR = os.path.join(REPO, "SKYNET.Hook", "specs")
TYPES = os.path.join(REPO, "SKYNET.Hook", "abi", "abi_types.txt")

GATE = [
    ("HorseFarm", ["SteamClient021", "SteamUser023", "SteamNetworkingSockets012", "UGC021", "RemoteStorage016", "UserStats013",
                  "SteamUtils010", "SteamFriends018"]),
    ("Battlerite", ["SteamClient020", "SteamUser021", "SteamFriends017", "SteamUtils010", "SteamApps008",
                    "SteamNetworkingSockets009", "SteamNetworkingUtils003", "SteamNetworking006", "UserStats012",
                    "SteamUser020", "SteamUtils009", "UserStats011", "SteamNetworkingSockets008", "SteamMatchmaking009"]),
]
GATE_DLL = {"HorseFarm": "horsefarm", "Battlerite": "battlerite"}


def load_types():
    t = {}
    with open(TYPES, encoding="utf8") as f:
        for line in f:
            if line.startswith("#") or not line.strip():
                continue
            name, cls, s32, s64, pod, src = line.rstrip("\n").split("|")
            t[name] = (cls, int(s32), int(s64), int(pod), src)
    return t


def spec_key(fn):
    """File name -> (normalised family, version number)."""
    base = fn[:-4]
    m = re.match(r"^(.*?)(?:_?INTERFACE)?(?:_?VERSION)?_?V?(\d+)$", base, re.I)
    if not m:
        m2 = re.match(r"^(.*?)(?:_INTERFACE_VERSION)?$", base, re.I)
        return re.sub(r"[^a-z]", "", m2.group(1).lower()), None
    fam = re.sub(r"[^a-z]", "", m.group(1).lower())
    return fam, int(m.group(2))


def short_name(fn):
    """Name used in the plan for the gate lists, e.g. STEAMUSERSTATS_INTERFACE_VERSION013 -> UserStats013."""
    fam, ver = spec_key(fn)
    return fam, ver


def load_specs():
    specs = {}
    for fn in sorted(os.listdir(SPEC_DIR)):
        if not fn.endswith(".txt"):
            continue
        rows = []
        with open(os.path.join(SPEC_DIR, fn), encoding="utf8") as f:
            for line in f:
                if line.startswith("#") or not line.strip():
                    continue
                p = line.rstrip("\n").split("|")
                rows.append({"idx": int(p[0]), "name": p[1], "count": int(p[2]), "ret": p[3],
                             "params": (p[4] if len(p) > 4 else "").strip()})
        specs[fn[:-4]] = rows
    return specs


def norm_type(t):
    n = t.replace(" ", "")
    if n.startswith("const"):
        n = n[5:]
    return n


def parse_params(text, types):
    """Return list of (typeNorm, is_pointer)."""
    if not text:
        return []
    out = []
    for raw in text.split(","):
        t = raw.strip()
        n = norm_type(t)
        if n in types:
            out.append((n, False))
        elif t.endswith("]") or "*" in t or "&" in t:
            out.append(("*", True))
        else:
            toks = t.split()
            if len(toks) >= 2:
                out.append((norm_type(" ".join(toks[:-1])), False))
            else:
                out.append((n, False))
    return out


def r4(n):
    return (n + 3) // 4 * 4


def width(tn, ptr, types):
    """(bytes on the stack, known) for one parameter."""
    if ptr:
        return 4, True
    ent = types.get(tn)
    if ent is None or ent[0] in ("ABI-UNKNOWN", "unknown"):
        return 4, False
    return r4(ent[1]), True


def derive_row(row, types):
    """Return dict: n, ret (void/eax/edx_eax/st0f/st0d/hidden), hidden, floats, doubles, unknown(bool), why."""
    name, rt = row["name"], row["ret"].strip()
    why = []
    if name.startswith("~"):
        return {"n": 4, "ret": "eax", "hidden": 0, "floats": [], "doubles": [], "unknown": False, "why": "destructor (scalar deleting, flag arg)"}
    if name.startswith("unknown_ret") or norm_type(rt) == "unknown_ret":
        return {"n": 0, "ret": "?", "hidden": 0, "floats": [], "doubles": [], "unknown": True, "why": "unknown_ret row: no real signature"}
    unknown = False
    params = parse_params(row["params"], types)
    if len(params) != row["count"]:
        why.append("param count %d != parsed %d" % (row["count"], len(params)))
        unknown = True
    # return class
    rn = norm_type(rt)
    hidden = 0
    if rn == "" or rn == "void":
        ret = "void"
    elif rn.endswith("*") or rn.endswith("&"):
        ret = "eax"
    else:
        ent = types.get(rn)
        if ent is None:
            ret, unknown = "?", True
            why.append("return type %s not in the table" % rn)
        else:
            cls, s32, s64, pod, src = ent
            if rn == "float":
                ret = "st0f"
            elif rn == "double":
                ret = "st0d"
            elif cls in ("class",):
                ret, hidden = "hidden", 1
            elif cls in ("struct",):
                if not pod or s32 > 8 or s32 not in (1, 2, 4, 8):
                    ret, hidden = "hidden", 1
                else:
                    ret = "edx_eax" if s32 == 8 else "eax"
            elif cls == "ABI-UNKNOWN":
                ret, hidden = "hidden", 1          # provisional: every unknown struct in the table is a >8 byte struct
                unknown = True
                why.append("return type %s has no confirmed layout (assumed hidden)" % rn)
            elif cls in ("u64", "i64"):
                ret = "edx_eax"
            else:
                ret = "eax"
    n = 4 if hidden else 0
    floats, doubles = [], []
    for tn, ptr in params:
        w, known = width(tn, ptr, types)
        if not known:
            unknown = True
            why.append("parameter type %s has no known width" % tn)
        if tn == "float" and not ptr:
            floats.append(n)
        if tn == "double" and not ptr:
            doubles.append(n)
        n += w
    return {"n": n, "ret": ret, "hidden": hidden, "floats": floats, "doubles": doubles, "unknown": unknown, "why": "; ".join(why)}


def triage(d, w, reasons):
    """Rule-based first classification of a review row (a reviewer still confirms it)."""
    kinds = {r.split(" ")[0] for r in reasons}
    if kinds == {"name"}:
        return "name only: no ABI effect"
    if "hidden" in kinds and d["hidden"] == 0 and str(w["hidden"]) == "1" and d["ret"] in ("eax", "edx_eax"):
        return "real difference: small struct returned through a hidden pointer by Valve's wrapper, derived rule says register"
    return "unclassified: needs a reviewer"


def wrapper_index(rows):
    """(family lower, version int, slot) -> list of wrapper rows."""
    idx = {}
    for r in rows:
        if r["slot"] == "":
            continue
        key = (re.sub(r"[^a-z]", "", r["family"].lower()), int(r["version"]), int(r["slot"]))
        idx.setdefault(key, []).append(r)
    return idx


def main():
    types = load_types()
    specs = load_specs()
    wrows = fw.extract_all()
    ok, bad = fw.check_known(wrows)
    if bad:
        for b in bad:
            print("KNOWN-ANSWER FAIL: %s [%s] %s" % b)
        sys.exit(2)
    widx = wrapper_index(wrows)
    spec_rows_total = 0
    for fn in sorted(os.listdir(SPEC_DIR)):
        if fn.endswith(".txt"):
            with open(os.path.join(SPEC_DIR, fn), encoding="utf8") as f:
                spec_rows_total += sum(1 for l in f if l.strip() and not l.startswith("#"))

    abi_cols = ["spec", "idx", "name", "ret_type", "params", "derived_n", "derived_ret", "derived_hidden", "derived_float_offsets",
                "derived_double_offsets", "wrapper_dlls", "wrapper_n", "wrapper_hidden", "wrapper_ret", "wrapper_float_offsets",
                "wrapper_double_offsets", "wrapper_name", "status", "review", "note"]
    out_rows = []
    review = []
    cover = {}                      # spec -> counts
    for spec in sorted(specs):
        fam, ver = spec_key(spec + ".txt")
        cv = cover.setdefault(spec, {"methods": 0, "verified": 0, "derived": 0, "unknown": 0, "dlls": set(), "review": 0})
        for row in specs[spec]:
            d = derive_row(row, types)
            ws = [w for w in widx.get((fam, ver, row["idx"]), [])] if ver is not None else []
            clean = [w for w in ws if w["extraction"] == "clean"]
            agree, disagree = [], []
            for w in clean:
                reasons = []
                if int(w["n"]) != d["n"]:
                    reasons.append("N derived %d%s wrapper %s" % (d["n"], " (provisional)" if d["unknown"] else "", w["n"]))
                if int(w["hidden"]) != d["hidden"]:
                    reasons.append("hidden derived %d wrapper %s" % (d["hidden"], w["hidden"]))
                wf = [int(x) for x in w["float_args"].split(",") if x != ""]
                wd = [int(x) for x in w["double_args"].split(",") if x != ""]
                bad_f = [x for x in wf if x not in d["floats"]]
                bad_d = [x for x in wd if x not in d["doubles"]]
                if bad_f:
                    reasons.append("float arg offsets wrapper %s not float in derived %s" % (bad_f, d["floats"]))
                if bad_d:
                    reasons.append("double arg offsets wrapper %s not double in derived %s" % (bad_d, d["doubles"]))
                if w["method"] != row["name"]:
                    reasons.append("name derived %s wrapper %s" % (row["name"], w["method"]))
                if reasons:
                    disagree.append((w, reasons))
                else:
                    agree.append(w)
            note = d["why"]
            row_review = 0
            for w, reasons in disagree:
                row_review = 1
                review.append({"spec": spec, "idx": row["idx"], "name": row["name"], "dll": w["dll"], "export": w["export"],
                               "kind": "+".join(sorted({r.split(" ")[0] for r in reasons})), "derived_n": d["n"],
                               "wrapper_n": w["n"], "derived_hidden": d["hidden"], "wrapper_hidden": w["hidden"],
                               "derived_ret": d["ret"], "wrapper_ret": w["ret_class"], "extraction": w["extraction"],
                               "detail": "; ".join(reasons), "triage": triage(d, w, reasons)})
            for w in ws:
                if w["extraction"] != "clean":
                    note = (note + "; " if note else "") + "wrapper %s unexplained (%s)" % (w["dll"], w["note"])
            if agree and not disagree:
                status = "verified"
            elif d["unknown"]:
                status = "ABI-UNKNOWN"
            else:
                status = "derived"
            w0 = (agree or [w for w, _ in disagree] or [None])[0]
            out_rows.append({
                "spec": spec, "idx": row["idx"], "name": row["name"], "ret_type": row["ret"], "params": row["params"],
                "derived_n": d["n"], "derived_ret": d["ret"], "derived_hidden": d["hidden"],
                "derived_float_offsets": ",".join(map(str, d["floats"])), "derived_double_offsets": ",".join(map(str, d["doubles"])),
                "wrapper_dlls": ",".join(sorted({w["dll"] for w in clean})), "wrapper_n": w0["n"] if w0 else "",
                "wrapper_hidden": w0["hidden"] if w0 else "", "wrapper_ret": w0["ret_class"] if w0 else "",
                "wrapper_float_offsets": w0["float_args"] if w0 else "", "wrapper_double_offsets": w0["double_args"] if w0 else "",
                "wrapper_name": w0["method"] if w0 else "", "status": status, "review": row_review, "note": note})
            cv["methods"] += 1
            cv[{"verified": "verified", "derived": "derived", "ABI-UNKNOWN": "unknown"}[status]] += 1
            cv["review"] += row_review
            for w in clean:
                cv["dlls"].add(w["dll"])

    # ---- call-site evidence, then sibling versions
    by_spec_idx = {(r["spec"], r["idx"]): r for r in out_rows}
    good, errs = ce.check()
    if errs:
        for e in errs:
            print("CALL-SITE EVIDENCE FAIL: " + e)
        sys.exit(5)
    for ev in good:
        spec = next((sp for sp in specs if sp.lower() == ev["spec"].lower()), None)
        r = by_spec_idx.get((spec, ev["idx"]))
        if r is not None and r["wrapper_ret"] == "callsite" and r["wrapper_n"] == ev["n"]:      # a second DLL shows the same call
            r["wrapper_dlls"] = ",".join(sorted(set(r["wrapper_dlls"].split(",")) | {ev["dll"]}))
            continue
        if r is None or r["status"] != "derived" or r["derived_n"] != ev["n"]:
            print("CALL-SITE EVIDENCE does not fit the ledger row: %s:%d (%s)" % (ev["spec"], ev["idx"], r["status"] + " N=" + str(r["derived_n"]) if r else "no row"))
            sys.exit(5)
        r.update(status="verified", wrapper_dlls=ev["dll"], wrapper_n=ev["n"], wrapper_hidden=r["derived_hidden"], wrapper_ret="callsite",
                 wrapper_name=r["name"], note=(r["note"] + "; " if r["note"] else "") + "verified by call site: " + ev["note"])
        r["primary"] = True
    for r in out_rows:
        if r["status"] == "verified" and "primary" not in r:
            r["primary"] = True
    prim = {}
    for r in out_rows:
        if r["status"] == "verified":
            fam, ver = spec_key(r["spec"] + ".txt")
            prim.setdefault((fam, r["idx"], r["name"], r["params"].replace(" ", ""), r["ret_type"].replace(" ", ""), r["derived_n"], r["derived_ret"], r["derived_hidden"],
                             r["derived_float_offsets"], r["derived_double_offsets"]), r)
    sib = 0
    for r in out_rows:
        if r["status"] != "derived" or r["review"]:
            continue
        fam, ver = spec_key(r["spec"] + ".txt")
        src = prim.get((fam, r["idx"], r["name"], r["params"].replace(" ", ""), r["ret_type"].replace(" ", ""), r["derived_n"], r["derived_ret"], r["derived_hidden"],
                        r["derived_float_offsets"], r["derived_double_offsets"]))
        if src is None or src["spec"] == r["spec"]:
            continue
        r.update(status="verified", wrapper_dlls=src["wrapper_dlls"], wrapper_n=src["wrapper_n"], wrapper_hidden=src["wrapper_hidden"], wrapper_ret=src["wrapper_ret"],
                 wrapper_float_offsets=src["wrapper_float_offsets"], wrapper_double_offsets=src["wrapper_double_offsets"], wrapper_name=src["wrapper_name"],
                 note=(r["note"] + "; " if r["note"] else "") + "verified by sibling %s:%d" % (src["spec"], src["idx"]))
        sib += 1
    # coverage counters again from the final statuses
    for cv in cover.values():
        cv.update(verified=0, derived=0, unknown=0)
    for r in out_rows:
        cv = cover[r["spec"]]
        cv[{"verified": "verified", "derived": "derived", "ABI-UNKNOWN": "unknown"}[r["status"]]] += 1
        if r["status"] == "verified" and r["wrapper_dlls"]:
            cv["dlls"].update(r["wrapper_dlls"].split(","))
    print("call-site evidence rows: %d; rows verified by a sibling version: %d" % (len(good), sib))

    total = len(out_rows)
    sums = {s: sum(1 for r in out_rows if r["status"] == s) for s in ("verified", "derived", "ABI-UNKNOWN")}
    with open(os.path.join(HERE, "flat_wrapper_abi.tsv"), "w", encoding="utf8", newline="\n") as f:
        f.write("\t".join(abi_cols) + "\n")
        for r in out_rows:
            f.write("\t".join(str(r[c]) for c in abi_cols) + "\n")
    rcols = ["spec", "idx", "name", "dll", "export", "kind", "derived_n", "wrapper_n", "derived_hidden", "wrapper_hidden",
             "derived_ret", "wrapper_ret", "extraction", "detail", "triage"]
    review.sort(key=lambda r: (r["spec"], r["idx"], r["dll"]))
    with open(os.path.join(HERE, "flat_wrapper_review.tsv"), "w", encoding="utf8", newline="\n") as f:
        f.write("\t".join(rcols) + "\n")
        for r in review:
            f.write("\t".join(str(r[c]) for c in rcols) + "\n")

    # coverage report
    by_key = {}
    for spec in specs:
        by_key[spec_key(spec + ".txt")] = spec
    lines = ["# spec version -> methods verified/derived/ABI-UNKNOWN (wrapper-covered versions come from the three x86 steam_api.dll copies)",
             "# columns: spec|methods|verified|derived|unknown|review rows|wrapper dlls"]
    for spec in sorted(cover):
        c = cover[spec]
        lines.append("%s|%d|%d|%d|%d|%d|%s" % (spec, c["methods"], c["verified"], c["derived"], c["unknown"], c["review"], ",".join(sorted(c["dlls"])) or "-"))
    lines.append("# total|%d|%d|%d|%d" % (total, sums["verified"], sums["derived"], sums["ABI-UNKNOWN"]))
    lines.append("")
    lines.append("# gate games: versions the game requests (explicit), then the rest of the versions its steam_api.dll lists")
    accs = fw.list_accessors()
    short_re = re.compile(r"^(Steam)?([A-Za-z]+?)(\d{3})$")
    for game, names in GATE:
        lines.append("# %s requested" % game)
        for nm in names:
            m = short_re.match(nm)
            famtok = re.sub(r"[^a-z]", "", m.group(2).lower())
            ver = int(m.group(3))
            spec = None
            for k, s in by_key.items():
                if k[1] == ver and (k[0] == "steam" + famtok or k[0] == famtok):
                    spec = s
                    break
            if spec is None:
                lines.append("%s|%s|no spec file" % (game, nm))
                continue
            c = cover[spec]
            gate_ok = "GATE-OK" if c["unknown"] == 0 and c["derived"] == 0 and c["review"] == 0 else "GATE-OPEN"
            lines.append("%s|%s|%s|methods %d|verified %d|derived %d|unknown %d|review %d|dlls %s|%s" % (
                game, nm, spec, c["methods"], c["verified"], c["derived"], c["unknown"], c["review"], ",".join(sorted(c["dlls"])) or "-", gate_ok))
        lines.append("# %s: the rest of the versions its DLL lists" % game)
        requested = set()
        for nm in names:
            m = short_re.match(nm)
            requested.add((re.sub(r"[^a-z]", "", m.group(2).lower()), int(m.group(3))))
        for fam in sorted(accs[GATE_DLL[game]]):
            ver = int(accs[GATE_DLL[game]][fam])
            famk = re.sub(r"[^a-z]", "", ("Steam" + fam).lower())
            if (famk[5:], ver) in requested or (famk, ver) in requested:
                continue
            spec = by_key.get((famk, ver))
            if spec is None:
                lines.append("%s|Steam%s%03d|no spec file" % (game, fam, ver))
                continue
            c = cover[spec]
            lines.append("%s|Steam%s%03d|%s|methods %d|verified %d|derived %d|unknown %d|review %d" % (
                game, fam, ver, spec, c["methods"], c["verified"], c["derived"], c["unknown"], c["review"]))
    with open(os.path.join(HERE, "abi_coverage.txt"), "w", encoding="utf8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")

    print("known answers: %d pass" % ok)
    print("spec rows: %d; derived rows: %d" % (spec_rows_total, total))
    print("verified %d, derived %d, ABI-UNKNOWN %d (sum %d)" % (sums["verified"], sums["derived"], sums["ABI-UNKNOWN"], sum(sums.values())))
    print("review rows: %d" % len(review))
    allow_name_only = "--allow-name-only" in sys.argv
    real = [r for r in review if r["triage"] != "name only: no ABI effect"]
    names = [r for r in review if r["triage"] == "name only: no ABI effect"]
    if real or (names and not allow_name_only):
        print("REVIEW LIST NOT RESOLVED: %d real difference(s), %d name-only row(s)%s" % (
            len(real), len(names), "" if allow_name_only else " (pass --allow-name-only to accept the name-only rows)"))
        sys.exit(4)
    if total != spec_rows_total or sum(sums.values()) != total:
        print("COUNT MISMATCH")
        sys.exit(3)


if __name__ == "__main__":
    main()
