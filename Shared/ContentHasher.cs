using System;
using System.IO;
using System.Security.Cryptography;

namespace SKYNET.Content
{
    /// <summary>SHA-256 per fixed-size chunk (1 MiB) and the hash of a file as the hash of its chunk hashes. C# 7.3, no Span.</summary>
    public static class ContentHasher
    {
        public const int ChunkSize = 1024 * 1024;
        public const int HashSize = 32;

        public static int ChunkCount(long size)
        {
            return size <= 0 ? 0 : (int)((size + ChunkSize - 1) / ChunkSize);
        }

        /// <summary>
        /// Reads the stream to its end and returns the chunk hashes concatenated (32 bytes each). Throws <see cref="InvalidDataException"/>
        /// when the number of bytes read differs from <paramref name="expectedSize"/> (the file changed while it was hashed).
        /// </summary>
        public static byte[] HashChunks(Stream stream, long expectedSize, Action<long> progress, Func<bool> cancelled)
        {
            var count = ChunkCount(expectedSize);
            var result = new byte[count * HashSize];
            var buffer = new byte[ChunkSize];
            long total = 0;
            using (var sha = SHA256.Create())
            {
                for (var i = 0; i < count; i++)
                {
                    if (cancelled != null && cancelled())
                    {
                        throw new OperationCanceledException();
                    }

                    var filled = 0;
                    while (filled < buffer.Length)
                    {
                        var read = stream.Read(buffer, filled, buffer.Length - filled);
                        if (read <= 0)
                        {
                            break;
                        }

                        filled += read;
                    }

                    total += filled;
                    var expected = (int)Math.Min(ChunkSize, expectedSize - (long)i * ChunkSize);
                    if (filled != expected)
                    {
                        throw new InvalidDataException("the file size changed while it was hashed");
                    }

                    var hash = sha.ComputeHash(buffer, 0, filled);
                    Buffer.BlockCopy(hash, 0, result, i * HashSize, HashSize);
                    progress?.Invoke(filled);
                }

                if (stream.Read(buffer, 0, 1) > 0)
                {
                    throw new InvalidDataException("the file size changed while it was hashed");
                }
            }

            return result;
        }

        public static byte[] HashChunk(byte[] buffer, int offset, int count)
        {
            using (var sha = SHA256.Create())
            {
                return sha.ComputeHash(buffer, offset, count);
            }
        }

        /// <summary>The file hash: SHA-256 of the concatenated chunk hashes (an empty file hashes the empty input).</summary>
        public static byte[] FileHash(byte[] chunkHashes)
        {
            using (var sha = SHA256.Create())
            {
                return sha.ComputeHash(chunkHashes ?? new byte[0]);
            }
        }

        public static string Hex(byte[] bytes)
        {
            var chars = new char[bytes.Length * 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = "0123456789abcdef"[bytes[i] >> 4];
                chars[i * 2 + 1] = "0123456789abcdef"[bytes[i] & 15];
            }

            return new string(chars);
        }
    }
}
