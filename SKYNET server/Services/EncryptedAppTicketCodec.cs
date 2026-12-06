using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SKYNET_server.Services;

/// <summary>What a verified encrypted app ticket says about its owner.</summary>
/// <summary>
/// <paramref name="TicketId"/> is a hex value that identifies the ticket and cannot be changed without invalidating it (the SHA-256 of the
/// keyed tag of a tagged ticket, else the SHA-1 authenticator inside it); it keys replay records, never the ticket text.
/// </summary>
internal readonly record struct DecodedAppTicket(ulong SteamId, uint AppId, uint IssueTime, uint ValidUntil, string TicketId);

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
    // Tagged tickets (apps of backend modules with encryptedAppTickets) start their user data with a 32 byte HMAC-SHA256 tag.
    public const int TagLength = 32;

    /// <summary>
    /// Inverse of <see cref="Create"/>: parses the outer message, decrypts with <paramref name="key"/> and checks the CRC32, the SHA-1
    /// authenticator and the ownership ticket layout. Any failure (wrong key, damaged, truncated, trailing bytes, oversize) gives false.
    /// The digest comparisons are constant-time. Nothing here logs or keeps the key.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> ticket, ReadOnlySpan<byte> key, out DecodedAppTicket decoded, bool requireTag = false)
    {
        decoded = default;
        if (key.Length != 32 || ticket.Length == 0 || ticket.Length > MaxTicketBytes)
        {
            return false;
        }

        try
        {
            return Decode(ticket, key, out decoded, requireTag);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            decoded = default;
            return false;
        }
    }

    private static bool Decode(ReadOnlySpan<byte> ticket, ReadOnlySpan<byte> key, out DecodedAppTicket decoded, bool requireTag)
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
            plain = aes.DecryptCbc(encrypted[EncryptedIvLength..], iv, PaddingMode.None);
        }

        // PKCS7 is checked by hand over the last block: a bad padding is an ordinary failure, not an exception.
        plain = StripPadding(plain);
        if (plain.Length == 0)
        {
            return false;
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

        var ticketId = Convert.ToHexString(digest);
        if (requireTag)
        {
            // The CRC and the SHA-1 are not keyed; only this tag authenticates the plaintext (SteamID, AppID, times, user data).
            if (userLength < TagLength)
            {
                return false;
            }

            var expectedTag = ComputeTag(key, plain.AsSpan(TagLength, (int)userLength - TagLength), ownership);
            if (!CryptographicOperations.FixedTimeEquals(expectedTag, plain.AsSpan(0, TagLength)))
            {
                return false;
            }

            ticketId = Convert.ToHexString(SHA256.HashData(expectedTag));
        }

        decoded = new DecodedAppTicket(
            steamId,
            BinaryPrimitives.ReadUInt32LittleEndian(ownership[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(ownership[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(ownership[36..]),
            ticketId);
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
            // Only the shortest encoding of a value is accepted, and the fifth byte may carry only the top 4 bits of a uint.
            if (shift == 28 && b > 0x0F)
            {
                return false;
            }

            value |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return shift == 0 || b != 0;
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
        uint validUntil,
        bool tagged = false)
    {
        if (key.Length != 32)
        {
            throw new ArgumentException("Encrypted application ticket keys must contain 32 bytes.", nameof(key));
        }

        var ownership = CreateOwnershipTicket(steamId, appId, issueTime, validUntil);
        if (tagged)
        {
            // The tag goes in front of the user data and covers everything the server decides (ownership with SteamID, AppID, times).
            userData = ComputeTag(key, userData, ownership).Concat(userData.ToArray()).ToArray();
        }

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

    /// <summary>HMAC-SHA256 under a key derived from the app key (domain separated), over the user data after the tag and the ownership ticket.</summary>
    private static byte[] ComputeTag(ReadOnlySpan<byte> appKey, ReadOnlySpan<byte> userData, ReadOnlySpan<byte> ownership)
    {
        var tagKey = HMACSHA256.HashData(appKey, "SKYNET-APPTICKET-KEY-v1"u8);
        using var message = new MemoryStream();
        message.Write("SKYNET-APPTICKET-TAG-v1"u8);
        WriteUInt32(message, checked((uint)userData.Length));
        message.Write(userData);
        message.Write(ownership);
        return HMACSHA256.HashData(tagKey, message.ToArray());
    }

    /// <summary>Removes PKCS7 padding; an empty result means the padding was wrong. The padding bytes are examined without early exit.</summary>
    private static byte[] StripPadding(byte[] block)
    {
        if (block.Length == 0)
        {
            return [];
        }

        int pad = block[^1];
        var bad = pad is 0 or > 16 || pad > block.Length ? 1 : 0;
        var checkedPad = Math.Min(Math.Max(pad, 1), Math.Min(16, block.Length));
        for (var i = 1; i <= 16 && i <= block.Length; i++)
        {
            bad |= (i <= checkedPad && block[^i] != pad) ? 1 : 0;
        }

        return bad != 0 ? [] : block[..^pad];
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

    public static bool TryVerify(string ticketBase64, uint appId, ReadOnlySpan<byte> key, long nowSeconds, out DecodedAppTicket decoded, bool requireTag = true)
    {
        decoded = default;
        if (ticketBase64.Length == 0 || ticketBase64.Length > MaxBase64Chars)
        {
            return false;
        }

        var buffer = new byte[EncryptedAppTicketCodec.MaxTicketBytes + 3];
        // Only the canonical text of the bytes (standard alphabet, padded, no whitespace) is accepted: one ticket, one text.
        if (!Convert.TryFromBase64String(ticketBase64, buffer, out var written) ||
            !string.Equals(Convert.ToBase64String(buffer, 0, written), ticketBase64, StringComparison.Ordinal) ||
            !EncryptedAppTicketCodec.TryDecode(buffer.AsSpan(0, written), key, out var candidate, requireTag) ||
            candidate.AppId != appId || candidate.ValidUntil <= nowSeconds)
        {
            return false;
        }

        decoded = candidate;
        return true;
    }
}
