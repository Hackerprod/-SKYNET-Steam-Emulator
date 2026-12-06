#!/usr/bin/env python3
"""Checks callsite_evidence.tsv against the bytes of the three x86 steam_api.dll copies (read only, never loaded).

Each row names one call of the DLL's own code through an interface vtable: the instruction at call_rva must be
`call dword ptr [reg + idx*4]`, and between window_rva and call_rva there must be exactly n/4 `push` instructions and no other
stack movement or call. The callee pops what the caller pushed, so n is the slot's stack size N. Returns the rows
(dll, spec, idx, n) for derive_n.py, which reports them as verified (return class stays as derived: a call site cannot show it).
Usage: python -I callsite_evidence.py   (prints the verified rows)
"""
import os
import sys

import pefile
from capstone import Cs, CS_ARCH_X86, CS_MODE_32

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.dont_write_bytecode = True
import flat_wrappers as fw  # noqa: E402


def load_rows():
    rows = []
    with open(os.path.join(HERE, "callsite_evidence.tsv"), encoding="utf8") as f:
        for line in f:
            if not line.strip() or line.startswith("#"):
                continue
            p = line.rstrip("\n").split("\t")
            rows.append({"dll": p[0], "call": int(p[1], 16), "win": int(p[2], 16), "spec": p[3], "idx": int(p[4]), "n": int(p[5]), "note": p[6]})
    return rows


def check(rows=None):
    """Returns (good rows, error strings)."""
    rows = rows if rows is not None else load_rows()
    paths = dict(fw.INPUTS)
    pes = {}
    md = Cs(CS_ARCH_X86, CS_MODE_32)
    good, errs = [], []
    for r in rows:
        if r["dll"] not in pes:
            pes[r["dll"]] = fw.load_pe(paths[r["dll"]])
        pe = pes[r["dll"]]
        base = pe.OPTIONAL_HEADER.ImageBase
        data = pe.get_data(r["win"], r["call"] - r["win"] + 16)
        insns = list(md.disasm(data, base + r["win"]))
        by = {i.address - base: i for i in insns}
        c = by.get(r["call"])
        tag = "%s %s:%d @0x%x" % (r["dll"], r["spec"], r["idx"], r["call"])
        if c is None or c.mnemonic != "call" or not c.op_str.startswith("dword ptr [e") or (" + 0x%x]" % (r["idx"] * 4)) not in c.op_str and not (r["idx"] == 0 and c.op_str.endswith("]") and "+" not in c.op_str):
            errs.append(tag + ": no call [reg+idx*4] at call_rva (" + (c.mnemonic + " " + c.op_str if c else "no instruction") + ")")
            continue
        pushes, bad = 0, None
        for i in insns:
            if r["win"] <= i.address - base < r["call"]:
                if i.mnemonic == "push":
                    pushes += 1
                elif i.mnemonic in ("call", "sub", "add", "jmp", "ret", "leave", "pop") or i.mnemonic.startswith("j"):
                    bad = i.mnemonic + " " + i.op_str
        if bad:
            errs.append(tag + ": stack movement or control flow inside the window (" + bad + ")")
        elif pushes * 4 != r["n"]:
            errs.append(tag + ": %d push(es) in the window, the row says n=%d" % (pushes, r["n"]))
        else:
            good.append(r)
    return good, errs


if __name__ == "__main__":
    g, e = check()
    for r in g:
        print("%s %s:%d N=%d ok" % (r["dll"], r["spec"], r["idx"], r["n"]))
    for x in e:
        print("FAIL " + x)
    sys.exit(1 if e else 0)
