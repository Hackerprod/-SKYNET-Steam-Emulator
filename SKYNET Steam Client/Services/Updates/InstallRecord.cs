using System.Text.Json;

namespace SKYNET.Client.Services.Updates;

/// <summary>
/// The launcher's own record of the last update it applied (<c>.skynet-update\install.json</c> under the update root). Only read here:
/// a later slice writes it. Absent or unreadable simply means "no record".
/// </summary>
internal static class InstallRecord
{
    public static string? ReadManifestId(string root)
    {
        try
        {
            var path = Path.Combine(root, ".skynet-update", "install.json");
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 1024 * 1024) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (doc.RootElement.TryGetProperty("manifestId", out var id) && id.ValueKind == JsonValueKind.String) return id.GetString();
        }
        catch (Exception) { }
        return null;
    }
}
