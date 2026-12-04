using System.Text;

namespace SKYNET.Client.Diag;

/// <summary>Section names of a PE file by a header read only (like GameLauncher.CheckX64). Used for the `.bind` protection-section hint.</summary>
public static class PeSections
{
    public static List<string>? Read(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Read(fs);
        }
        catch { return null; }
    }

    public static List<string>? Read(Stream fs)
    {
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);
        if (fs.Length < 0x40) return null;
        fs.Position = 0;
        if (br.ReadUInt16() != 0x5A4D) return null;
        fs.Position = 0x3C;
        var pe = br.ReadInt32();
        if (pe < 0 || pe + 24 > fs.Length) return null;
        fs.Position = pe;
        if (br.ReadUInt32() != 0x00004550) return null;
        fs.Position = pe + 6;
        int n = br.ReadUInt16();
        fs.Position = pe + 20;
        int opt = br.ReadUInt16();
        var first = (long)pe + 24 + opt;
        var names = new List<string>();
        for (var i = 0; i < n && i < 96; i++)
        {
            var at = first + i * 40L;
            if (at + 8 > fs.Length) break;
            fs.Position = at;
            var raw = br.ReadBytes(8);
            names.Add(Encoding.ASCII.GetString(raw).TrimEnd('\0'));
        }
        return names;
    }

    /// <summary>True when the file has a section named `.bind` (the Steam-DRM-style wrapper section).</summary>
    public static bool HasBindSection(string path) => Read(path)?.Any(s => string.Equals(s, ".bind", StringComparison.Ordinal)) == true;
}
