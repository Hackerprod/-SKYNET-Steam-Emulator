#!/usr/bin/env python3
"""Extract the interface-call ABI (vtable slot, stack size N, return class) from the flat-API wrappers
`SteamAPI_ISteam<Family>_<Method>` of 32-bit Valve steam_api.dll files.

Method (no "count the pushes" shortcut): the stack pointer is tracked symbolically from function entry to the
vtable call (push / pop / sub / add / lea / mov [esp+k] / fstp [esp+k] / frame setup), the outgoing argument block is
the run of written words that starts at ESP at the call, and it ends at the first word that is a saved register, an
unwritten word or a frame local whose address was taken. Anything the tracker cannot account for makes the row
`unexplained`; such rows are never used as authority.

The three DLLs are read in place, read-only (pefile), never loaded. Output is deterministic (no times, no paths).
Usage: python -I flat_wrappers.py [--out DIR]   (writes flat_wrappers.tsv, runs known_answers.tsv first)
"""
import os
import re
import sys

import pefile
from capstone import Cs, CS_ARCH_X86, CS_MODE_32
from capstone.x86 import X86_OP_IMM, X86_OP_MEM, X86_OP_REG

HERE = os.path.dirname(os.path.abspath(__file__))

INPUTS = [
    ("battlerite", r"D:\TestGames\battlerite\Battlerite_Data\Plugins\steam_api.dll"),
    ("horsefarm", r"D:\TestGames\horsefarmsteam\HorseFarm_Data\Plugins\x86\steam_api.dll"),
    ("swnet", r"D:\TestGames\swnet\Windows-x86\steam_api.dll"),
]

COLS = ["dll", "export", "family", "version", "method", "slot", "n", "ret_class", "hidden", "float_args",
        "double_args", "in_bytes", "extraction", "note"]

CALLEE_SAVED = ("ebx", "esi", "edi", "ebp")
REG32 = ("eax", "ebx", "ecx", "edx", "esi", "edi", "ebp", "esp")


class Unexplained(Exception):
    pass


def _reg_name(insn, op):
    return insn.reg_name(op.reg)


def _mem(insn, op):
    m = op.mem
    base = insn.reg_name(m.base) if m.base else None
    index = insn.reg_name(m.index) if m.index else None
    return base, index, m.disp


class Tracker:
    """One linear pass over a wrapper. Raises Unexplained on anything it cannot account for."""

    def __init__(self):
        self.esp = 0                    # offset from the entry ESP (0 = return address)
        self.regs = {}                  # reg -> ('in',X) | ('vptr',X) | ('fn',disp,X) | ('addr',off)
        self.defined = set()            # registers written by a non-push instruction
        self.ebp = None
        self.written = {}               # word offset -> tag
        self.taken = []                 # frame offsets whose address was taken (lea)
        self.fl = {}                    # stack offset -> 'f' / 'd'
        self.max_in = 0                 # highest [ebp+X] byte read (X>=8) + its width
        self.this_off = None
        self.call = None                # (slot, esp_at_call)
        self.post_calls = 0
        self.post = []                  # mnemonics after the call
        self.end = None                 # 'ret' | 'jmp'
        self.hidden_ptr_first = False
        self.post_deref = False
        self.post_x87 = False
        self.post_edx = False

    # ---- helpers
    def _ebp_to_off(self, disp):
        if self.ebp is None:
            raise Unexplained("ebp not a frame pointer")
        return self.ebp + disp

    def _mark_write(self, off, size, tag):
        for o in range(off, off + size, 4):
            self.written[o] = tag

    def _note_in_read(self, base, disp, size):
        if base == "ebp" and self.ebp is not None and disp >= 8:
            self.max_in = max(self.max_in, disp + size)

    def _mem_esp_off(self, base, index, disp):
        if index:
            raise Unexplained("indexed esp store")
        if base == "esp":
            return self.esp + disp
        if base == "ebp":
            return self._ebp_to_off(disp)
        raise Unexplained("store base " + str(base))

    def run(self, insns):
        seen_call = False
        for ins in insns:
            mn, ops = ins.mnemonic, ins.operands
            if seen_call:
                self._post(ins)
                if self.end:
                    break
                continue
            if mn in ("nop", "int3"):
                continue
            if mn == "push":
                op = ops[0]
                if op.type == X86_OP_REG:
                    r = _reg_name(ins, op)
                    val = self.regs.get(r)
                    tag = "save:" + r if (r in CALLEE_SAVED and r not in self.defined) else "arg:" + r
                    self.esp -= 4
                    if val and val[0] == "addr":
                        self.taken.append(val[1])
                        self.written[self.esp] = "arg:addr:%d" % val[1]
                    else:
                        self.written[self.esp] = tag
                elif op.type == X86_OP_MEM:
                    base, index, disp = _mem(ins, op)
                    self._note_in_read(base, disp, 4)
                    self.esp -= 4
                    self.written[self.esp] = "arg:mem"
                else:
                    self.esp -= 4
                    self.written[self.esp] = "arg:imm"
                if ops[0].type == X86_OP_REG and _reg_name(ins, ops[0]) == "ebp" and self.ebp is None and self.esp == -4:
                    pass
            elif mn == "pop":
                self.esp += 4
                if ops[0].type == X86_OP_REG:
                    self.regs.pop(_reg_name(ins, ops[0]), None)
                    self.defined.add(_reg_name(ins, ops[0]))
            elif mn == "mov" and ops[0].type == X86_OP_REG and _reg_name(ins, ops[0]) == "ebp" and \
                    ops[1].type == X86_OP_REG and _reg_name(ins, ops[1]) == "esp":
                self.ebp = self.esp
            elif mn == "mov" and ops[0].type == X86_OP_REG and _reg_name(ins, ops[0]) == "esp":
                if ops[1].type == X86_OP_REG and _reg_name(ins, ops[1]) == "ebp" and self.ebp is not None:
                    self.esp = self.ebp          # frame teardown (only legal after the call; before it, flagged)
                    raise Unexplained("esp reloaded before the call")
                raise Unexplained("esp written")
            elif mn in ("sub", "add") and ops[0].type == X86_OP_REG and _reg_name(ins, ops[0]) == "esp":
                if ops[1].type != X86_OP_IMM:
                    raise Unexplained("esp adjusted by non-immediate")
                self.esp += -ops[1].imm if mn == "sub" else ops[1].imm
            elif mn == "lea" and ops[0].type == X86_OP_REG:
                dst = _reg_name(ins, ops[0])
                base, index, disp = _mem(ins, ops[1])
                if index:
                    self.regs.pop(dst, None)
                elif base == "ebp":
                    self.regs[dst] = ("addr", self._ebp_to_off(disp))
                elif base == "esp":
                    self.regs[dst] = ("addr", self.esp + disp)
                else:
                    self.regs.pop(dst, None)
                self.defined.add(dst)
            elif mn == "mov" and ops[0].type == X86_OP_REG and ops[1].type == X86_OP_MEM:
                dst = _reg_name(ins, ops[0])
                base, index, disp = _mem(ins, ops[1])
                self.defined.add(dst)
                if ops[0].size != 4:
                    self.regs.pop(dst, None)
                    self._note_in_read(base, disp, ops[1].size)
                elif base == "ebp" and not index and self.ebp is not None and disp >= 8:
                    self.regs[dst] = ("in", disp)
                    self.max_in = max(self.max_in, disp + 4)
                elif base and not index and base in self.regs and self.regs[base][0] == "in" and disp == 0:
                    self.regs[dst] = ("vptr", self.regs[base][1])
                elif base and not index and base in self.regs and self.regs[base][0] == "vptr":
                    self.regs[dst] = ("fn", disp, self.regs[base][1])
                else:
                    self.regs.pop(dst, None)
                    self._note_in_read(base, disp, 4)
            elif mn == "mov" and ops[0].type == X86_OP_REG and ops[1].type == X86_OP_REG and \
                    _reg_name(ins, ops[1]) == "esp":
                # register aliasing the stack top (by-value struct copy into freshly reserved argument space)
                self.regs[_reg_name(ins, ops[0])] = ("sp", self.esp)
                self.defined.add(_reg_name(ins, ops[0]))
            elif mn == "mov" and ops[0].type == X86_OP_REG and ops[1].type == X86_OP_REG:
                dst, src = _reg_name(ins, ops[0]), _reg_name(ins, ops[1])
                self.defined.add(dst)
                if src in self.regs and ops[0].size == 4:
                    self.regs[dst] = self.regs[src]
                else:
                    self.regs.pop(dst, None)
            elif mn == "mov" and ops[0].type == X86_OP_MEM:
                base, index, disp = _mem(ins, ops[0])
                if base in self.regs and self.regs[base][0] == "sp" and not index:
                    off = self.regs[base][1] + disp
                elif base not in ("esp", "ebp") or index:
                    raise Unexplained("store through " + str(base))
                else:
                    off = self._mem_esp_off(base, index, disp)
                src = ops[1]
                if src.type == X86_OP_REG:
                    v = self.regs.get(_reg_name(ins, src))
                    if v and v[0] == "addr":
                        self.taken.append(v[1])
                self._mark_write(off, max(4, ops[0].size), "store")
            elif mn in ("fstp", "fst") and ops[0].type == X86_OP_MEM:
                base, index, disp = _mem(ins, ops[0])
                off = self._mem_esp_off(base, index, disp)
                size = ops[0].size
                if size not in (4, 8):
                    raise Unexplained("x87 store of size %d" % size)
                self._mark_write(off, size, "fstore")
                self.fl[off] = "f" if size == 4 else "d"
            elif mn in ("fld", "fild") and ops and ops[0].type == X86_OP_MEM:
                base, index, disp = _mem(ins, ops[0])
                self._note_in_read(base, disp, ops[0].size)
            elif mn in ("movss", "movsd", "movq", "movlps", "movaps", "movups"):
                for o in ops:
                    if o.type == X86_OP_MEM:
                        b, i, d = _mem(ins, o)
                        if o is ops[0] and (b == "esp" or i or (b in self.regs and self.regs[b][0] == "sp")):
                            raise Unexplained("SSE store into argument space")
                        self._note_in_read(b, d, o.size)
            elif mn in ("xor", "and", "or", "test", "cmp", "movzx", "movsx", "cdq", "inc", "dec", "neg", "not",
                        "shl", "shr", "sar", "imul", "sbb", "adc") and not any(
                    o.type == X86_OP_REG and _reg_name(ins, o) == "esp" for o in ops):
                if ops and ops[0].type == X86_OP_REG:
                    self.regs.pop(_reg_name(ins, ops[0]), None)
                    self.defined.add(_reg_name(ins, ops[0]))
                for o in ops:
                    if o.type == X86_OP_MEM:
                        b, i, d = _mem(ins, o)
                        self._note_in_read(b, d, o.size)
            elif mn == "call":
                seen_call = True
                self._on_call(ins)
            elif mn in ("jmp",):
                # tail jump into the vtable (frame already torn down)
                self._on_tail(ins)
                self.end = "jmp"
                break
            elif mn == "ret":
                raise Unexplained("ret before any vtable call")
            elif mn.startswith("j") or mn in ("loop", "rep", "repne", "repe") or mn.startswith("rep"):
                raise Unexplained("branch/loop before the call: " + mn)
            else:
                raise Unexplained("unhandled instruction: " + mn)
        if self.call is None and self.end != "jmp":
            raise Unexplained("no vtable call found")

    def _slot_of(self, ins, op):
        if op.type == X86_OP_REG:
            v = self.regs.get(_reg_name(ins, op))
            if v and v[0] == "fn":
                self.this_off = v[2]
                return v[1]
            raise Unexplained("call through a register that is not a vtable entry")
        if op.type == X86_OP_MEM:
            base, index, disp = _mem(ins, op)
            v = self.regs.get(base) if base and not index else None
            if v and v[0] == "vptr":
                self.this_off = v[1]
                return disp
        raise Unexplained("call target is not a vtable slot")

    def _on_call(self, ins):
        slot = self._slot_of(ins, ins.operands[0])
        if slot % 4:
            raise Unexplained("slot displacement not a multiple of 4")
        self.call = (slot // 4, self.esp)

    def _on_tail(self, ins):
        slot = self._slot_of(ins, ins.operands[0])
        if slot % 4:
            raise Unexplained("slot displacement not a multiple of 4")
        self.call = (slot // 4, None)

    def _post(self, ins):
        mn, ops = ins.mnemonic, ins.operands
        if mn == "ret":
            self.end = "ret"
            return
        if mn == "call" or mn.startswith("j") or mn.startswith("rep"):
            # rep movsd copying a returned struct into the wrapper's own hidden buffer is a plain copy
            if mn.startswith("rep"):
                self.post_deref = True
                return
            raise Unexplained("branch/call after the vtable call: " + mn)
        if mn in ("fld", "fstp", "fst", "fild", "fistp", "fxch", "fchs"):
            self.post_x87 = True
        for o in ops:
            if o.type == X86_OP_REG and _reg_name(ins, o) in ("edx", "dx", "dl") and mn not in ("pop",):
                self.post_edx = True
            if o.type == X86_OP_MEM:
                base, index, disp = _mem(ins, o)
                if base in ("eax", "edx", "ecx", "esi") and mn in ("mov", "movzx", "movsx", "movsd", "movq", "movups", "movaps", "lea", "fld", "fild"):
                    self.post_deref = True


def analyse(insns):
    """Return a dict with n, slot, hidden, ret_class, float/double arg offsets, in_bytes; raises Unexplained."""
    t = Tracker()
    t.run(insns)
    slot, esp_call = t.call
    res = {"slot": slot, "n": 0, "hidden": 0, "float_args": [], "double_args": [], "in_bytes": ""}
    if esp_call is None:
        n = 0
        if t.max_in > 0 and t.this_off is not None and t.max_in > t.this_off + 4:
            raise Unexplained("tail jump although arguments are read")
        res["in_bytes"] = 0
        res["ret_class"] = "passthru"
        res["n"] = n
        return res
    # outgoing argument block: from ESP at the call upward
    off = esp_call
    boundary = None
    while True:
        tag = t.written.get(off)
        if tag is None or tag.startswith("save:") or any(off >= a for a in t.taken if a >= esp_call):
            boundary = off
            break
        off += 4
        if off > 4096:
            raise Unexplained("argument block runs away")
    n = boundary - esp_call
    # every taken address must lie at or above the boundary (a frame local), never inside the block
    for a in t.taken:
        if esp_call <= a < boundary:
            raise Unexplained("address of a local inside the argument block")
    # words below the boundary that are not part of the block but written as args (stray)
    for w, tag in t.written.items():
        if tag.startswith("arg") and esp_call <= w < boundary:
            continue
    first = t.written.get(esp_call, "")
    hidden = 1 if first.startswith("arg:addr:") else 0
    if not hidden and any(w.startswith("arg:addr:") for w in (t.written.get(o, "") for o in range(esp_call, boundary, 4))):
        raise Unexplained("pointer to a local passed as a non-first argument")
    if hidden and not (t.post_deref or t.post_edx):
        # a local pointer passed first but the result is never read back: treat as an out pointer we cannot classify
        raise Unexplained("first argument is a local pointer but the result is not read back")
    fl = sorted(o - esp_call for o, k in t.fl.items() if k == "f" and esp_call <= o < boundary)
    dl = sorted(o - esp_call for o, k in t.fl.items() if k == "d" and esp_call <= o < boundary)
    if t.this_off is None:
        raise Unexplained("this pointer not identified")
    in_after_this = max(0, t.max_in - (t.this_off + 4))
    expect = n - (4 if hidden else 0)
    if in_after_this != expect:
        raise Unexplained("incoming bytes %d != outgoing bytes %d" % (in_after_this, expect))
    res.update(n=n, hidden=hidden, float_args=fl, double_args=dl, in_bytes=in_after_this)
    if hidden:
        res["ret_class"] = "hidden"
    elif t.post_x87:
        res["ret_class"] = "x87"
    elif t.post_edx:
        res["ret_class"] = "edx_eax"
    else:
        res["ret_class"] = "passthru"
    return res


def load_pe(path):
    pe = pefile.PE(path, fast_load=True)
    pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_EXPORT"]])
    return pe


# ISteamClient has no versioned accessor export; its flat wrappers follow the layout of the SteamClient version the DLL's own
# SteamAPI_Init requests (the string it passes to CreateInterface, and whose slots its own call sites use).
CLIENT_VERSION = {"battlerite": "020", "horsefarm": "021", "swnet": "023"}

ACCESSOR = re.compile(r"^SteamAPI_Steam([A-Za-z0-9]+?)(?:_SteamAPI)?_v(\d+)$")
METHOD = re.compile(r"^SteamAPI_ISteam([A-Za-z0-9]+?)_(.+)$")


def extract_dll(label, path):
    pe = load_pe(path)
    base = pe.OPTIONAL_HEADER.ImageBase
    md = Cs(CS_ARCH_X86, CS_MODE_32)
    md.detail = True
    data = pe.__data__
    exports = sorted(((e.name.decode(), e.address) for e in pe.DIRECTORY_ENTRY_EXPORT.symbols if e.name))
    acc = {}
    for name, _ in exports:
        m = ACCESSOR.match(name)
        if m:
            acc[m.group(1)] = m.group(2)
    rows = []
    for name, rva in exports:
        m = METHOD.match(name)
        if not m:
            continue
        fam, meth = m.group(1), m.group(2)
        if fam == "Client" and label in CLIENT_VERSION:
            acc = dict(acc, Client=CLIENT_VERSION[label])
        # family token may include a leading part of the method when the family has no underscore split; use accessor table
        if fam not in acc:
            # the non-greedy family can be too short for names like ISteamNetworkingMessages_X: retry with longer matches
            continue
        o = pe.get_offset_from_rva(rva)
        code = data[o:o + 512]
        insns = []
        for ins in md.disasm(code, base + rva):
            insns.append(ins)
            if ins.mnemonic == "ret" or (ins.mnemonic == "jmp"):
                break
            if len(insns) > 120:
                break
        row = {"dll": label, "export": name, "family": "Steam" + fam, "version": acc[fam], "method": meth,
               "slot": "", "n": "", "ret_class": "", "hidden": "", "float_args": "", "double_args": "",
               "in_bytes": "", "extraction": "unexplained", "note": ""}
        try:
            r = analyse(insns)
            row.update(slot=r["slot"], n=r["n"], ret_class=r["ret_class"], hidden=r["hidden"],
                       float_args=",".join(map(str, r["float_args"])), double_args=",".join(map(str, r["double_args"])),
                       in_bytes=r["in_bytes"], extraction="clean")
        except Unexplained as ex:
            row["note"] = str(ex)
        rows.append(row)
    return rows


def list_accessors():
    """label -> {family (without the Steam prefix): version string} of the SteamAPI_Steam<Family>_vNNN exports."""
    res = {}
    for label, path in INPUTS:
        pe = load_pe(path)
        acc = {}
        for e in pe.DIRECTORY_ENTRY_EXPORT.symbols:
            if e.name:
                m = ACCESSOR.match(e.name.decode())
                if m:
                    acc[m.group(1)] = m.group(2)
        res[label] = acc
    return res


def extract_all():
    rows = []
    for label, path in INPUTS:
        rows.extend(extract_dll(label, path))
    rows.sort(key=lambda r: (r["dll"], r["export"]))
    return rows


def load_known(path=None):
    path = path or os.path.join(HERE, "known_answers.tsv")
    out = []
    with open(path, encoding="utf8") as f:
        for line in f:
            if not line.strip() or line.startswith("#"):
                continue
            p = line.rstrip("\n").split("\t")
            out.append(p)
    return out


def check_known(rows):
    """Abort the run if any known answer fails. Columns: export, dll, N, hidden(0/1), slot or '-', reasoning."""
    by = {(r["dll"], r["export"]): r for r in rows}
    bad = []
    n_ok = 0
    for p in load_known():
        export, dll, n, hidden = p[0], p[1], int(p[2]), int(p[3])
        slot = p[4]
        r = by.get((dll, export))
        if r is None or r["extraction"] != "clean":
            bad.append((export, dll, "not extracted clean: " + (r["note"] if r else "missing")))
            continue
        if r["n"] != n or r["hidden"] != hidden or (slot != "-" and r["slot"] != int(slot)):
            bad.append((export, dll, "got N=%s hidden=%s slot=%s, expected N=%d hidden=%d slot=%s" % (r["n"], r["hidden"], r["slot"], n, hidden, slot)))
        else:
            n_ok += 1
    return n_ok, bad


def write_rows(rows, path):
    with open(path, "w", encoding="utf8", newline="\n") as f:
        f.write("\t".join(COLS) + "\n")
        for r in rows:
            f.write("\t".join(str(r[c]) for c in COLS) + "\n")


def main():
    out = HERE
    if "--out" in sys.argv:
        out = sys.argv[sys.argv.index("--out") + 1]
    rows = extract_all()
    ok, bad = check_known(rows)
    for b in bad:
        print("KNOWN-ANSWER FAIL: %s [%s] %s" % b)
    if bad:
        print("aborting: %d known answer(s) failed" % len(bad))
        sys.exit(2)
    write_rows(rows, os.path.join(out, "flat_wrappers.tsv"))
    clean = sum(1 for r in rows if r["extraction"] == "clean")
    print("known answers: %d pass, 0 fail" % ok)
    print("wrapper rows: %d (clean %d, unexplained %d)" % (len(rows), clean, len(rows) - clean))


if __name__ == "__main__":
    main()
