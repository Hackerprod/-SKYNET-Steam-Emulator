#!/usr/bin/env python3
"""Secondary hint only: static parse of the 32-bit steamclient.dll (never loaded). For every
`CAdapterSteam<Family><NNN>` class it walks the vtable (MSVC x86 RTTI) and records, per slot, how the adapter function
ends: `ret N` (N bytes popped), plain `ret` (N = 0), or a tail `jmp` (kind `jmp`, N unknown: never a mismatch).

Output: steamclient_x86_hints.tsv (class, family, version, slot, kind, n).
Usage: python -I steamclient_hints.py [path to steamclient.dll]
"""
import os
import re
import struct
import sys

import pefile
from capstone import Cs, CS_ARCH_X86, CS_MODE_32

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT = r"D:\TestGames\steamcmd\steamclient.dll"
CLASS = re.compile(rb"\.\?AV(CAdapterSteam[A-Za-z]+?)(\d{3})@@\0")


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else DEFAULT
    pe = pefile.PE(path, fast_load=True)
    base = pe.OPTIONAL_HEADER.ImageBase
    data = bytes(pe.__data__)
    secs = [(s.VirtualAddress, max(s.Misc_VirtualSize, s.SizeOfRawData), s.PointerToRawData, s.SizeOfRawData, s.Name.rstrip(b"\0").decode()) for s in pe.sections]

    def off2va(o):
        for v, sz, po, rs, n in secs:
            if po <= o < po + rs:
                return base + v + (o - po)
        return None

    def va2off(va):
        r = va - base
        for v, sz, po, rs, n in secs:
            if v <= r < v + rs:
                return po + (r - v)
        return None

    def in_text(va):
        r = va - base
        return any(n == ".text" and v <= r < v + sz for v, sz, po, rs, n in secs)

    md = Cs(CS_ARCH_X86, CS_MODE_32)
    rows = []
    seen = set()
    for m in CLASS.finditer(data):
        family, ver = m.group(1).decode(), m.group(2).decode()
        cls = family + ver
        if cls in seen:
            continue
        td_va = off2va(m.start() - 8)                      # TypeDescriptor: vftable ptr, spare, name
        if td_va is None:
            continue
        pat = struct.pack("<I", td_va)
        col = None
        for mm in re.finditer(re.escape(pat), data):
            c = mm.start() - 12                              # COL: signature, offset, cdOffset, pTypeDescriptor, pClassDescriptor
            if c < 0:
                continue
            sig, off, cd = struct.unpack("<III", data[c:c + 12])
            if sig == 0 and off == 0 and cd == 0:
                col = off2va(c)
                break
        if col is None:
            continue
        vt = None
        for mm in re.finditer(re.escape(struct.pack("<I", col)), data):
            o = mm.start() + 4
            first = struct.unpack("<I", data[o:o + 4])[0]
            if in_text(first):
                vt = o
                break
        if vt is None:
            continue
        seen.add(cls)
        slot = 0
        o = vt
        while True:
            fva = struct.unpack("<I", data[o:o + 4])[0]
            if not in_text(fva):
                break
            fo = va2off(fva)
            kind, n = "other", ""
            for ins in md.disasm(data[fo:fo + 160], fva):
                if ins.mnemonic == "ret":
                    kind = "ret"
                    n = int(ins.op_str, 0) if ins.op_str else 0
                    break
                if ins.mnemonic == "jmp":
                    kind = "jmp"
                    break
            rows.append((cls, family, ver, slot, kind, n))
            slot += 1
            o += 4
            if slot > 600:
                break
    rows.sort(key=lambda r: (r[0], r[3]))
    with open(os.path.join(HERE, "steamclient_x86_hints.tsv"), "w", encoding="utf8", newline="\n") as f:
        f.write("class\tfamily\tversion\tslot\tkind\tn\n")
        for r in rows:
            f.write("\t".join(str(x) for x in r) + "\n")
    print("classes %d, slots %d (ret %d, jmp %d, other %d)" % (
        len(seen), len(rows), sum(1 for r in rows if r[4] == "ret"), sum(1 for r in rows if r[4] == "jmp"),
        sum(1 for r in rows if r[4] == "other")))


if __name__ == "__main__":
    main()
