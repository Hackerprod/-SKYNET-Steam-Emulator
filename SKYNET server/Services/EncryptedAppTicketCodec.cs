using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SKYNET_server.Services;

/// <summary>What a verified encrypted app ticket says about its owner.</summary>
internal readonly record struct DecodedAppTicket(ulong SteamId, uint AppId, uint IssueTime, uint ValidUntil);

internal static class EncryptedAppTicketCodec
{
    /// <summary>Largest ticket (encoded bytes) the decoder looks at.</summary>
    public const int MaxTicketBytes = 64 * 1024;

    private const uint TicketVersion = 1;
    private const uint OwnershipTicketVersion = 4;
    private const int EncryptedIvLength = 16;
    private const int DigestLength = 20;
    // The fixed part of the version 4 ownership ticket, before the AppID count.
    private const int OwnershipHeaderLength = 40;

    /// <summary>
    /// Inverse of <see cref="Create"/>: parses the outer message, decrypts with <paramref name="key"/> and checks the CRC32, the SHA-1
    /// authenticator and the ownership ticket layout. Any failure (wrong key, damaged, truncated, trailing bytes, oversize) gives false.
    /// The digest comparisons are constant-time. Nothing here logs or keeps the key.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> ticket, ReadOnlySpan<byte> key, out DecodedAppTicket decoded)
    {
        decoded = default;
        if (key.Length != 32 || ticket.Length == 0 || ticket.Length > MaxTicketBytes)
        {
            return false;
        }

        try
        {
            return Decode(ticket, key, out decoded);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            decoded = default;
            return false;
        }
    }

    private static bool Decode(ReadOnlySpan<byte> ticket, ReadOnlySpan<byte> key, out DecodedAppTicket decoded)
    {
        decoded = default;
        uint version = 0, crc = 0, userLength = 0, ownershipLength = 0;
        var seen = 0;
        ReadOnlySpan<byte> encrypted = default;
        var position = 0;
        while (position < ticket.Length)
        {
            if (!ReadVarint(ticket, ref position, out var tag))
            {
                return false;
            }

            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (field is < 1 or > 5 || (seen & (1 << field)) != 0)
            {
                return false;
            }

            seen |= 1 << field;
            if (field == 5)
            {
                if (wire != 2 || !ReadVarint(ticket, ref position, out var length) || length > (uint)(ticket.Length - position))
                {
                    return false;
                }

                encrypted = ticket.Slice(position, (int)length);
                position += (int)length;
                continue;
            }

            if (wire != 0 || !ReadVarint(ticket, ref position, out var value))
            {
                return false;
            }

            switch (field)
            {
                case 1: version = value; break;
                case 2: crc = value; break;
                case 3: userLength = value; break;
                default: ownershipLength = value; break;
            }
        }

        if (seen != 0b111110 || version != TicketVersion)
        {
            return false;
        }

        // 16 bytes of encrypted IV, then at least one CBC block.
        if (encrypted.Length < 2 * EncryptedIvLength || (encrypted.Length - EncryptedIvLength) % 16 != 0)
        {
            return false;
        }

        byte[] plain;
        using (var aes = Aes.Create())
        {
            aes.Key = key.ToArray();
            var iv = aes.DecryptEcb(encrypted[..EncryptedIvLength], PaddingMode.None);
            plain = aes.DecryptCbc(encrypted[EncryptedIvLength..], iv, PaddingMode.PKCS7);
        }

        const int trailer = 8 + DigestLength + 4;
        if (userLength > MaxTicketBytes || ownershipLength < OwnershipHeaderLength + 2 ||
            (long)userLength + ownershipLength + trailer != plain.Length)
        {
            return false;
        }

        Span<byte> actualCrc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(actualCrc, Crc32.Compute(plain.AsSpan(0, plain.Length)));
        Span<byte> expectedCrc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(expectedCrc, crc);
        var authOffset = (int)(userLength + ownershipLength);
        var authenticator = plain.AsSpan(authOffset);
        if (!CryptographicOperations.FixedTimeEquals(actualCrc, expectedCrc) ||
            BinaryPrimitives.ReadUInt32LittleEndian(authenticator) != 1 ||
            BinaryPrimitives.ReadUInt32LittleEndian(authenticator[4..]) != DigestLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(authenticator[(8 + DigestLength)..]) != ownershipLength)
        {
            return false;
        }

        var digest = SHA1.HashData(plain.AsSpan(0, authOffset + 8));
        if (!CryptographicOperations.FixedTimeEquals(digest, authenticator.Slice(8, DigestLength)))
        {
            return false;
        }

        var ownership = plain.AsSpan((int)userLength, (int)ownershipLength);
        var appCount = BinaryPrimitives.ReadUInt16LittleEndian(ownership[OwnershipHeaderLength..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(ownership) != ownershipLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(ownership[4..]) != OwnershipTicketVersion ||
            appCount > 64 ||
            OwnershipHeaderLength + 2 + (long)appCount * 4 + 4 != ownershipLength)
        {
            return false;
        }

        var steamId = BinaryPrimitives.ReadUInt64LittleEndian(ownership[8..]);
        if (steamId == 0)
        {
            return false;
        }

        decoded = new DecodedAppTicket(
            steamId,
            BinaryPrimitives.ReadUInt32LittleEndian(ownership[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(ownership[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(ownership[36..]));
        return true;
    }

    private static bool ReadVarint(ReadOnlySpan<byte> data, ref int position, out uint value)
    {
        value = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            if (position >= data.Length)
            {
                return false;
            }

            var b = data[position++];
            value |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        return false;
    }

    public static byte[] Create(
        ulong steamId,
        uint appId,
        ReadOnlySpan<byte> userData,
        ReadOnlySpan<byte> key,
        uint issueTime,
        uint validUntil)
    {
        if (key.Length != 32)
        {
            throw new ArgumentException("Encrypted application ticket keys must contain 32 bytes.", nameof(key));
        }

        var ownership = CreateOwnershipTicket(steamId, appId, issueTime, validUntil);
        var plainTicket = CreatePlainTicket(userData, ownership);
        var encryptedTicket = Encrypt(plainTicket, key);

        using var output = new MemoryStream();
        WriteVarintField(output, 1, TicketVersion);
        WriteVarintField(output, 2, Crc32.Compute(plainTicket));
        WriteVarintField(output, 3, checked((uint)userData.Length));
        WriteVarintField(output, 4, checked((uint)ownership.Length));
        WriteBytesField(output, 5, encryptedTicket);
        return output.ToArray();
    }

    private static byte[] CreatePlainTicket(ReadOnlySpan<byte> userData, byte[] ownership)
    {
        using var output = new MemoryStream();
        output.Write(userData);
        output.Write(ownership);

        // The legacy ticket authenticator is part of the decrypted payload. Its
        // SHA-1 covers the whole ticket through the first eight authenticator bytes.
        WriteUInt32(output, 1);
        WriteUInt32(output, DigestLength);
        var authenticatedLength = checked((int)output.Length);
        var authenticated = output.GetBuffer().AsSpan(0, authenticatedLength);
        output.Write(SHA1.HashData(authenticated));
        WriteUInt32(output, checked((uint)ownership.Length));
        return output.ToArray();
    }

    private static byte[] CreateOwnershipTicket(
        ulong steamId,
        uint appId,
        uint issueTime,
        uint validUntil)
    {
        // Version 4 consists of the fixed 40-byte ownership header followed by
        // a bounded AppID list and VAC status. The base AppID is included so
        // BUserOwnsAppInTicket and GetTicketAppID agree for every title.
        const ushort appCount = 1;
        const int versionFourLength = 2 + appCount * sizeof(uint) + sizeof(uint);
        const int ownershipLength = OwnershipHeaderLength + versionFourLength;

        using var output = new MemoryStream(ownershipLength);
        WriteUInt32(output, ownershipLength);
        WriteUInt32(output, OwnershipTicketVersion);
        WriteUInt64(output, steamId);
        WriteUInt32(output, appId);
        WriteUInt32(output, 0);
        WriteUInt32(output, 0);
        WriteUInt32(output, 0);
        WriteUInt32(output, issueTime);
        WriteUInt32(output, validUntil);
        WriteUInt16(output, appCount);
        WriteUInt32(output, appId);
        WriteUInt32(output, 0);
        return output.ToArray();
    }

    private static byte[] Encrypt(byte[] plainTicket, ReadOnlySpan<byte> key)
    {
        var iv = RandomNumberGenerator.GetBytes(EncryptedIvLength);
        using var aes = Aes.Create();
        aes.Key = key.ToArray();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;

        byte[] encryptedIv;
        using (var encryptor = aes.CreateEncryptor())
        {
            encryptedIv = encryptor.TransformFinalBlock(iv, 0, iv.Length);
        }

        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.IV = iv;
        byte[] encryptedPayload;
        using (var encryptor = aes.CreateEncryptor())
        {
            encryptedPayload = encryptor.TransformFinalBlock(plainTicket, 0, plainTicket.Length);
        }

        var result = new byte[encryptedIv.Length + encryptedPayload.Length];
        Buffer.BlockCopy(encryptedIv, 0, result, 0, encryptedIv.Length);
        Buffer.BlockCopy(encryptedPayload, 0, result, encryptedIv.Length, encryptedPayload.Length);
        return result;
    }

    private static void WriteBytesField(Stream output, int fieldNumber, ReadOnlySpan<byte> value)
    {
        WriteVarint(output, checked((uint)((fieldNumber << 3) | 2)));
        WriteVarint(output, checked((uint)value.Length));
        output.Write(value);
    }

    private static void WriteVarintField(Stream output, int fieldNumber, uint value)
    {
        WriteVarint(output, checked((uint)(fieldNumber << 3)));
        WriteVarint(output, value);
    }

    private static void WriteVarint(Stream output, uint value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        output.WriteByte((byte)value);
    }

    private static void WriteUInt16(Stream output, ushort value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
        output.Write(buffer);
    }

    private static void WriteUInt32(Stream output, uint value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        output.Write(buffer);
    }

    private static void WriteUInt64(Stream output, ulong value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        output.Write(buffer);
    }

    private static class Crc32
    {
        private static readonly uint[] Table = CreateTable();

        public static uint Compute(ReadOnlySpan<byte> data)
        {
            var crc = uint.MaxValue;
            foreach (var value in data)
            {
                crc = (crc >> 8) ^ Table[(crc ^ value) & 0xFF];
            }
            return ~crc;
        }

        private static uint[] CreateTable()
        {
            const uint polynomial = 0xEDB88320;
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                var value = i;
                for (var bit = 0; bit < 8; bit++)
                {
                    value = (value >> 1) ^ ((value & 1) != 0 ? polynomial : 0);
                }
                table[i] = value;
            }
            return table;
        }
    }
}

/// <summary>
/// The check the backend host function runs on a ticket text posted by a game: bounded base64, decode with the app key, AppID, expiry.
/// Shared with the VM test harness so both hosts answer the same.
/// </summary>
internal static class SteamTicketVerifier
{
    /// <summary>Base64 characters of the largest ticket the decoder accepts (with padding).</summary>
    public const int MaxBase64Chars = (EncryptedAppTicketCodec.MaxTicketBytes + 2) / 3 * 4;

    public static bool TryVerify(string ticketBase64, uint appId, ReadOnlySpan<byte> key, long nowSeconds, out DecodedAppTicket decoded)
    {
        decoded = default;
        if (ticketBase64.Length == 0 || ticketBase64.Length > MaxBase64Chars)
        {
            return false;
        }

        var buffer = new byte[EncryptedAppTicketCodec.MaxTicketBytes + 3];
        if (!Convert.TryFromBase64String(ticketBase64, buffer, out var written) ||
            !EncryptedAppTicketCodec.TryDecode(buffer.AsSpan(0, written), key, out var candidate) ||
            candidate.AppId != appId || candidate.ValidUntil <= nowSeconds)
        {
            return false;
        }

        decoded = candidate;
        return true;
    }
}
