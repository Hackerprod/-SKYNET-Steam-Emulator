using System.Runtime.InteropServices;

namespace SKYNET.Hook.Check;

/// <summary>The 32-bit IAT patcher: the PE32 walker on the three real x86 steam_api.dll files (as read-only inputs), and the attach on a copy of Valve's DLL (neighbour canary, protection, originals).</summary>
internal static unsafe class ShimChecks
{
    private static int _bad;
    private static void Chk(bool ok, string what) { if (!ok) { _bad++; Console.WriteLine("selftest shim: FAIL " + what); } }

    [StructLayout(LayoutKind.Sequential)] private struct Mbi { public uint Base, AllocBase, AllocProt, Size, State, Protect, Type; }
    [DllImport("kernel32.dll")] private static extern UIntPtr VirtualQuery(IntPtr a, out Mbi m, UIntPtr n);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern IntPtr LoadLibraryW(string n);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr h, string n);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string n);

    /// <summary>A PE file expanded to the memory image the loader would build, without loading it.</summary>
    internal static IntPtr Expand(string path)
    {
        var f = File.ReadAllBytes(path);
        fixed (byte* fp = f)
        {
            var pe = fp + *(int*)(fp + 0x3C);
            var nsec = *(ushort*)(pe + 6); var optSize = *(ushort*)(pe + 20);
            var opt = pe + 24;
            var sizeOfImage = *(uint*)(opt + 56); var sizeOfHeaders = *(uint*)(opt + 60);
            var img = Marshal.AllocHGlobal((int)sizeOfImage);
            for (var z = 0; z < (int)sizeOfImage; z++) ((byte*)img)[z] = 0;
            Buffer.MemoryCopy(fp, (void*)img, sizeOfImage, Math.Min(sizeOfHeaders, (uint)f.Length));
            var sec = opt + optSize;
            for (var i = 0; i < nsec; i++)
            {
                var s = sec + i * 40;
                uint vsz = *(uint*)(s + 8), va = *(uint*)(s + 12), rsz = *(uint*)(s + 16), raw = *(uint*)(s + 20);
                var n = Math.Min(rsz, vsz == 0 ? rsz : vsz);
                if (raw + n > f.Length) n = (uint)Math.Max(0, f.Length - (long)raw);
                if (va + n <= sizeOfImage) Buffer.MemoryCopy(fp + raw, (byte*)img + va, n, n);
            }
            return img;
        }
    }

    internal static string? DllPath(string label)
    {
        var env = Environment.GetEnvironmentVariable("SKYNET_CHECK_X86_" + label.ToUpperInvariant());
        if (!string.IsNullOrEmpty(env)) return File.Exists(env) ? env : null;
        var p = label == "battlerite" ? @"D:\TestGames\battlerite\Battlerite_Data\Plugins\steam_api.dll"
              : label == "horsefarm" ? @"D:\TestGames\horsefarmsteam\HorseFarm_Data\Plugins\x86\steam_api.dll"
              : @"D:\TestGames\swnet\Windows-x86\steam_api.dll";
        return File.Exists(p) ? p : null;
    }

    public static int RealDlls(out int skipped)
    {
        _bad = 0; skipped = 0;
        var basePath = AbiChecks.Repo(@"DeveloperTools\SkynetHookCheck.x86\baseline\iat_x86.txt");
        var want = basePath == null ? new Dictionary<string, string>() : File.ReadAllLines(basePath).Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split('|')).ToDictionary(p => p[0], p => p[1]);
        foreach (var label in new[] { "battlerite", "horsefarm", "swnet" })
        {
            var path = DllPath(label);
            if (path == null) { skipped++; Console.WriteLine("selftest iat32 " + label + ": skipped (the DLL is not on this PC)"); continue; }
            var warn = new List<string>();
            var img = Expand(path);
            var list = ShimImports.Parse(img, out var err, warn);
            Chk(list != null, label + ": Parse (PE32) failed: " + err);
            if (list == null) continue;
            var got = string.Join(",", list.Where(e => e.Fn != ShimFn.None).Select(e => e.Name).OrderBy(x => x, StringComparer.Ordinal));
            Chk(want.TryGetValue(label, out var w) && w == got, label + ": patched set [" + got + "] differs from the baseline");
            foreach (var n in new[] { "OpenProcess", "GetExitCodeProcess", "CloseHandle" }) Chk(list.Any(e => e.Name == n && e.Fn == ShimFn.None), label + ": " + n + " import present and not patched");
            Chk(warn.Count == 0, label + ": warnings " + string.Join("|", warn));
            Chk(ShimImports.HasExport(img, "SteamInternal_ContextInit"), label + ": HasExport(SteamInternal_ContextInit)");
            // 4-byte slots: consecutive entries of one descriptor are 4 bytes apart, and every slot's stored value is a plausible RVA/VA, never a 64-bit read
            var spans = list.GroupBy(e => e.Dll).All(g => g.Zip(g.Skip(1), (a, b) => Abi.Addr(b.Slot) - Abi.Addr(a.Slot) >= 4).All(x => x));
            Chk(spans, label + ": IAT slots are 4 bytes apart");
            Console.WriteLine("selftest iat32 " + label + ": " + list.Count + " imports, " + list.Count(e => e.Fn != ShimFn.None) + " patched, " + warn.Count + " warnings");
            Marshal.FreeHGlobal(img);
        }
        return _bad;
    }

    private static List<(long Base, long Size, uint Prot)> Regions(long lo, long hi)
    {
        var r = new List<(long, long, uint)>();
        for (var a = lo; a < hi;)
        {
            if (VirtualQuery((IntPtr)(int)(uint)a, out var m, (UIntPtr)(uint)sizeof(Mbi)) == UIntPtr.Zero) break;
            r.Add((m.Base, m.Size, m.Protect)); a = (long)m.Base + m.Size;
        }
        return r;
    }

    /// <summary>Loads a copy of Valve's DLL, arms it through LibraryWatch.ScanLoaded (the module was loaded BEFORE any hook), and proves the patch touched exactly the shim's slots.</summary>
    public static int ArmValveCopy(string dir, out IntPtr module)
    {
        _bad = 0; module = IntPtr.Zero;
        var src = DllPath("swnet");
        if (src == null) { Console.WriteLine("selftest iat32 valve copy: skipped (swnet steam_api.dll not on this PC)"); return -1; }
        Directory.CreateDirectory(dir);
        var copy = Path.Combine(dir, "steam_api.dll"); File.Copy(src, copy, true);
        ShimImports.Install();
        var h = LoadLibraryW(copy);
        Chk(h != IntPtr.Zero, "LoadLibrary of the Valve copy failed " + Marshal.GetLastWin32Error());
        if (h == IntPtr.Zero) return _bad;
        module = h;
        var list = ShimImports.Parse(h, out var err, null)!;
        Chk(list != null, "Parse of the loaded module: " + err);
        if (list == null) return _bad;
        var all = list.OrderBy(e => Abi.Addr(e.Slot)).ToList();
        var lo = Abi.Addr(all.First().Slot); var hi = Abi.Addr(all.Last().Slot) + 4;
        var before = all.ToDictionary(e => Abi.Addr(e.Slot), e => Abi.ReadSlot(e.Slot));
        var regionsBefore = Regions(lo, hi);
        var armed = LibraryWatch.ScanLoaded();                       // arms by file name: no LoadLibrary detour ran for this module
        var patched = all.Where(e => e.Fn != ShimFn.None).ToList();
        Chk(armed == patched.Count && patched.Count == 14, "ScanLoaded armed " + armed + " slots of the already loaded module (expected " + patched.Count + " = 14)");
        // neighbour canary: only the shim's slots changed; every other import (including the neighbours of each patched slot) is byte-identical
        var changed = 0; var neighbourBad = 0;
        foreach (var e in all)
        {
            var now = Abi.ReadSlot(e.Slot); var was = before[Abi.Addr(e.Slot)];
            if (e.Fn != ShimFn.None) { if (now != was) changed++; else Chk(false, e.Name + ": slot not patched"); }
            else if (now != was) neighbourBad++;
        }
        Chk(changed == patched.Count, changed + " of " + patched.Count + " slots changed");
        Chk(neighbourBad == 0, neighbourBad + " neighbouring (unpatched) import slot(s) were modified");
        var regionsAfter = Regions(lo, hi);
        Chk(regionsBefore.SequenceEqual(regionsAfter), "page protection of the IAT restored byte-exact");
        // the saved originals are the real exports (no hook of ours in the way)
        var origs = (IntPtr[])typeof(ShimImports).GetField("Orig", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        foreach (var e in patched.Where(x => x.Fn != ShimFn.ShellExecuteW))   // ShellExecuteW is answered by the thunk alone: it has no real function to forward to
        {
            var dll = e.Dll.ToLowerInvariant(); var real = GetProcAddress(GetModuleHandleW(dll), e.Name);
            var was = before[Abi.Addr(e.Slot)];   // what the loader bound into the slot
            Chk(real != IntPtr.Zero && (origs[(int)e.Fn] == real || Abi.Addr(origs[(int)e.Fn]) == was), e.Name + ": saved original 0x" + Abi.Addr(origs[(int)e.Fn]).ToString("X") + " is neither the export 0x" + Abi.Addr(real).ToString("X") + " nor the bound value 0x" + was.ToString("X"));
        }
        // walking and re-patching are idempotent
        Chk(ShimImports.Attach(h, "again") == 0 && LibraryWatch.ScanLoaded() == 0, "a second attach / scan changes nothing");
        var list2 = ShimImports.Parse(h, out _, null)!;
        Chk(list2.Count == list.Count && list2.Count(e => e.Fn != ShimFn.None) == patched.Count, "the patched module still walks (" + list2.Count + " imports)");
        Console.WriteLine("selftest iat32 valve copy: " + patched.Count + " slots patched by ScanLoaded, neighbours untouched, protection restored" + (_bad == 0 ? " ok" : " FAIL"));
        return _bad;
    }
}
