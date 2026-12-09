using AetherUI.Runtime;

namespace SKYNET.Aether.Client;

/// <summary>Serves the client's own images (src="asset:&lt;file&gt;") from the img folder next to the executable, as premultiplied BGRA.</summary>
internal sealed class AssetImages : IImageResourceLoader
{
    public const string Scheme = "asset:";
    private static readonly string Root = Path.Combine(Program.BaseDir, "img") + Path.DirectorySeparatorChar;

    public ValueTask<ImageResourceResult> LoadAsync(string source, CancellationToken cancellationToken)
    {
        if (!source.StartsWith(Scheme, StringComparison.Ordinal)) throw new UnauthorizedAccessException(source);
        var path = Path.GetFullPath(Path.Combine(Root, source[Scheme.Length..]));
        if (!path.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException(source);
        if (!File.Exists(path)) throw new InvalidDataException("no image");
        try { return ValueTask.FromResult(GameIcons.Decode(File.ReadAllBytes(path))); }
        catch (IOException) { throw new InvalidDataException("bad image"); }
    }
}

/// <summary>One loader for the engine's resolver (it takes a single one): the asset: and game-icon: schemes.</summary>
internal sealed class ImageLoaders(AssetImages assets, GameIcons icons) : IImageResourceLoader
{
    public ValueTask<ImageResourceResult> LoadAsync(string source, CancellationToken cancellationToken) =>
        source.StartsWith(AssetImages.Scheme, StringComparison.Ordinal) ? assets.LoadAsync(source, cancellationToken) : icons.LoadAsync(source, cancellationToken);
}
