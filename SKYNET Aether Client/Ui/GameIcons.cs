using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AetherUI.Runtime;

namespace SKYNET.Aether.Client.Ui;

/// <summary>Serves the PNG icon bytes of the library games (src="game-icon:&lt;id&gt;") as premultiplied BGRA.</summary>
internal sealed class GameIcons : IImageResourceLoader
{
    public const string Scheme = "game-icon:";
    private readonly ConcurrentDictionary<string, byte[]> _png = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string gameId, byte[]? png)
    {
        if (png is { Length: > 0 }) _png[gameId] = png; else _png.TryRemove(gameId, out _);
    }

    public ValueTask<ImageResourceResult> LoadAsync(string source, CancellationToken cancellationToken)
    {
        if (!source.StartsWith(Scheme, StringComparison.Ordinal)) throw new UnauthorizedAccessException(source);
        if (!_png.TryGetValue(source[Scheme.Length..], out var bytes)) throw new InvalidDataException("no icon");
        return ValueTask.FromResult(Decode(bytes));
    }

    /// <summary>PNG bytes to premultiplied BGRA; InvalidDataException when the bytes are not an image.</summary>
    internal static ImageResourceResult Decode(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            using var bmp = new Bitmap(ms);
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                var pixels = new byte[bmp.Width * bmp.Height * 4];
                for (var y = 0; y < bmp.Height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * bmp.Width * 4, bmp.Width * 4);
                return new ImageResourceResult(new ImageDimensions(bmp.Width, bmp.Height), pixels);
            }
            finally { bmp.UnlockBits(data); }
        }
        catch (ArgumentException) { throw new InvalidDataException("bad icon"); }
    }
}
