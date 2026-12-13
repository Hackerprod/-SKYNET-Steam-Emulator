using System.Collections.Concurrent;
using System.Security.Cryptography;
using AetherUI.Runtime;

namespace SKYNET.Aether.Client.Ui;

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

/// <summary>
/// Serves user avatars (src="avatar:&lt;steamId&gt;?v=&lt;hash&gt;") from the bytes the server client fetched. The hash is part of the URL, so a changed avatar
/// is a new image for the engine's cache.
/// </summary>
internal sealed class AvatarImages : IImageResourceLoader
{
    public const string Scheme = "avatar:";
    private readonly ConcurrentDictionary<ulong, (byte[] Bytes, string Hash)> _avatars = new();

    /// <summary>Stores (or, with no bytes, removes) the avatar of a user. Callable from any thread.</summary>
    public void Set(ulong steamId, byte[]? bytes)
    {
        if (bytes is { Length: > 0 }) _avatars[steamId] = (bytes, Convert.ToHexString(SHA1.HashData(bytes))[..8]);
        else _avatars.TryRemove(steamId, out _);
    }

    /// <summary>The image URL of a user, or null when there is no avatar.</summary>
    public string? Url(ulong steamId) => _avatars.TryGetValue(steamId, out var a) ? Scheme + steamId + "?v=" + a.Hash : null;

    public ValueTask<ImageResourceResult> LoadAsync(string source, CancellationToken cancellationToken)
    {
        if (!source.StartsWith(Scheme, StringComparison.Ordinal)) throw new UnauthorizedAccessException(source);
        var key = source[Scheme.Length..];
        var q = key.IndexOf('?');
        if (q >= 0) key = key[..q];
        if (!ulong.TryParse(key, out var steamId) || !_avatars.TryGetValue(steamId, out var a)) throw new InvalidDataException("no avatar");
        return ValueTask.FromResult(GameIcons.Decode(a.Bytes));
    }
}

/// <summary>One loader for the engine's resolver (it takes a single one): the asset:, avatar: and game-icon: schemes.</summary>
internal sealed class ImageLoaders(AssetImages assets, GameIcons icons, AvatarImages avatars) : IImageResourceLoader
{
    public ValueTask<ImageResourceResult> LoadAsync(string source, CancellationToken cancellationToken) =>
        source.StartsWith(AssetImages.Scheme, StringComparison.Ordinal) ? assets.LoadAsync(source, cancellationToken)
        : source.StartsWith(AvatarImages.Scheme, StringComparison.Ordinal) ? avatars.LoadAsync(source, cancellationToken)
        : icons.LoadAsync(source, cancellationToken);
}
