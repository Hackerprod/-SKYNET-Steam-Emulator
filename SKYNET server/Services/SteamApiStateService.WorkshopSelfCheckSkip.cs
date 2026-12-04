using System.IO.Compression;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

// Self-check of the admin option "skip files of types that are not allowed" (default off).
public sealed partial class SteamApiStateService
{
    private static void RunWorkshopSkipChecks(IDbContextFactory<SteamDbContext> factory, WorkshopStorage storage, Func<ulong> owner, string work, Action<bool, string> check)
    {
        var import = new WorkshopImportService(factory, storage, owner);
        var dir = Path.Combine(work, "skip");
        Directory.CreateDirectory(dir);
        ulong next = 6_000_000;
        var counter = 0;

        string MakeZip(params (string Name, byte[] Data, int? Attributes)[] entries)
        {
            var path = Path.Combine(dir, $"s{++counter}.zip");
            using (var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
            {
                foreach (var (name, data, attributes) in entries)
                {
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    if (attributes.HasValue)
                    {
                        entry.ExternalAttributes = attributes.Value;
                    }

                    if (!name.EndsWith('/'))
                    {
                        using var stream = entry.Open();
                        stream.Write(data, 0, data.Length);
                    }
                }
            }

            return path;
        }

        static (string, byte[], int?) E(string name, string content = "x") => (name, Encoding.UTF8.GetBytes(content), null);
        WorkshopImportRequest Req(bool skip, ulong id = 0) => new() { PublishedFileId = id != 0 ? id : ++next, SkipDisallowedFiles = skip };
        var lua = E("hero_selection.lua", "function Think() end");
        var bat = E("Install-to-vscript/quick-install.bat", "@echo off");

        // OFF (the default) still refuses; ON skips and records.
        check(!new WorkshopImportRequest().SkipDisallowedFiles, "skip: the option is off by default");
        var zip1 = MakeZip(lua, bat, E("tool.exe", "MZ"), E("notes.md"));
        var off = import.ImportZip(zip1, Req(false));
        check(off.Status == WorkshopImportStatus.Invalid && off.Message.Contains("not allowed"), "skip: option off, a .bat in a zip is still refused");
        var on = import.ImportZip(zip1, Req(true));
        check(on.Success && on.Package != null && on.Package.FileCount == 2 && on.Package.DroppedCount == 2, "skip: option on, the zip imports without the .bat and .exe" + (on.Success ? string.Empty : " (" + on.Message + ")"));
        if (on.Success && on.Package != null)
        {
            var names = ZipEntryNames(on.Package.PackagePath);
            check(names.SequenceEqual(new[] { "hero_selection.lua", "notes.md" }), "skip: the package contains only the allowed files");
            var manifest = File.ReadAllText(on.Package.ManifestPath);
            check(manifest.Contains("\"droppedCount\":2") && manifest.Contains("quick-install.bat") && manifest.Contains("tool.exe"), "skip: the manifest lists the dropped files and their count");
            var itemDirectory = Path.GetDirectoryName(on.Package.PackagePath)!;
            check(!Directory.EnumerateFiles(storage.ItemDirectory(570, on.PublishedFileId), "*", SearchOption.AllDirectories).Any(f => f.EndsWith(".bat") || f.EndsWith(".exe")) && itemDirectory.Length > 0, "skip: no dropped file was extracted anywhere under the item folder");
        }

        // Deterministic: the same input twice gives the same package bytes, and equals the package of the clean input.
        var clean = import.ImportZip(MakeZip(lua, E("notes.md")), Req(false));
        check(clean.Success && on.Package != null && clean.Package!.PackageSha256 == on.Package.PackageSha256, "skip: the package equals the one built from the clean input (deterministic)");

        // Folder and fetch paths.
        var folder = Path.Combine(dir, "folder");
        Directory.CreateDirectory(Path.Combine(folder, "Install"));
        File.WriteAllText(Path.Combine(folder, "hero_selection.lua"), "x");
        File.WriteAllText(Path.Combine(folder, "Install", "setup.ps1"), "x");
        File.WriteAllText(Path.Combine(folder, "Install", "quick.cmd"), "x");
        File.WriteAllBytes(Path.Combine(folder, "img.png"), new byte[] { 1, 2, 3 });
        check(import.ImportFolder(folder, Req(false)).Status == WorkshopImportStatus.Invalid, "skip: option off, a folder with a script/image is still refused");
        var folderOn = import.ImportFolder(folder, Req(true));
        check(folderOn.Success && folderOn.Package!.FileCount == 1 && folderOn.Package.DroppedCount == 3, "skip: option on, the folder imports with 3 files dropped");

        var runner = new FakeRunner();
        var options = new SteamCmdOptions { ExePath = Environment.ProcessPath ?? "C:\\Windows\\System32\\cmd.exe", Timeout = TimeSpan.FromSeconds(30), MaxJobBytes = 8 * 1024 * 1024 };
        var steam = new SteamCmdService(import, options, runner);
        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 6_100_001, ("hero_selection.lua", "x"), ("Install-to-vscript/quick-install-oha-cn.bat", "x"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        var fetchOff = steam.Fetch(true, 570, "6100001", new WorkshopImportRequest());
        check(fetchOff.Outcome == SteamCmdOutcome.Rejected && fetchOff.Message.Contains("not allowed"), "skip: option off, a fetched .bat is refused");
        var fetchOn = steam.Fetch(true, 570, "6100001", new WorkshopImportRequest { SkipDisallowedFiles = true });
        check(fetchOn.Success && fetchOn.Import!.Package!.DroppedCount == 1 && fetchOn.Import.Package.DroppedFiles[0].EndsWith("quick-install-oha-cn.bat"), "skip: option on, a fetched .bat is dropped and recorded");

        // Hard refusals stay hard with the option on.
        void Hard(string name, string zip, string? contains = null)
        {
            var result = import.ImportZip(zip, Req(true));
            check(result.Status == WorkshopImportStatus.Invalid && (contains == null || result.Message.Contains(contains, StringComparison.OrdinalIgnoreCase)), $"skip: still refused with the option on: {name}" + (result.Success ? " (IMPORTED)" : $" ({result.Message})"));
        }

        Hard("zip-slip", MakeZip(lua, E("../evil.bat"), bat), "zip-slip");
        Hard("zip-slip in an allowed type", MakeZip(lua, E("../x.lua")), "zip-slip");
        Hard("unix symlink entry", MakeZip(lua, ("link.bat", Encoding.UTF8.GetBytes("t"), (int?)(0xA1FF << 16))), "symlink");
        Hard("reserved device name", MakeZip(lua, E("CON.exe")), "reserved");
        Hard("reserved device name (allowed type)", MakeZip(lua, E("dir/nul.txt")), "reserved");
        Hard("8.3 alias", MakeZip(lua, E("PROGRA~1/x.bat")), "short-name");
        Hard("trailing dot", MakeZip(lua, E("a.bat.")), "dot or a space");
        Hard("zip bomb", MakeZip(lua, ("bomb.txt", new byte[20 * 1024 * 1024], (int?)null)), "ratio");
        var encrypted = MakeZip(lua, E("a.lua", "secret"));
        PatchEncryptedFlag(encrypted);
        Hard("encrypted entry", encrypted, "encrypted");
        var tooMany = new WorkshopImportService(factory, storage, owner, new WorkshopLimits { MaxEntries = 10 });
        var many = tooMany.ImportZip(MakeZip(new[] { lua }.Concat(Enumerable.Range(0, 20).Select(i => E($"f{i}.bat"))).ToArray()), Req(true));
        check(many.Status == WorkshopImportStatus.Invalid && many.Message.Contains("too many"), "skip: the entry cap still counts dropped entries");
        var linkFolder = Path.Combine(dir, "withlink");
        Directory.CreateDirectory(linkFolder);
        File.WriteAllText(Path.Combine(linkFolder, "hero_selection.lua"), "x");
        var target = Path.Combine(dir, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.bat"), "x");
        if (TryCreateLink(Path.Combine(linkFolder, "lnk"), target))
        {
            var linked = import.ImportFolder(linkFolder, Req(true));
            check(linked.Status == WorkshopImportStatus.Invalid && linked.Message.Contains("link"), "skip: a link in a folder is still refused with the option on");
        }

        // Skipped entries still obey the name and declared-size rules (their data is never read).
        Hard("duplicate skipped names", MakeZip(lua, E("drop.bat"), E("drop.bat")), "duplicate");
        Hard("case-insensitive duplicate skipped names", MakeZip(lua, E("drop.bat"), E("DROP.BAT")), "duplicate");
        var hugeDeclared = MakeZip(E("big.bat", new string('a', 3000)), lua);
        PatchUncompressedSize(hugeDeclared, 3_000_000_000u);
        Hard("skipped entry declaring 3 GB", hugeDeclared, "big.bat");
        var sumLimits = new WorkshopImportService(factory, storage, owner, new WorkshopLimits { MaxTotalBytes = 1024 });
        var sumZip = MakeZip(lua, E("a.bat", new string('a', 700)), E("b.bat", new string('b', 700)));
        var sumResult = sumLimits.ImportZip(sumZip, Req(true));
        check(sumResult.Status == WorkshopImportStatus.Invalid && sumResult.Message.Contains("too large"), "skip: the declared sizes of skipped entries count against the total cap (" + sumResult.Message + ")");
        check(import.ImportZip(MakeZip(lua, E("a.bat", new string('a', 700))), Req(true)).Success, "skip: a normal skipped entry within the caps is still skipped");

        // Nothing remains / no .lua remains.
        var nothing = import.ImportZip(MakeZip(E("a.bat"), E("b.exe")), Req(true));
        check(nothing.Status == WorkshopImportStatus.Invalid && nothing.Message.Contains("nothing is left"), "skip: nothing remains, refused with a clear message (" + nothing.Message + ")");
        var noLua = import.ImportZip(MakeZip(E("README.md"), E("a.bat")), Req(true));
        check(noLua.Status == WorkshopImportStatus.Invalid && noLua.Message.Contains(".lua") && noLua.Message.Contains("skipping"), "skip: no .lua remains, refused with a clear message (" + noLua.Message + ")");

        // Admin: message, item row, checkbox plumbing.
        var admin = new WorkshopAdminService(factory, import, steam, null);
        var adminOff = admin.ImportZip(zip1, "", "t", "GPL", "");
        check(!adminOff.Success && adminOff.Message.Contains("not allowed"), "skip: admin zip import with the option off is refused");
        var adminOn = admin.ImportZip(zip1, "", "t", "GPL", "", skipDisallowed: true);
        check(adminOn.Success && adminOn.Message.Contains("2 skipped") && adminOn.Message.Contains("quick-install.bat"), "skip: the admin message lists the dropped files (" + adminOn.Message + ")");
        var listed = admin.ListHosted().FirstOrDefault(i => i.Id == adminOn.PublishedFileId);
        check(listed != null && listed.DroppedCount == 2 && listed.DroppedFiles.Count == 2, "skip: the item row carries the dropped files");
        var folderAdmin = admin.ImportFolder(folder, "", "t", "GPL", "", skipDisallowed: true);
        check(folderAdmin.Success && folderAdmin.Message.Contains("3 skipped"), "skip: the admin folder import honours the option");

        // Bounded list: 120 dropped, 50 listed, count exact.
        var bounded = import.ImportZip(MakeZip(new[] { lua }.Concat(Enumerable.Range(0, 120).Select(i => E($"x{i:D3}.bat"))).ToArray()), Req(true));
        check(bounded.Success && bounded.Package!.DroppedCount == 120 && bounded.Package.DroppedFiles.Count == WorkshopPackager.MaxDroppedListed, "skip: the dropped list is bounded (50 names, exact count)");

        // The real item imports identically with both settings.
        if (Directory.Exists(RealItemFolder))
        {
            var a = import.ImportFolder(RealItemFolder, new WorkshopImportRequest { PublishedFileId = RealItemId + 100, SkipDisallowedFiles = false });
            var b = import.ImportFolder(RealItemFolder, new WorkshopImportRequest { PublishedFileId = RealItemId + 101, SkipDisallowedFiles = true });
            var manifestA = File.ReadAllBytes(a.Package!.ManifestPath);
            check(manifestA.SequenceEqual(File.ReadAllBytes(b.Package!.ManifestPath)) && !Encoding.UTF8.GetString(manifestA).Contains("dropped"), "skip: with nothing dropped the manifest has no dropped fields and is byte-identical with both settings (same as without the feature)");
            check(a.Success && b.Success && a.Package!.PackageSha256 == b.Package!.PackageSha256 && b.Package.DroppedCount == 0 && a.Package.FileCount == b.Package.FileCount,
                "skip: the real item 855965029 imports identically with both settings (no dropped files)");
        }
        else
        {
            check(true, "skip: real item comparison SKIPPED (folder not found)");
        }
    }
}
