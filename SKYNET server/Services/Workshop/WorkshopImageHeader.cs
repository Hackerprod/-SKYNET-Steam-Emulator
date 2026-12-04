namespace SKYNET_server.Services.Workshop;

public sealed class WorkshopImageInfo
{
    /// <summary>"png", "jpg", "gif", "webp" or empty when the bytes are none of them.</summary>
    public string Type { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
}

/// <summary>
/// Header-only image check (no decoder is ever run on third-party bytes): signature, dimensions and a pixel budget.
/// Only png and jpeg are kept; the rest is named so the admin gets an honest message.
/// </summary>
public static class WorkshopImageHeader
{
    public const int MaxSide = 4096;
    public const long MaxPixels = 16_000_000;
    private const int MaxJpegSegments = 64;

    /// <summary>Identifies the type and, for png/jpeg, reads the dimensions. Returns null for a png/jpeg whose header is malformed.</summary>
    public static WorkshopImageInfo? Read(byte[] data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            return ReadPng(data);
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return ReadJpeg(data);
        }

        if (data.Length >= 6 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8')
        {
            return new WorkshopImageInfo { Type = "gif" };
        }

        if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
        {
            return new WorkshopImageInfo { Type = "webp" };
        }

        return new WorkshopImageInfo();
    }

    /// <summary>Null when the image is acceptable, else the reason (short, safe to show).</summary>
    public static string? Reject(byte[] data, out string extension)
    {
        extension = string.Empty;
        var info = Read(data);
        if (info == null)
        {
            return "the image header is malformed";
        }

        if (info.Type is "gif" or "webp")
        {
            return $"the image is {info.Type.ToUpperInvariant()}, only png/jpeg are kept";
        }

        if (info.Type.Length == 0)
        {
            return "the image is neither png nor jpeg";
        }

        if (info.Width < 1 || info.Height < 1)
        {
            return "the image has no size";
        }

        if (info.Width > MaxSide || info.Height > MaxSide || (long)info.Width * info.Height > MaxPixels)
        {
            return $"the image is too large in pixels ({info.Width}x{info.Height}; limit {MaxSide} per side and 16 megapixels)";
        }

        extension = info.Type;
        return null;
    }

    private static WorkshopImageInfo? ReadPng(byte[] d)
    {
        // signature (8) + first chunk: length (4), type (4), width (4), height (4)
        if (d.Length < 24 || BigEndian32(d, 8) != 13 || d[12] != 'I' || d[13] != 'H' || d[14] != 'D' || d[15] != 'R')
        {
            return null;
        }

        var width = BigEndian32(d, 16);
        var height = BigEndian32(d, 20);
        if (width < 1 || height < 1)
        {
            return null;
        }

        return new WorkshopImageInfo { Type = "png", Width = (int)Math.Min(width, int.MaxValue), Height = (int)Math.Min(height, int.MaxValue) };
    }

    private static WorkshopImageInfo? ReadJpeg(byte[] d)
    {
        var pos = 2;
        for (var segments = 0; segments < MaxJpegSegments; segments++)
        {
            // find the next marker: 0xFF then a non-0xFF, non-0x00 byte (fill bytes are skipped)
            while (pos < d.Length && d[pos] != 0xFF)
            {
                pos++;
            }

            while (pos < d.Length && d[pos] == 0xFF)
            {
                pos++;
            }

            if (pos >= d.Length)
            {
                return null;
            }

            var marker = d[pos++];
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                continue; // no length field
            }

            if (marker == 0xD9 || marker == 0xDA)
            {
                return null; // end of image or start of scan without a frame header
            }

            if (pos + 2 > d.Length)
            {
                return null;
            }

            var length = (d[pos] << 8) | d[pos + 1];
            if (length < 2 || pos + length > d.Length)
            {
                return null; // the segment claims more bytes than there are
            }

            var isFrame = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isFrame)
            {
                if (length < 8)
                {
                    return null;
                }

                var height = (d[pos + 3] << 8) | d[pos + 4];
                var width = (d[pos + 5] << 8) | d[pos + 6];
                if (width < 1 || height < 1)
                {
                    return null;
                }

                return new WorkshopImageInfo { Type = "jpg", Width = width, Height = height };
            }

            pos += length;
        }

        return null;
    }

    private static long BigEndian32(byte[] d, int offset) =>
        ((long)d[offset] << 24) | ((long)d[offset + 1] << 16) | ((long)d[offset + 2] << 8) | d[offset + 3];
}
