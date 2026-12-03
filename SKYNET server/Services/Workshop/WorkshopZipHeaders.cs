namespace SKYNET_server.Services.Workshop;

/// <summary>What the central directory (and the local headers) really say, read independently of ZipArchive.</summary>
public sealed record WorkshopZipHeader(string Name, ushort Flags, uint Crc32, bool Encrypted);

public static class WorkshopZipHeaders
{
    /// <summary>Reads the central directory records in order. Throws a refusal for zip64 and for anything malformed.</summary>
    public static List<WorkshopZipHeader> Read(Stream stream, int maxEntries)
    {
        var length = stream.Length;
        var tailSize = (int)Math.Min(length, 22 + 65535);
        var tail = new byte[tailSize];
        stream.Position = length - tailSize;
        ReadExactly(stream, tail);
        var eocd = -1;
        for (var i = tailSize - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                eocd = i;
                break;
            }
        }

        if (eocd < 0)
        {
            throw new WorkshopImportException("the file is not a valid zip");
        }

        int total = BitConverter.ToUInt16(tail, eocd + 10);
        var directorySize = BitConverter.ToUInt32(tail, eocd + 12);
        var directoryOffset = BitConverter.ToUInt32(tail, eocd + 16);
        if (total == 0xFFFF || directoryOffset == 0xFFFFFFFF || directorySize == 0xFFFFFFFF)
        {
            throw new WorkshopImportException("zip64 archives are not supported");
        }

        if (total > maxEntries)
        {
            throw new WorkshopImportException($"too many entries (limit {maxEntries})");
        }

        if (directoryOffset + (long)directorySize > length)
        {
            throw new WorkshopImportException("the file is not a valid zip");
        }

        var directory = new byte[directorySize];
        stream.Position = directoryOffset;
        ReadExactly(stream, directory);
        var result = new List<WorkshopZipHeader>(total);
        var position = 0;
        var localHeader = new byte[30];
        for (var n = 0; n < total; n++)
        {
            if (position + 46 > directory.Length || BitConverter.ToUInt32(directory, position) != 0x02014B50)
            {
                throw new WorkshopImportException("the file is not a valid zip");
            }

            var flags = BitConverter.ToUInt16(directory, position + 8);
            var crc = BitConverter.ToUInt32(directory, position + 16);
            int nameLength = BitConverter.ToUInt16(directory, position + 28);
            int extraLength = BitConverter.ToUInt16(directory, position + 30);
            int commentLength = BitConverter.ToUInt16(directory, position + 32);
            var localOffset = BitConverter.ToUInt32(directory, position + 42);
            if (position + 46 + nameLength + extraLength + commentLength > directory.Length)
            {
                throw new WorkshopImportException("the file is not a valid zip");
            }

            var name = System.Text.Encoding.UTF8.GetString(directory, position + 46, nameLength);
            var encrypted = (flags & 0x0001) != 0 || (flags & 0x0040) != 0;
            if (localOffset + 30L <= length)
            {
                stream.Position = localOffset;
                ReadExactly(stream, localHeader);
                if (BitConverter.ToUInt32(localHeader, 0) == 0x04034B50)
                {
                    var localFlags = BitConverter.ToUInt16(localHeader, 6);
                    encrypted |= (localFlags & 0x0001) != 0 || (localFlags & 0x0040) != 0;
                }
            }

            result.Add(new WorkshopZipHeader(name, flags, crc, encrypted));
            position += 46 + nameLength + extraLength + commentLength;
        }

        stream.Position = 0;
        return result;
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0)
            {
                throw new WorkshopImportException("the file is not a valid zip");
            }

            read += n;
        }
    }
}

/// <summary>Incremental CRC-32 (the zip polynomial).</summary>
public sealed class WorkshopCrc32
{
    private static readonly uint[] Table = BuildTable();
    private uint _crc = 0xFFFFFFFF;

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    public void Append(byte[] buffer, int offset, int count)
    {
        var crc = _crc;
        for (var i = offset; i < offset + count; i++)
        {
            crc = Table[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
        }

        _crc = crc;
    }

    public uint Value => ~_crc;
}
