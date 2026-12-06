#!/usr/bin/env python3
"""Read struct layouts out of a managed Steamworks.NET assembly by METADATA ONLY (ECMA-335 tables parsed with
pefile + struct; the assembly is never loaded, never executed) and write
  struct_layouts_x86.tsv       one row per field: struct, size/offsets for an x86 and an x64 interpretation, pack, callback id
  ../../../SKYNET.Hook/abi/abi_types.txt   the type table (typeName|class|size32|size64|pod|source) used by derive_n.py
  layout_audit_checklist.txt   structs the hook posts or reads through game pointers, with source and status

Layout rule: marshalled (native) sequential layout. Field alignment = min(natural alignment, Pack); a nested struct
aligns to min(its largest member alignment, its own Pack); the default Pack is 8; an explicit ClassSize pads the end.
Usage: python -I struct_dump.py
"""
import os
import re
import struct
import sys

import pefile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", "..", ".."))
DLL = r"D:\TestGames\horsefarmsteam\HorseFarm_Data\Managed\com.rlabrecque.steamworks.net.dll"

# ---------------------------------------------------------------- ECMA-335 reader
CODED = {
    "TypeDefOrRef": (2, [2, 1, 27]),
    "HasConstant": (2, [4, 8, 23]),
    "HasCustomAttribute": (5, [6, 4, 1, 2, 8, 9, 10, 0, 14, 23, 20, 17, 26, 27, 32, 35, 38, 39, 40, 42, 44, 43]),
    "HasFieldMarshal": (1, [4, 8]),
    "HasDeclSecurity": (2, [2, 6, 32]),
    "MemberRefParent": (3, [2, 1, 26, 6, 27]),
    "HasSemantics": (1, [20, 23]),
    "MethodDefOrRef": (1, [6, 10]),
    "MemberForwarded": (1, [4, 6]),
    "Implementation": (2, [38, 35, 39]),
    "CustomAttributeType": (3, [None, None, 6, 10, None]),
    "ResolutionScope": (2, [0, 26, 35, 1]),
    "TypeOrMethodDef": (1, [2, 6]),
}
# column kinds: int = fixed bytes, 'S'/'G'/'B' heap index, ('T', table) simple index, ('C', name) coded index
SCHEMA = {
    0: [2, "S", "G", "G", "G"], 1: [("C", "ResolutionScope"), "S", "S"],
    2: [4, "S", "S", ("C", "TypeDefOrRef"), ("T", 4), ("T", 6)], 3: [("T", 4)], 4: [2, "S", "B"], 5: [("T", 6)],
    6: [4, 2, 2, "S", "B", ("T", 8)], 7: [("T", 8)], 8: [2, 2, "S"], 9: [("T", 2), ("C", "TypeDefOrRef")],
    10: [("C", "MemberRefParent"), "S", "B"], 11: [2, ("C", "HasConstant"), "B"],
    12: [("C", "HasCustomAttribute"), ("C", "CustomAttributeType"), "B"], 13: [("C", "HasFieldMarshal"), "B"],
    14: [2, ("C", "HasDeclSecurity"), "B"], 15: [2, 4, ("T", 2)], 16: [4, ("T", 4)], 17: ["B"],
    18: [("T", 2), ("T", 20)], 19: [("T", 20)], 20: [2, "S", ("C", "TypeDefOrRef")], 21: [("T", 2), ("T", 23)],
    22: [("T", 23)], 23: [2, "S", "B"], 24: [2, ("T", 6), ("C", "HasSemantics")],
    25: [("T", 2), ("C", "MethodDefOrRef"), ("C", "MethodDefOrRef")], 26: ["S"], 27: ["B"],
    28: [2, ("C", "MemberForwarded"), "S", ("T", 26)], 29: [4, ("T", 4)], 30: [4, 4], 31: [4],
    32: [4, 2, 2, 2, 2, 4, "B", "S", "S"], 33: [4], 34: [4, 4, 4], 35: [2, 2, 2, 2, 4, "B", "S", "S", "B"],
    36: [4, ("T", 35)], 37: [4, 4, 4, ("T", 35)], 38: [4, "S", "B"], 39: [4, 4, "S", "S", ("C", "Implementation")],
    40: [4, 4, "S", ("C", "Implementation")], 41: [("T", 2), ("T", 2)], 42: [2, 2, ("C", "TypeOrMethodDef"), "S"],
    43: [("C", "MethodDefOrRef"), "B"], 44: [("T", 42), ("C", "TypeDefOrRef")],
}


class Meta:
    def __init__(self, path):
        pe = pefile.PE(path, fast_load=True)
        pe.parse_data_directories(directories=[14])
        cor = pe.OPTIONAL_HEADER.DATA_DIRECTORY[14]
        data = bytes(pe.__data__)
        cl = pe.get_offset_from_rva(cor.VirtualAddress)
        md_rva = struct.unpack_from("<I", data, cl + 8)[0]
        md = pe.get_offset_from_rva(md_rva)
        if data[md:md + 4] != b"BSJB":
            raise ValueError("no metadata root")
        vlen = struct.unpack_from("<I", data, md + 12)[0]
        p = md + 16 + vlen
        nstreams = struct.unpack_from("<H", data, p + 2)[0]
        p += 4
        self.streams = {}
        for _ in range(nstreams):
            off, size = struct.unpack_from("<II", data, p)
            q = p + 8
            end = data.index(b"\0", q)
            name = data[q:end].decode()
            self.streams[name] = data[md + off:md + off + size]
            p = (end + 1 + 3) & ~3
        self.strings = self.streams["#Strings"]
        self.blob = self.streams["#Blob"]
        self._tables(self.streams.get("#~") or self.streams["#-"])

    def _tables(self, t):
        heap = t[6]
        self.hs = {"S": 4 if heap & 1 else 2, "G": 4 if heap & 2 else 2, "B": 4 if heap & 4 else 2}
        valid = struct.unpack_from("<Q", t, 8)[0]
        p = 24
        rows = {}
        for i in range(64):
            if valid >> i & 1:
                rows[i] = struct.unpack_from("<I", t, p)[0]
                p += 4
        self.rows = rows

        def idx(tb):
            return 4 if rows.get(tb, 0) >= 65536 else 2

        def coded(name):
            bits, tbs = CODED[name]
            mx = max(rows.get(x, 0) for x in tbs if x is not None)
            return 4 if mx >= (1 << (16 - bits)) else 2

        self.tables = {}
        for tb in sorted(rows):
            sch = []
            for c in SCHEMA[tb]:
                if isinstance(c, int):
                    sch.append(c)
                elif c in self.hs:
                    sch.append(self.hs[c])
                elif c[0] == "T":
                    sch.append(idx(c[1]))
                else:
                    sch.append(coded(c[1]))
            rsz = sum(sch)
            recs = []
            for r in range(rows[tb]):
                vals = []
                q = p + r * rsz
                for w in sch:
                    vals.append(int.from_bytes(t[q:q + w], "little"))
                    q += w
                recs.append(vals)
            p += rows[tb] * rsz
            self.tables[tb] = recs

    def s(self, i):
        e = self.strings.index(b"\0", i)
        return self.strings[i:e].decode("utf8")

    def b(self, i):
        n, k = self.cint(self.blob, i)
        return self.blob[i + k:i + k + n]

    @staticmethod
    def cint(buf, i):
        b0 = buf[i]
        if b0 & 0x80 == 0:
            return b0, 1
        if b0 & 0xC0 == 0x80:
            return ((b0 & 0x3F) << 8) | buf[i + 1], 2
        return ((b0 & 0x1F) << 24) | (buf[i + 1] << 16) | (buf[i + 2] << 8) | buf[i + 3], 4

    def decode(self, cname, v):
        bits, tbs = CODED[cname]
        return tbs[v & ((1 << bits) - 1)], v >> bits


# ---------------------------------------------------------------- type model
PRIM = {0x02: ("bool", 4), 0x03: ("char", 2), 0x04: ("sbyte", 1), 0x05: ("byte", 1), 0x06: ("short", 2),
        0x07: ("ushort", 2), 0x08: ("int", 4), 0x09: ("uint", 4), 0x0A: ("long", 8), 0x0B: ("ulong", 8),
        0x0C: ("float", 4), 0x0D: ("double", 8)}


class Model:
    def __init__(self, m):
        self.m = m
        td = m.tables[2]
        self.types = []
        nf = len(m.tables[4])
        for i, r in enumerate(td):
            f0 = r[4] - 1
            f1 = (td[i + 1][4] - 1) if i + 1 < len(td) else nf
            self.types.append({"i": i + 1, "flags": r[0], "name": m.s(r[1]), "ns": m.s(r[2]), "ext": r[3],
                               "f0": f0, "f1": f1})
        self.by_name = {}
        for t in self.types:
            if t["ns"] == "Steamworks":
                self.by_name.setdefault(t["name"], t)
        self.cl = {r[2]: (r[0], r[1]) for r in m.tables.get(15, [])}
        self.fm = {}
        for r in m.tables.get(13, []):
            tb, ix = m.decode("HasFieldMarshal", r[0])
            if tb == 4:
                self.fm[ix] = m.b(r[1])
        self.cbid = {}
        # MethodDef row -> declaring TypeDef name (the attribute class is defined inside this assembly)
        nmeth = len(m.tables.get(6, []))
        owner = {}
        td = m.tables[2]
        for i, r in enumerate(td):
            m0 = r[5]
            m1 = td[i + 1][5] if i + 1 < len(td) else nmeth + 1
            for mi in range(m0, m1):
                owner[mi] = m.s(r[1])
        for r in m.tables.get(12, []):
            ptb, pix = m.decode("HasCustomAttribute", r[0])
            ctb, cix = m.decode("CustomAttributeType", r[1])
            if ptb != 2:
                continue
            cname = None
            if ctb == 6:
                cname = owner.get(cix)
            elif ctb == 10:
                mr = m.tables[10][cix - 1]
                ptb2, pix2 = m.decode("MemberRefParent", mr[0])
                if ptb2 == 1:
                    cname = m.s(m.tables[1][pix2 - 1][1])
            if cname == "CallbackIdentityAttribute":
                blob = m.b(r[2])
                if len(blob) >= 6:
                    self.cbid[pix] = struct.unpack_from("<i", blob, 2)[0]
        self.cache = {}

    def kind(self, t):
        ext = t["ext"]
        tb, ix = self.m.decode("TypeDefOrRef", ext) if ext else (None, 0)
        base = None
        if tb == 1:
            base = self.m.s(self.m.tables[1][ix - 1][1])
        elif tb == 2:
            base = self.types[ix - 1]["name"]
        if base == "Enum":
            return "enum"
        if base == "ValueType":
            return "struct"
        if base in ("MulticastDelegate", "Attribute"):
            return "other"
        if t["flags"] & 0x80 and t["flags"] & 0x100:
            return "static"
        return "class" if base == "Object" else "other"

    def parse_type(self, sig, p):
        b = sig[p]
        if b in PRIM:
            return ("prim",) + PRIM[b], p + 1
        if b in (0x18, 0x19):
            return ("ptr", "IntPtr" if b == 0x18 else "UIntPtr"), p + 1
        if b == 0x0E:
            return ("string",), p + 1
        if b in (0x11, 0x12):
            v, k = self.m.cint(sig, p + 1)
            tb, ix = self.m.decode("TypeDefOrRef", v)
            if tb == 2:
                return ("struct" if b == 0x11 else "classref", self.types[ix - 1]), p + 1 + k
            nm = self.m.s(self.m.tables[1][ix - 1][1]) if tb == 1 else "?"
            return ("external", nm), p + 1 + k
        if b == 0x0F:
            _, q = self.parse_type(sig, p + 1)
            return ("ptr", "pointer"), q
        if b == 0x1D:
            d, q = self.parse_type(sig, p + 1)
            return ("arr", d), q
        if b == 0x1C:
            return ("object",), p + 1
        raise ValueError("unsupported signature element 0x%02X" % b)

    def field_descr(self, fidx):
        sig = self.m.b(self.m.tables[4][fidx - 1][2])
        if sig[0] != 0x06:
            raise ValueError("not a field signature")
        p = 1
        while sig[p] in (0x1F, 0x20):
            p += 2
        d, _ = self.parse_type(sig, p)
        return d

    def field_marshal(self, fidx):
        blob = self.fm.get(fidx)
        if not blob:
            return None
        nt = blob[0]
        if nt in (0x1E, 0x17):
            n, k = self.m.cint(blob, 1)
            return (nt, n)
        return (nt,)

    MARSHAL_SIZE = {0x02: 4, 0x03: 1, 0x04: 1, 0x05: 1, 0x06: 2, 0x07: 2, 0x08: 4, 0x09: 4, 0x0A: 8, 0x0B: 8,
                    0x0C: 4, 0x0D: 8, 0x1F: 4, 0x20: 4}

    def native(self, d, fidx, ptr, owner):
        mar = self.field_marshal(fidx) if fidx > 0 else None
        k = d[0]
        if k == "prim":
            name, sz = d[1], d[2]
            if mar and mar[0] in self.MARSHAL_SIZE and name in ("bool", "char"):
                sz = self.MARSHAL_SIZE[mar[0]]
            elif name == "char":
                sz = 1 if (owner["flags"] & 0x30000) == 0 else 2
            return sz, sz, name
        if k == "ptr":
            return ptr, ptr, d[1]
        if k == "string":
            if mar and mar[0] == 0x17:
                ch = 1 if (owner["flags"] & 0x30000) == 0 else 2
                return mar[1] * ch, ch, "string[%d]" % mar[1]
            return ptr, ptr, "string(ptr)"
        if k == "arr":
            if mar and mar[0] == 0x1E:
                esz, eal, en = self.native(d[1], -1, ptr, owner)
                return esz * mar[1], eal, "%s[%d]" % (en, mar[1])
            return ptr, ptr, "array(ptr)"
        if k == "struct":
            t = d[1]
            if self.kind(t) == "enum":
                return 4, 4, t["name"]
            lay = self.layout(t, ptr)
            return lay["size"], lay["align"], t["name"]
        if k in ("classref", "object"):
            return ptr, ptr, "ref"
        if k == "external" and d[1] == "GCHandle":
            return ptr, ptr, "GCHandle(ptr)"
        raise ValueError("cannot size " + str(d))

    def layout(self, t, ptr):
        key = (t["i"], ptr)
        if key in self.cache:
            return self.cache[key]
        pack, csize = self.cl.get(t["i"], (0, 0))
        pk = pack if pack else 8
        off = 0
        maxal = 1
        fields = []
        for fidx in range(t["f0"] + 1, t["f1"] + 1):
            fr = self.m.tables[4][fidx - 1]
            if fr[0] & 0x10:
                continue
            name = self.m.s(fr[1])
            d = self.field_descr(fidx)
            sz, al, tn = self.native(d, fidx, ptr, t)
            a = max(1, min(al, pk))
            off = (off + a - 1) // a * a
            fields.append((name, tn, off, sz))
            off += sz
            maxal = max(maxal, a)
        size = max(off, csize)
        size = (size + maxal - 1) // maxal * maxal
        res = {"size": size, "align": maxal, "pack": pack, "fields": fields}
        self.cache[key] = res
        return res


def load():
    return Model(Meta(DLL))


# ---------------------------------------------------------------- abi_types table
# (name, class, size32, size64, pod). pod=0 means "returned through a hidden pointer": Valve's wrappers do this even for the
# 2-byte *DigitalActionData_t structs, so pod is not the C++ POD property. Anything not starred is a standard Steamworks typedef [K] unless metadata says otherwise.
PLAN = [
    ("AccountID_t", "u32", 4, 4, 1), ("AudioPlayback_Status", "enum", 4, 4, 1), ("CGameID", "class", 8, 8, 0),
    ("CSteamIDgroupIDs[]", "ptr", 4, 8, 1), ("ClientUnifiedMessageHandle", "u64", 8, 8, 1),
    ("ControllerActionSetHandle_t", "u64", 8, 8, 1), ("ControllerAnalogActionData_t", "struct", 16, 16, 1),
    ("ControllerAnalogActionHandle_t", "u64", 8, 8, 1), ("ControllerDigitalActionData_t", "struct", 2, 2, 0),
    ("ControllerDigitalActionHandle_t", "u64", 8, 8, 1), ("ControllerMotionData_t", "struct", 40, 40, 1),
    ("FSteamNetworkingSocketsDebugOutput", "fnptr", 4, 8, 1), ("GID_t", "u64", 8, 8, 1),
    ("HNewItemRequest", "u32", 4, 4, 1), ("HServerListRequest", "ptr", 4, 8, 1), ("HServerQuery", "i32", 4, 4, 1),
    ("HSteamNetPollGroup", "u32", 4, 4, 1), ("HTTPCookieContainerHandle", "u32", 4, 4, 1),
    ("InputActionSetHandle_t", "u64", 8, 8, 1), ("InputAnalogActionData_t", "struct", 16, 16, 1),
    ("InputAnalogActionHandle_t", "u64", 8, 8, 1), ("InputDigitalActionData_t", "struct", 2, 2, 0),
    ("InputDigitalActionHandle_t", "u64", 8, 8, 1), ("InputMotionData_t", "struct", 40, 40, 1),
    ("PartyBeaconID_t", "u64", 8, 8, 1), ("RemotePlayCursorID_t", "u32", 4, 4, 1),
    ("RemoteStorageUpdatePublishedFileRequest_t", "struct", 0, 0, 1), ("SNetListenSocket_t", "u32", 4, 4, 1),
    ("ScreenshotHandle", "u32", 4, 4, 1), ("SteamAPIWarningMessageHook_t", "fnptr", 4, 8, 1),
    ("SteamAPI_CheckCallbackRegistered_t", "fnptr", 4, 8, 1), ("SteamAPI_PostAPIResultInProcess_t", "fnptr", 4, 8, 1),
    ("SteamIPAddress_t", "struct", 20, 20, 1), ("SteamInputActionEventCallbackPointer", "fnptr", 4, 8, 1),
    ("SteamInventoryUpdateHandle_t", "u64", 8, 8, 1), ("SteamItemDef_t", "i32", 4, 4, 1),
    ("SteamItemInstanceID_t", "u64", 8, 8, 1), ("SteamLeaderboardEntries_t", "u64", 8, 8, 1),
    ("SteamNetworkingMicroseconds", "i64", 8, 8, 1), ("SteamNetworkingPOPID", "u32", 4, 4, 1),
    ("SteamPartyBeaconLocation_t", "struct", 16, 16, 1), ("TimelineEventHandle_t", "u64", 8, 8, 1),
    ("char", "i8", 1, 1, 1), ("intptr_t", "ptr", 4, 8, 1), ("size_t", "ptr", 4, 8, 1),
    ("unknown_ret", "unknown", 0, 0, 0), ("void(*)()", "fnptr", 4, 8, 1),
]
STAR = {"ControllerMotionData_t", "InputMotionData_t", "SteamIPAddress_t", "SteamPartyBeaconLocation_t", "HNewItemRequest",
        "RemoteStorageUpdatePublishedFileRequest_t"}
# Types.Alias of DeveloperTools/SkynetIfaceHook/Types.cs
ALIAS = [
    ("bool", "bool", 1), ("CSteamID", "class", 8), ("int", "i32", 4), ("int32", "i32", 4), ("uint32", "u32", 4),
    ("unsignedint", "u32", 4), ("int64", "i64", 8), ("uint64", "u64", 8), ("int16", "i16", 2), ("short", "i16", 2),
    ("uint16", "u16", 2), ("unsignedshort", "u16", 2), ("int8", "i8", 1), ("uint8", "u8", 1), ("unsignedchar", "u8", 1),
    ("HSteamUser", "i32", 4), ("HSteamPipe", "i32", 4), ("AppId_t", "u32", 4), ("DepotId_t", "u32", 4),
    ("HAuthTicket", "u32", 4), ("SteamAPICall_t", "u64", 8), ("UGCQueryHandle_t", "u64", 8), ("UGCUpdateHandle_t", "u64", 8),
    ("UGCHandle_t", "u64", 8), ("PublishedFileId_t", "u64", 8), ("PublishedFileUpdateHandle_t", "u64", 8),
    ("UGCFileWriteStreamHandle_t", "u64", 8), ("HSteamNetConnection", "u32", 4), ("HSteamListenSocket", "u32", 4),
    ("HHTMLBrowser", "u32", 4), ("HTTPRequestHandle", "u32", 4), ("InputHandle_t", "u64", 8), ("ControllerHandle_t", "u64", 8),
    ("SteamLeaderboard_t", "u64", 8), ("RTime32", "u32", 4), ("SNetSocket_t", "u32", 4), ("RemotePlaySessionID_t", "u32", 4),
    ("FriendsGroupID_t", "i16", 2), ("SteamInventoryResult_t", "i32", 4),
]
FLOATS = [("float", "float", 4), ("double", "double", 8)]
SPEC_DIR = os.path.join(REPO, "SKYNET.Hook", "specs")


def enum_names():
    names = set()
    for fn in sorted(os.listdir(SPEC_DIR)):
        if not fn.endswith(".txt"):
            continue
        with open(os.path.join(SPEC_DIR, fn), encoding="utf8") as f:
            for line in f:
                if line.startswith("#") or not line.strip():
                    continue
                p = line.rstrip("\n").split("|")
                ts = [p[3]]
                ps = p[4].strip() if len(p) > 4 else ""
                for t in (ps.split(",") if ps else []):
                    mm = re.match(r"^(.*?)([A-Za-z_]\w*)$", t.strip())
                    ts.append(mm.group(1) if mm else t)
                for t in ts:
                    n = t.replace(" ", "")
                    if n.startswith("const"):
                        n = n[5:]
                    if len(n) > 1 and n[0] == "E" and n[1].isupper() and not n.endswith(("*", "&")):
                        names.add(n)
    return sorted(names)


def wrapper_return_size(export):
    """Size of a struct a flat wrapper copies back with `mov ecx, N; rep movsd` in every x86 DLL, or None when the DLLs
    disagree or the pattern is absent."""
    from capstone import Cs, CS_ARCH_X86, CS_MODE_32
    sizes = set()
    for label, path in WRAPPER_DLLS:
        pe = pefile.PE(path, fast_load=True)
        pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_EXPORT"]])
        base = pe.OPTIONAL_HEADER.ImageBase
        ex = {e.name.decode(): e.address for e in pe.DIRECTORY_ENTRY_EXPORT.symbols if e.name}
        if export not in ex:
            continue
        md = Cs(CS_ARCH_X86, CS_MODE_32)
        cnt = local = None
        for ins in md.disasm(bytes(pe.__data__)[pe.get_offset_from_rva(ex[export]):][:200], base + ex[export]):
            if ins.mnemonic == "mov" and ins.op_str.startswith("ecx, ") and cnt is None:
                try:
                    cnt = int(ins.op_str.split(", ")[1], 0)
                except ValueError:
                    pass
            if ins.mnemonic == "sub" and ins.op_str.startswith("esp, "):
                local = int(ins.op_str.split(", ")[1], 0)
            if ins.mnemonic == "rep movsd":
                break
            if ins.mnemonic == "ret":
                break
        if cnt is not None and local is not None and cnt * 4 == local:
            sizes.add(cnt * 4)
        else:
            return None
    return sizes.pop() if len(sizes) == 1 else None


def wrapper_read_extent(export):
    """Bytes of the returned struct a flat wrapper reads back through EAX after the vtable call (max offset + width),
    identical in every x86 DLL that has the export, else None."""
    from capstone import Cs, CS_ARCH_X86, CS_MODE_32
    from capstone.x86 import X86_OP_MEM
    found = set()
    for label, path in WRAPPER_DLLS:
        pe = pefile.PE(path, fast_load=True)
        pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_EXPORT"]])
        base = pe.OPTIONAL_HEADER.ImageBase
        ex = {e.name.decode(): e.address for e in pe.DIRECTORY_ENTRY_EXPORT.symbols if e.name}
        if export not in ex:
            continue
        md = Cs(CS_ARCH_X86, CS_MODE_32)
        md.detail = True
        after = False
        ext = 0
        for ins in md.disasm(bytes(pe.__data__)[pe.get_offset_from_rva(ex[export]):][:200], base + ex[export]):
            if ins.mnemonic == "call":
                after = True
                continue
            if ins.mnemonic == "ret":
                break
            if after and ins.mnemonic in ("mov", "movzx") and len(ins.operands) == 2 and ins.operands[1].type == X86_OP_MEM:
                m = ins.operands[1].mem
                if m.base and md.reg_name(m.base) == "eax":
                    ext = max(ext, m.disp + ins.operands[1].size)
        if ext == 0:
            return None
        found.add(ext)
    return found.pop() if len(found) == 1 else None


def build_types(model):
    rows = []
    notes = []
    for name, cls, s32, s64, pod in PLAN:
        t = model.by_name.get(name)
        isstruct = t is not None and model.kind(t) in ("struct", "class")
        if name == "unknown_ret":
            rows.append((name, "ABI-UNKNOWN", 0, 0, 0, "none"))
            continue
        if name in STAR:
            if not isstruct:
                if name == "ControllerMotionData_t":
                    ws = wrapper_return_size("SteamAPI_ISteamController_GetMotionData")
                    if ws == s32:
                        # x86 size only: the wrappers copy exactly this many bytes back; x64 mirrors it (float-only struct)
                        rows.append((name, cls, ws, ws, pod, "wrapper"))
                        notes.append("%s: not in the assembly; size %d confirmed by the wrapper copy (x86)" % (name, ws))
                        continue
                rows.append((name, "ABI-UNKNOWN", 0, 0, 0, "none"))
                notes.append("%s: not defined in the assembly -> ABI-UNKNOWN" % name)
                continue
            l32, l64 = model.layout(t, 4), model.layout(t, 8)
            if (l32["size"], l64["size"]) != (s32, s64):
                notes.append("%s: metadata size %d/%d differs from the plan %d/%d (table carries the metadata value)" % (
                    name, l32["size"], l64["size"], s32, s64))
            rows.append((name, cls, l32["size"], l64["size"], pod, "metadata"))
            continue
        src = "plan-K"
        if isstruct and name != "CGameID":
            l32, l64 = model.layout(t, 4), model.layout(t, 8)
            src = "metadata"
            if (l32["size"], l64["size"]) != (s32, s64):
                notes.append("%s: metadata size %d/%d differs from the plan %d/%d (table carries the metadata value)" % (
                    name, l32["size"], l64["size"], s32, s64))
                s32, s64 = l32["size"], l64["size"]
        if name in ("ControllerAnalogActionData_t", "ControllerDigitalActionData_t") and not isstruct:
            ext = wrapper_read_extent("SteamAPI_ISteamController_Get%sActionData" % name[len("Controller"):name.index("ActionData")])
            if ext is not None:
                src = "wrapper"
                if ext != s32:
                    notes.append("%s: wrapper reads %d bytes, plan %d (table carries the wrapper value)" % (name, ext, s32))
                s32 = s64 = ext
        rows.append((name, cls, s32, s64, pod, src))
    for name, cls, sz in ALIAS:
        rows.append((name, cls, sz, sz, 0 if cls == "class" else 1, "alias"))
    for name, cls, sz in FLOATS:
        rows.append((name, cls, sz, sz, 1, "alias"))
    for name in enum_names():
        rows.append((name, "enum", 4, 4, 1, "enum"))
    rows.sort(key=lambda r: r[0])
    return rows, notes


def write_types(rows, path):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf8", newline="\n") as f:
        f.write("# generated by DeveloperTools/SteamClientVtableProbe/x86/struct_dump.py; do not edit\n")
        f.write("# typeName|class|size32|size64|pod|source\n")
        for r in rows:
            f.write("%s|%s|%d|%d|%d|%s\n" % r)


# ---------------------------------------------------------------- layouts tsv
COLS = ["struct", "kind", "size_x86", "size_x64", "pack", "callback_id", "field", "field_type", "offset_x86",
        "offset_x64", "field_size_x86", "field_size_x64"]


def write_layouts(model, path):
    lines = ["\t".join(COLS)]
    for t in sorted(model.types, key=lambda t: t["name"]):
        if t["ns"] != "Steamworks" or "<" in t["name"]:
            continue
        k = model.kind(t)
        if k not in ("struct", "class"):
            continue
        try:
            l32, l64 = model.layout(t, 4), model.layout(t, 8)
        except ValueError as ex:
            lines.append("\t".join([t["name"], k, "?", "?", "", "", "", "unsupported: " + str(ex), "", "", "", ""]))
            continue
        cb = model.cbid.get(t["i"], "")
        if not l32["fields"]:
            lines.append("\t".join(map(str, [t["name"], k, l32["size"], l64["size"], l32["pack"], cb, "", "", "", "", "", ""])))
        for (n32, tn, o32, s32), (n64, _, o64, s64) in zip(l32["fields"], l64["fields"]):
            lines.append("\t".join(map(str, [t["name"], k, l32["size"], l64["size"], l32["pack"], cb, n32, tn, o32, o64, s32, s64])))
    with open(path, "w", encoding="utf8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")
    return len(lines) - 1


# ---------------------------------------------------------------- CallbackMsg_t cross-check against the wrappers
WRAPPER_DLLS = [
    ("battlerite", r"D:\TestGames\battlerite\Battlerite_Data\Plugins\steam_api.dll"),
    ("horsefarm", r"D:\TestGames\horsefarmsteam\HorseFarm_Data\Plugins\x86\steam_api.dll"),
    ("swnet", r"D:\TestGames\swnet\Windows-x86\steam_api.dll"),
]


def callbackmsg_crosscheck():
    """The flat wrapper SteamAPI_ManualDispatch_GetNextCallback forwards (pipe, CallbackMsg_t*, bool*) to the function
    pointer stored in a DLL global. Every call through that global in the DLL's own dispatch code gets the message in a
    local: its size is the distance to the bool local and the fields read are the displacements seen on that local."""
    from capstone import Cs, CS_ARCH_X86, CS_MODE_32
    from capstone.x86 import X86_OP_MEM
    out = []
    for label, path in WRAPPER_DLLS:
        pe = pefile.PE(path, fast_load=True)
        pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_EXPORT"]])
        base = pe.OPTIONAL_HEADER.ImageBase
        data = bytes(pe.__data__)
        md = Cs(CS_ARCH_X86, CS_MODE_32)
        md.detail = True
        ex = {e.name.decode(): e.address for e in pe.DIRECTORY_ENTRY_EXPORT.symbols if e.name}
        a = ex["SteamAPI_ManualDispatch_GetNextCallback"]
        o = pe.get_offset_from_rva(a)
        g = None
        loaded = {}
        targets = [base + a]
        done = set()
        while targets and g is None:
            t = targets.pop(0)
            if t in done:
                continue
            done.add(t)
            for ins in md.disasm(data[pe.get_offset_from_rva(t - base):][:160], t):
                if ins.mnemonic == "mov" and len(ins.operands) == 2 and ins.operands[0].type == 1 and \
                        ins.operands[1].type == X86_OP_MEM and not ins.operands[1].mem.base and \
                        ins.operands[1].mem.disp > base:
                    loaded[ins.operands[0].reg] = ins.operands[1].mem.disp
                elif ins.mnemonic == "call" and ins.operands[0].type == 1 and ins.operands[0].reg in loaded:
                    g = loaded[ins.operands[0].reg]
                    break
                elif ins.mnemonic == "jmp" and ins.operands[0].type == 2 and len(done) < 3:
                    targets.append(ins.operands[0].imm)   # tail jump to the internal implementation
        if g is None:
            out.append((label, "no function-pointer global found in the wrapper"))
            continue
        text = [sec for sec in pe.sections if sec.Name.startswith(b".text")][0]
        t0 = text.PointerToRawData
        t1 = t0 + text.SizeOfRawData
        pat = struct.pack("<I", g)
        sites = []
        i = t0
        while True:
            i = data.find(pat, i, t1)
            if i < 0:
                break
            va = base + text.VirtualAddress + (i - t0)
            i += 1
            # the instruction starts 1 byte (A1 imm32) or 2 bytes (8B /r disp32) before the address
            for back in (1, 2):
                seq = list(md.disasm(data[i - 1 - back:i - 1 - back + 90], va - back))[:16]
                if not seq or seq[0].mnemonic != "mov" or seq[0].address != va - back:
                    continue
                leas = [q for q in seq if q.mnemonic == "lea" and q.operands[1].mem.base and
                        md.reg_name(q.operands[1].mem.base) == "ebp" and q.operands[1].mem.disp < 0]
                calls = [q for q in seq if q.mnemonic == "call" and q.operands[0].type == 1]
                if len(leas) >= 2 and calls:
                    msg, flag = -leas[0].operands[1].mem.disp, -leas[1].operands[1].mem.disp
                    # arguments are pushed right to left: the first lea is the bool*, the second the message
                    flag, msg = msg, flag
                    sites.append((va, msg, flag))
                    break
        if not sites:
            out.append((label, "no call site found through global 0x%X" % g))
            continue
        for va, msg, flag in sites:
            if msg - flag != 16:
                out.append((label, "site %X: message local %d, bool local %d, distance %d" % (va, msg, flag, msg - flag)))
                continue
            # window: back to the previous prologue, forward until int3 padding
            ob = va - base - text.VirtualAddress + t0
            start = data.rfind(b"\x55\x8b\xec", max(t0, ob - 1500), ob)
            if start < 0:
                start = ob - 200
            seen = set()
            for q in md.disasm(data[start:start + 900], base + text.VirtualAddress + (start - t0)):
                if q.mnemonic == "int3":
                    break
                for opn in q.operands:
                    if opn.type == X86_OP_MEM and opn.mem.base and md.reg_name(opn.mem.base) == "ebp" and not opn.mem.index:
                        rel = opn.mem.disp + msg
                        if 0 <= rel < msg - flag:
                            seen.add(rel)
            offs = sorted(seen)
            out.append((label, "site %X: message local ebp-0x%X, bool local ebp-0x%X, size %d, offsets read %s" % (
                va, msg, flag, msg - flag, ",".join(str(x) for x in offs))))
    return out


# ---------------------------------------------------------------- audit checklist
MODULES = os.path.join(REPO, "SKYNET.Hook", "Modules")
HUB = re.compile(r"Hub\.(?:Post|CompleteCall)\(\s*(?:[A-Za-z_]\w*\s*,\s*)?(\d+)")
REPO_EXCEPTIONS = {"GSStatsReceived_t": "SteamGameServerStats.cs lines 13/123 pack 4 (12 bytes)", "GSStatsStored_t": "SteamGameServerStats.cs line 13 pack 4 (12 bytes)"}


def cs_files():
    out = []
    for dp, dn, fn in os.walk(MODULES):
        dn.sort()
        for f in sorted(fn):
            if f.endswith(".cs"):
                out.append(os.path.join(dp, f))
    return out


def by_name_layout(model, name):
    t = model.by_name.get(name)
    if t is None:
        return None
    return model.layout(t, 4)["size"], model.layout(t, 8)["size"]


def audit(model, path):
    ids = {}
    nsites = 0
    tokens = set()
    for fp in cs_files():
        txt = open(fp, encoding="utf8", errors="replace").read()
        for mm in HUB.finditer(txt):
            nsites += 1
            ids.setdefault(int(mm.group(1)), set()).add(os.path.basename(fp))
        tokens |= set(re.findall(r"\b[A-Za-z_][A-Za-z0-9_]*\b", txt))
    by_id = {}
    wide = {}
    for t in model.types:
        if t["ns"] != "Steamworks":
            continue
        cid = model.cbid.get(t["i"])
        if cid is not None:
            by_id.setdefault(cid, []).append(t)
        if model.kind(t) in ("struct", "class") and "<" not in t["name"]:
            wide[t["name"]] = t
    rows = {}
    for cid, files in sorted(ids.items()):
        ts = by_id.get(cid)
        if not ts:
            rows["callback id %d" % cid] = ("callback id %d" % cid, None, "callback id has no definition in the assembly; files " + ",".join(sorted(files)))
            continue
        for t in ts:
            rows[t["name"]] = (t["name"], t, "callback id %d; files %s" % (cid, ",".join(sorted(files))))
    for n in sorted(tokens & set(wide)):
        if n not in rows:
            rows[n] = (n, wide[n], "named in the Modules sources")
    out = []
    for key in sorted(rows):
        name, t, note = rows[key]
        if t is None:
            out.append((name, "none", "unverified", "-", "-", note))
            continue
        try:
            l32, l64 = model.layout(t, 4), model.layout(t, 8)
        except ValueError as ex:
            out.append((name, "metadata", "unverified", "-", "-", note + "; layout not computable: " + str(ex)))
            continue
        pw = "ptr-width" if (l32["size"] != l64["size"] or any(a[2] != b[2] for a, b in zip(l32["fields"], l64["fields"]))) else "same"
        status = "confirmed"
        if name in REPO_EXCEPTIONS:
            status = "pack-4-exception"
            note += "; " + REPO_EXCEPTIONS[name]
        out.append((name, "metadata", status, "%d/%d" % (l32["size"], l64["size"]), pw, note))
    for n, why in sorted(REPO_EXCEPTIONS.items()):
        if n not in rows:
            out.append((n, "none", "pack-4-exception", "-", "-", why))
    cb = by_name_layout(model, "CallbackMsg_t")
    xc = callbackmsg_crosscheck()
    ok = cb is not None and cb[0] == 16 and all(
        "size 16" in t and set(x for x in t.rsplit("read ", 1)[1].split(",") if x) <= {"0", "4", "8", "12"} for _, t in xc)
    out = [r for r in out if r[0] != "CallbackMsg_t"]
    out.append(("CallbackMsg_t", "metadata+wrapper", "confirmed" if ok else "unverified",
                "%d/%d" % cb if cb else "-", "ptr-width",
                "x86 offsets 0/4/8/12 from metadata; wrapper cross-check below"))
    out.sort(key=lambda r: r[0])
    with open(path, "w", encoding="utf8", newline="\n") as f:
        f.write("# struct|source(metadata/wrapper/none)|status(confirmed/unverified/pack-4-exception)|size x86/x64|x86 vs x64|note\n")
        f.write("# grep: Hub.Post / Hub.CompleteCall sites with a literal callback id under SKYNET.Hook/Modules (%d sites, %d distinct ids),\n" % (nsites, len(ids)))
        f.write("# plus every Steamworks.NET struct or class whose name appears in the Modules sources (structs read through game pointers).\n")
        for label, text in xc:
            f.write("# CallbackMsg_t cross-check %s: %s\n" % (label, text))
        for r in out:
            f.write("|".join(r) + "\n")
    return len(out), sum(1 for r in out if r[2] == "confirmed"), sum(1 for r in out if r[2] == "unverified"), sum(1 for r in out if r[1] == "metadata" and r[4] == "ptr-width")


def main():
    model = load()
    rows, notes = build_types(model)
    write_types(rows, os.path.join(REPO, "SKYNET.Hook", "abi", "abi_types.txt"))
    n = write_layouts(model, os.path.join(HERE, "struct_layouts_x86.tsv"))
    a = audit(model, os.path.join(HERE, "layout_audit_checklist.txt"))
    print("type table rows: %d; layout rows: %d; audit structs %d (confirmed %d, unverified %d, pointer-width %d)" % ((len(rows), n) + a))
    for x in notes:
        print("NOTE: " + x)


if __name__ == "__main__":
    main()
