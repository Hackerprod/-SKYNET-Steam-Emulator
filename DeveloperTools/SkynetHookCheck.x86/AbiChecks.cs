using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook.Check;

/// <summary>x86 interface-object ABI: the N ledger against the Valve wrappers, the stack balance and return classes of every slot, argument decoding, the x87 control word, calling into game code.</summary>
internal static unsafe class AbiChecks
{
    private static int _bad;
    private static void Chk(bool ok, string what) { if (!ok) { _bad++; Console.WriteLine("selftest abi: FAIL " + what); } }

    internal static string? Repo(string rel)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null) { var p = Path.Combine(dir, rel); if (File.Exists(p) || Directory.Exists(p)) return p; dir = Path.GetDirectoryName(dir.TrimEnd('\\')); }
        return null;
    }

    private static ObjSlot Slot(string spec, string method, bool gs = false)
    {
        var o = Factory.ByPtr(Factory.Get(spec, gs))!;
        return o.Slots.First(s => s != null && s.Row.Name == method);
    }

    private static IntPtr Fn(ObjSlot s) => Marshal.ReadIntPtr(s.Owner.Vtable, s.Row.Index * 4);

    // ------------------------------------------------------------------ the type table and the N ledger

    public static int Ledger()
    {
        _bad = 0;
        var types = AbiTable.Default;
        Chk(types != null && types.Count > 150, "abi_types.txt embedded in the assembly");
        if (types == null) return _bad;
        var tsvPath = Repo(@"DeveloperTools\SteamClientVtableProbe\x86\flat_wrapper_abi.tsv");
        var reviewPath = Repo(@"DeveloperTools\SteamClientVtableProbe\x86\flat_wrapper_review.tsv");
        if (tsvPath == null || reviewPath == null) { Chk(false, "flat_wrapper_abi.tsv / flat_wrapper_review.tsv not found beside the sources"); return _bad; }
        var lines = File.ReadAllLines(tsvPath); var head = lines[0].Split('\t'); int C(string n) => Array.IndexOf(head, n);
        var rows = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++) { var f = lines[i].Split('\t'); if (f.Length >= head.Length - 1) rows[f[C("spec")] + ":" + f[C("idx")]] = f; }

        int slots = 0, verified = 0, unknown = 0, mismatches = 0, derived = 0;
        foreach (var name in SpecStore.Names())
        {
            var specRows = SpecStore.Load(name, out var exact)!;
            foreach (var row in specRows)
            {
                slots++;
                if (!rows.TryGetValue(exact + ":" + row.Index, out var f)) { mismatches++; Console.WriteLine("selftest abi: ledger has no row for " + exact + ":" + row.Index); continue; }
                var p = AbiTable.Derive(row, types);
                string kind;
                if (AbiTable.IsVerified(exact, row.Index)) { kind = "verified"; verified++; }
                else if (p.Unknown) { kind = "ABI-UNKNOWN"; unknown++; }
                else { kind = "derived"; derived++; }
                var why = new List<string>();
                if (int.Parse(f[C("derived_n")]) != p.N) why.Add("N " + p.N + " vs ledger " + f[C("derived_n")]);
                if ((f[C("derived_hidden")] == "1") != p.Hidden) why.Add("hidden");
                var isUnknownRet = row.Name.StartsWith("unknown_ret", StringComparison.Ordinal) || row.Ret.Replace(" ", "") == "unknown_ret";
                if (!isUnknownRet && RetName(p.Ret) != f[C("derived_ret")]) why.Add("ret " + RetName(p.Ret) + " vs " + f[C("derived_ret")]);
                if (string.Join(",", p.FloatOffs) != f[C("derived_float_offsets")]) why.Add("float offsets");
                if (string.Join(",", p.DoubleOffs) != f[C("derived_double_offsets")]) why.Add("double offsets");
                if (f[C("status")] != kind) why.Add("status " + kind + " vs " + f[C("status")]);
                if (kind == "verified")
                {
                    if (f[C("wrapper_n")] != p.N.ToString()) why.Add("wrapper N " + f[C("wrapper_n")] + " vs " + p.N);
                    if ((f[C("wrapper_hidden")] == "1") != p.Hidden) why.Add("wrapper hidden");
                }
                if (why.Count > 0) { mismatches++; if (mismatches <= 20) Console.WriteLine("selftest abi: ledger mismatch " + exact + "." + row.Name + " (" + row.Index + "): " + string.Join("; ", why)); }
                // every type the row names must be in the table; only rows the table itself marks ABI-UNKNOWN may carry an unknown width
                foreach (var w in p.Why.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(w, @"^parameter type (.+) has no known width$|^return type (\S+) (?:has no confirmed layout|not in the table)");
                    var t = m.Success ? (m.Groups[1].Success && m.Groups[1].Length > 0 ? m.Groups[1].Value : m.Groups[2].Value) : null;
                    if (t != null && (!types.TryGetValue(t, out var e) || e.Class != "ABI-UNKNOWN")) { mismatches++; Console.WriteLine("selftest abi: type " + t + " of " + exact + "." + row.Name + " is not in the table"); }
                }
            }
        }
        Chk(verified == AbiTable.Verified.Count, "embedded verified set (" + AbiTable.Verified.Count + ") equals the ledger's verified rows (" + verified + ")");
        // the review list: a name-only difference is reported, any real difference fails the check until a reviewer resolves it
        var rl = File.ReadAllLines(reviewPath); var rh = rl[0].Split('\t'); var ti = Array.IndexOf(rh, "triage");
        int real = 0, nameOnly = 0;
        for (var i = 1; i < rl.Length; i++) { if (rl[i].Length == 0) continue; if (rl[i].Split('\t')[ti].StartsWith("name only", StringComparison.Ordinal)) nameOnly++; else { real++; Console.WriteLine("selftest abi: UNRESOLVED review row: " + rl[i].Replace('\t', ' ')); } }
        Chk(real == 0, real + " review row(s) with a real difference (a reviewer must resolve them)");
        Chk(mismatches == 0, mismatches + " mismatch(es) between the hook's derivation and the ledger");
        Chk(slots == verified + unknown + derived, "ledger covers every slot");
        Console.WriteLine("abi n: " + slots + " slots; derived " + slots + "; verified (wrapper, call site or sibling version) " + verified + "; ABI-UNKNOWN " + unknown + "; mismatches " + mismatches + "; review rows " + (real + nameOnly) + " (real " + real + ", name only " + nameOnly + ")");
        Console.WriteLine("selftest abi ledger: " + (_bad == 0 ? "ok" : "FAIL"));
        return _bad;
    }

    private static string RetName(RK r) { switch (r) { case RK.Void: return "void"; case RK.EdxEax: return "edx_eax"; case RK.St0Float: return "st0f"; case RK.St0Double: return "st0d"; case RK.Hidden: return "hidden"; default: return "eax"; } }

    // ------------------------------------------------------------------ every slot: ret N balance, EAX of hidden/destructor slots

    public static int Sweep()
    {
        _bad = 0;
        long slots = 0, hidden = 0, dtors = 0, fpu = 0; var unbalanced = 0;
        X86Abi.DecodeOnly = true;
        var before = X86Abi.DecodeOnlyCalls;
        try
        {
            foreach (var name in SpecStore.Names())
                foreach (var gs in new[] { false, true })
                {
                    var o = Factory.ByPtr(Factory.Get(name, gs));
                    if (o == null) continue;
                    foreach (var s in o.Slots)
                    {
                        if (s == null) continue;
                        var p = s.Abi!;
                        var buf = Marshal.AllocHGlobal(64);
                        try
                        {
                            var a = new byte[p.N];
                            if (p.Hidden) BitConverter.GetBytes((int)buf).CopyTo(a, 0);
                            int delta; long r;
                            if (p.Ret == RK.St0Float || p.Ret == RK.St0Double) { r = 0; X86Native.CallFpu(Fn(s), o.Ptr, a, out delta); fpu++; }
                            else r = X86Native.Call(Fn(s), o.Ptr, a, out delta);
                            slots++;
                            if (delta != 0) { unbalanced++; if (unbalanced <= 10) Console.WriteLine("selftest abi: " + s.Name + " popped " + (-delta) + " bytes too many/few (N=" + p.N + ")"); }
                            if (p.Hidden) { hidden++; Chk((int)r == (int)buf, s.Name + ": EAX is not the hidden pointer"); }
                            if (p.Ret == RK.Dtor) { dtors++; Chk(p.N == 4 && (int)r == (int)o.Ptr, s.Name + ": destructor must pop 4 and return this"); }
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                }
        }
        finally { X86Abi.DecodeOnly = false; }
        Chk(unbalanced == 0, unbalanced + " slot(s) did not pop exactly N bytes");
        Chk(X86Abi.DecodeOnlyCalls - before == slots, "every slot reached the dispatcher (" + (X86Abi.DecodeOnlyCalls - before) + " of " + slots + ")");
        Console.WriteLine("abi stubs: " + slots + " slots called through the vtable (client and game-server objects), " + hidden + " hidden-pointer returns, " + dtors + " destructors, " + fpu + " x87 returns; unbalanced " + unbalanced);
        Console.WriteLine("selftest abi stack balance: " + (_bad == 0 ? "ok" : "FAIL"));
        return _bad;
    }

    // ------------------------------------------------------------------ decoding and return classes, with real stubs and hand-made callers

    private sealed class Cap { public long[] R = new long[0]; public byte[] Mem = new byte[0]; public int Cw; }

        [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr a, UIntPtr n, uint t, uint p);
    [DllImport("kernel32.dll")] private static extern bool VirtualFree(IntPtr a, UIntPtr n, uint t);

    public static int Canaries()
    {
        _bad = 0;
        // 1. hidden CSteamID: the override returns 0, the stub must still hand the caller's buffer back in EAX, with the id written through r[1]
        {
            var s = Slot("SteamUser023", "GetSteamID"); var saved = s.Impl; var cap = new Cap();
            var buf = Marshal.AllocHGlobal(16); Marshal.WriteInt64(buf, -1L); Marshal.WriteInt64(buf, 8, -1L);
            s.Impl = (o, r) => { cap.R = r.ToArray(); Marshal.WriteInt64((IntPtr)r[1], 0x0110000100ABCDEFL); return 0; };
            try
            {
                var ret = X86Native.Call(Fn(s), s.Owner.Ptr, new X86Native.Args().U32((uint)(int)buf).ToArray(), out var d);
                Chk(d == 0 && (int)ret == (int)buf && Marshal.ReadInt64(buf) == 0x0110000100ABCDEFL && Marshal.ReadInt64(buf, 8) == -1L, "hidden CSteamID: override returning 0 still yields EAX = buffer and the id (ret 0x" + ((int)ret).ToString("X") + ", delta " + d + ")");
                Chk(cap.R[0] == (long)(uint)(int)s.Owner.Ptr && cap.R[1] == (long)(uint)(int)buf, "r[0] = this, r[1] = hidden pointer");
            }
            finally { s.Impl = saved; Marshal.FreeHGlobal(buf); }
        }
        // 2. float + double arguments, the caller running with a 24-bit control word: bit-exact doubles, the caller's word untouched, the managed side runs with 0x027F
        foreach (var cw in new[] { 0x007F, 0x037F, 0x027F })
        {
            var s = Slot("STEAMUSERSTATS_INTERFACE_VERSION013", "UpdateAvgRateStat"); var saved = s.Impl; var cap = new Cap();
            var dist = X86Abi.CwDistinct;
            s.Impl = (o, r) => { cap.R = r.ToArray(); cap.Cw = X86Native.GetCw(); return 1; };
            try
            {
                foreach (var dv in new[] { Math.PI, 0.1 + 0.2, -0.0, 1e-310, double.MaxValue, double.NaN })
                {
                    var ret = X86Native.Call(Fn(s), (IntPtr)0x1000, new X86Native.Args().U32(0xC0000001).F32(10.5f).F64(dv).ToArray(), out var d, out var cwAfter, cw);
                    Chk(d == 0 && (int)ret == 1, "UpdateAvgRateStat pops 16 and returns true (cw 0x" + cw.ToString("X") + ")");
                    Chk(cap.R[1] == unchecked((long)(int)0xC0000001) && (long)(IntPtr)cap.R[1] == cap.R[1], "pointer argument sign-extended, (IntPtr) cast fits (0x" + cap.R[1].ToString("X") + ")");
                    Chk(cap.R[2] == BitConverter.ToInt32(BitConverter.GetBytes(10.5f), 0) && BitConverter.Int64BitsToDouble(cap.R[3]).Equals(dv) && BitConverter.DoubleToInt64Bits(dv) == cap.R[3], "float bits and double bits exact (cw 0x" + cw.ToString("X") + ", double " + dv + ")");
                    Chk(cap.Cw == 0x027F, "the managed side ran with control word 0x" + cap.Cw.ToString("X"));
                    Chk(cwAfter == cw, "the caller's control word 0x" + cw.ToString("X") + " came back as 0x" + cwAfter.ToString("X"));
                }
                if (cw != 0x027F) Chk(X86Abi.CwDistinct > dist, "the control word 0x" + cw.ToString("X") + " was recorded (FPU-CW line)");
            }
            finally { s.Impl = saved; }
        }
        // 3. int64 results in EDX:EAX
        {
            var s = Slot("SteamNetworkingUtils004", "GetLocalTimestamp"); var saved = s.Impl; long want = 0x1122334455667788L;
            s.Impl = (o, r) => want;
            try
            {
                foreach (var w in new[] { 0x1122334455667788L, unchecked((long)0xFFFFFFFF00000001UL), -2L, 0x80000000L })
                {
                    want = w;
                    var ret = X86Native.Call(Fn(s), s.Owner.Ptr, new byte[0], out var d);
                    Chk(d == 0 && ret == w, "int64 result 0x" + w.ToString("X") + " came back as 0x" + ret.ToString("X"));
                }
            }
            finally { s.Impl = saved; }
        }
        // 4. float result in ST0 (also with a 24-bit caller)
        {
            var s = SpecStore.Names().SelectMany(n => new[] { false }.Select(g => Factory.ByPtr(Factory.Get(n, g))!)).SelectMany(o => o.Slots).First(x => x != null && x.Abi!.Ret == RK.St0Float && x.Abi.N == 0);
            var saved = s.Impl; var bits = BitConverter.ToInt32(BitConverter.GetBytes(1.5f), 0);
            s.Impl = (o, r) => bits;
            try
            {
                foreach (var cw in new[] { 0, 0x007F })
                {
                    var f = X86Native.CallFpu(Fn(s), s.Owner.Ptr, new byte[0], out var d, out var cwAfter, cw);
                    Chk(d == 0 && f == 1.5 && (cw == 0 || cwAfter == cw), s.Name + ": float result 1.5 in ST0 came back as " + f + " (cw after 0x" + cwAfter.ToString("X") + ")");
                }
            }
            finally { s.Impl = saved; }
        }
        // 5. by-value struct (20 bytes inline) + a uint16 whose upper half is garbage + an int
        {
            var s = Slot("SteamNetworking006", "CreateConnectionSocket"); var saved = s.Impl; var cap = new Cap();
            var pattern = Enumerable.Range(0, 20).Select(i => (byte)(0x10 + i)).ToArray();
            s.Impl = (o, r) => { cap.R = r.ToArray(); cap.Mem = new byte[20]; Marshal.Copy((IntPtr)r[1], cap.Mem, 0, 20); return 0xAABBCCDD; };
            try
            {
                var ret = X86Native.Call(Fn(s), s.Owner.Ptr, new X86Native.Args().Raw(pattern).U32(0xFFFF1234).I32(7).ToArray(), out var d);
                Chk(s.Abi!.N == 28 && d == 0, "CreateConnectionSocket(SteamIPAddress_t by value, uint16, int) pops 28");
                Chk(cap.Mem.SequenceEqual(pattern), "by-value struct: r[1] points at the inline bytes");
                Chk(cap.R[2] == 0x1234 && cap.R[3] == 7, "uint16 masked to 0x" + cap.R[2].ToString("X") + ", int " + cap.R[3]);
                Chk((uint)ret == 0xAABBCCDD, "uint32 result");
            }
            finally { s.Impl = saved; }
        }
        // 6. small integer parameters carry garbage in the upper bytes of their 4-byte slot
        {
            var seen = new HashSet<PK>();
            foreach (var n in SpecStore.Names())
            {
                var o = Factory.ByPtr(Factory.Get(n, false))!;
                foreach (var s in o.Slots.Where(x => x != null && !x.Abi!.Hidden && x.Abi.Ret != RK.St0Float && x.Abi.Ret != RK.St0Double && x.Abi.P.Length > 0 && x.Abi.P.Length <= 4 && x.Impl == null && !x.Row.Name.StartsWith("~", StringComparison.Ordinal)))
                {
                    var k = s.Abi!.P.FirstOrDefault(q => q.Kind == PK.Bool || q.Kind == PK.U8 || q.Kind == PK.S8 || q.Kind == PK.U16 || q.Kind == PK.S16);
                    if (k.Size == 0 || !seen.Add(k.Kind)) continue;
                    var idx = Array.FindIndex(s.Abi.P, q => q.Off == k.Off) + 1 + (s.Plan.Hidden ? 1 : 0);
                    var cap = new Cap(); s.Impl = (oo, r) => { cap.R = r.ToArray(); return 0; };
                    try
                    {
                        var a = new byte[s.Abi.N]; BitConverter.GetBytes(0xABCD8081u).CopyTo(a, k.Off);
                        X86Native.Call(Fn(s), s.Owner.Ptr, a, out var d);
                        var want = k.Kind == PK.Bool ? 0x81L : k.Kind == PK.U8 ? 0x81L : k.Kind == PK.S8 ? -127L : k.Kind == PK.U16 ? 0x8081L : -32639L;
                        Chk(d == 0 && cap.R[idx] == want, s.Name + ": " + k.Kind + " parameter decoded as 0x" + cap.R[idx].ToString("X") + ", want 0x" + want.ToString("X"));
                    }
                    finally { s.Impl = null; }
                }
            }
            Chk(seen.Count >= 4, "found spec parameters of the small kinds (" + string.Join(",", seen) + ")");
        }
        // 7. an unverified slot logs ABI-GUESS-CALLED once; a verified one never
        {
            var guess = SpecStore.Names().Select(n => Factory.ByPtr(Factory.Get(n, false))!).SelectMany(o => o.Slots).First(x => x != null && !x.Verified && x.Impl == null && !x.Abi!.Hidden && x.Abi.N <= 8 && x.Abi.Ret == RK.Eax && !x.Row.Name.StartsWith("~", StringComparison.Ordinal) && !x.Row.Name.StartsWith("unknown_ret", StringComparison.Ordinal) && x.Plan.Row.Ret != "CSteamID" && x.Abi.P.All(q => q.Kind != PK.Ptr));
            var ok = Slot("SteamUser023", "GetSteamID"); Chk(ok.Verified, "SteamUser023.GetSteamID is verified by a wrapper");
            var before = X86Abi.GuessCalled;
            for (var i = 0; i < 3; i++) X86Native.Call(Fn(guess), guess.Owner.Ptr, new byte[guess.Abi!.N], out _);
            Chk(X86Abi.GuessCalled == before + 1, guess.Name + ": ABI-GUESS-CALLED logged once for three calls");
            var saved = ok.Impl; ok.Impl = (o, r) => 0; var b2 = X86Abi.GuessCalled; var tmp = Marshal.AllocHGlobal(16);
            try { X86Native.Call(Fn(ok), ok.Owner.Ptr, new X86Native.Args().U32((uint)(int)tmp).ToArray(), out _); } finally { ok.Impl = saved; Marshal.FreeHGlobal(tmp); }
            Chk(X86Abi.GuessCalled == b2, "a verified slot logs no ABI-GUESS-CALLED");
        }
        // 8. a struct returned through a hidden pointer: the hidden pointer reaches the override at r[1] as on x64 (it zeroes 13 bytes), nothing around the struct is touched
        {
            var s = Slot("SteamInput007", "GetAnalogActionData"); Chk(s.Abi!.Hidden && s.Abi.HiddenSize == 13 && s.Abi.N == 20, "SteamInput007.GetAnalogActionData: hidden 13-byte struct, N 20");
            var buf = Marshal.AllocHGlobal(16); for (var i = 0; i < 16; i++) Marshal.WriteByte(buf, i, 0xFF);
            try
            {
                var ret = X86Native.Call(Fn(s), s.Owner.Ptr, new X86Native.Args().U32((uint)(int)buf).U64(1).U64(2).ToArray(), out var d);
                var ok = (int)ret == (int)buf; for (var i = 0; i < 16; i++) ok &= Marshal.ReadByte(buf, i) == (i < 13 ? 0 : 0xFF);
                Chk(d == 0 && ok, "hidden struct return: 13 zero bytes, the buffer back in EAX, nothing around it touched");
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        Console.WriteLine("selftest abi canaries: " + (_bad == 0 ? "ok" : "FAIL"));
        // 9. pointers at or above 2 GB (a large-address-aware 32-bit game): r[] holds them sign-extended so (IntPtr)r[n] and N.ReadStr never overflow on a 32-bit CLR; plain integers stay zero-extended
        {
            var s = Slot("STEAMUSERSTATS_INTERFACE_VERSION013", "UpdateAvgRateStat");
            var high = VirtualAlloc((IntPtr)unchecked((int)0xC0000000), (UIntPtr)4096, 0x3000, 0x04);
            var mapped = high != IntPtr.Zero && (uint)(int)high >= 0x80000000u;
            var ptr = mapped ? (int)high : unchecked((int)0xC0000000);
            if (mapped) { var b = System.Text.Encoding.ASCII.GetBytes("HighStat\0"); Marshal.Copy(b, 0, high, b.Length); }
            var args = new X86Native.Args().U32((uint)ptr).F32(1f).F64(2.0).ToArray();
            var self = unchecked((int)0xC0000000);
            var ab = Marshal.AllocHGlobal(args.Length); Marshal.Copy(args, 0, ab, args.Length);
            try
            {
                var r = X86Abi.Decode(s, s.Abi!, self, (int)ab, out _);
                Chk(r[0] == unchecked((long)self) && r[1] == (long)ptr, "this and pointer argument sign-extended (0x" + r[0].ToString("X") + ", 0x" + r[1].ToString("X") + ")");
                string? err = null; IntPtr c0 = IntPtr.Zero, c1 = IntPtr.Zero;
                try { c0 = (IntPtr)r[0]; c1 = (IntPtr)r[1]; } catch (Exception e) { err = e.GetType().Name; }
                Chk(err == null && (uint)(int)c0 == 0xC0000000u && (int)c1 == ptr, "(IntPtr)r[n] on a pointer above 2 GB does not throw (" + (err ?? "ok") + ")");
                if (mapped)
                {
                    string? rs = null; try { rs = N.ReadStr(r[1]); } catch (Exception e) { rs = "EXC " + e.GetType().Name; }
                    Chk(rs == "HighStat", "N.ReadStr on a string mapped at 0x" + ((uint)(int)high).ToString("X") + " returned '" + rs + "'");
                }
                else Console.WriteLine("selftest abi: address 0xC0000000 could not be mapped in this process (not large-address-aware); the string read at a high address was not exercised, the casts were");
                var u = Slot("SteamNetworking006", "CreateConnectionSocket"); var ua = new X86Native.Args().Raw(new byte[20]).U32(0xFFFF9234).I32(-1).ToArray();
                var ub = Marshal.AllocHGlobal(ua.Length); Marshal.Copy(ua, 0, ub, ua.Length);
                try { var ur = X86Abi.Decode(u, u.Abi!, self, (int)ub, out _); Chk(ur[2] == 0x9234 && ur[3] == -1, "non-pointer parameters unaffected (uint16 0x" + ur[2].ToString("X") + ", int " + ur[3] + ")"); }
                finally { Marshal.FreeHGlobal(ub); }
            }
            finally { Marshal.FreeHGlobal(ab); if (mapped) VirtualFree(high, UIntPtr.Zero, 0x8000); }
        }
        return _bad;
    }

    // ------------------------------------------------------------------ calling INTO game code

    private delegate int This1(IntPtr self, int a);
    private delegate int This2(IntPtr self, int a, int b);

    public static int CallThis()
    {
        _bad = 0;
        var f1 = Abi.EmitCode(new byte[] { 0x8B, 0xC1, 0x03, 0x44, 0x24, 0x04, 0xC2, 0x04, 0x00 });                               // mov eax,ecx; add eax,[esp+4]; ret 4
        var f2 = Abi.EmitCode(new byte[] { 0x8B, 0xC1, 0x03, 0x44, 0x24, 0x04, 0x0F, 0xAF, 0x44, 0x24, 0x08, 0xC2, 0x08, 0x00 });  // mov eax,ecx; add eax,[esp+4]; imul eax,[esp+8]; ret 8
        var c1 = Abi.MakeThisCall<This1>(f1); var c2 = Abi.MakeThisCall<This2>(f2);
        var ok = true;
        for (var i = 0; i < 2000; i++) ok &= c1((IntPtr)100, i) == 100 + i && c2((IntPtr)3, i, 5) == (3 + i) * 5;
        Chk(ok, "Abi.MakeThisCall: this in ECX, stack arguments, callee pops (2000 calls)");
        var esp0 = 0; var d1 = X86Native.Call(f1, (IntPtr)5, new X86Native.Args().I32(6).ToArray(), out esp0);
        Chk((int)d1 == 11 && esp0 == 0, "the native test caller agrees with the emitted thiscall callee");
        Console.WriteLine("selftest callthis: " + (_bad == 0 ? "ok" : "FAIL"));
        return _bad;
    }
}
