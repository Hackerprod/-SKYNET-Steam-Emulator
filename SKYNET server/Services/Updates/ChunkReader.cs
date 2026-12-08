using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SKYNET.Content;

namespace SKYNET_server.Services.Updates;

/// <summary>Windows background mode of the calling thread (low CPU and disk priority); a no-op elsewhere.</summary>
internal static class BackgroundMode
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);

    private const int Begin = 0x00010000;
    private const int End = 0x00020000;

    public static bool Enter()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try { return SetThreadPriority(GetCurrentThread(), Begin); } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    public static void Leave(bool entered)
    {
        if (entered)
        {
            SetThreadPriority(GetCurrentThread(), End);
        }
    }
}

/// <summary>
/// Reads a file in 4 MiB blocks on a reader thread while the calling thread hashes them (bounded queue), so the disk is never idle while a
/// chunk is hashed and each disk request is large (a USB disk is about twice as fast with 4 MiB reads as with 1 MiB reads). The chunk hashes are
/// the ones <see cref="ContentHasher.HashChunks"/> gives: SHA-256 of every 1 MiB chunk. Chunks flagged in <c>skip</c> are not read.
/// </summary>
internal static class ChunkReader
{
    public const int BlockChunks = 4;
    private const int QueueDepth = 3;

    private sealed record Block(byte[] Buffer, int FirstChunk, int Bytes);

    /// <summary>Fills <paramref name="sha"/> (32 bytes per chunk) and, when given, <paramref name="md5"/> (16 bytes per chunk) for every chunk not skipped. Returns the bytes read.</summary>
    public static long Read(string path, long length, bool[]? skip, byte[] sha, byte[]? md5, Action<long> advance, Func<bool> cancelled)
    {
        var count = ContentHasher.ChunkCount(length);
        var anyNeeded = false;
        for (var i = 0; i < count && !anyNeeded; i++)
        {
            anyNeeded = skip == null || !skip[i];
        }

        if (!anyNeeded)
        {
            return 0;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        using var queue = new BlockingCollection<Block>(QueueDepth);
        using var stop = new CancellationTokenSource();
        Exception? failure = null;
        var reader = new Thread(() =>
        {
            var background = BackgroundMode.Enter();
            try
            {
                ReadLoop(stream, length, count, skip, queue, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // the consumer stopped
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                BackgroundMode.Leave(background);
                queue.CompleteAdding();
            }
        }) { IsBackground = true, Name = "content-read" };
        reader.Start();

        long read = 0;
        try
        {
            foreach (var block in queue.GetConsumingEnumerable())
            {
                try
                {
                    var first = block.FirstChunk;
                    for (var offset = 0; offset < block.Bytes; offset += ContentHasher.ChunkSize)
                    {
                        if (cancelled())
                        {
                            throw new OperationCanceledException();
                        }

                        var n = Math.Min(ContentHasher.ChunkSize, block.Bytes - offset);
                        var data = new ReadOnlySpan<byte>(block.Buffer, offset, n);
                        SHA256.HashData(data, sha.AsSpan(first * ContentHasher.HashSize, ContentHasher.HashSize));
                        if (md5 != null)
                        {
                            MD5.HashData(data, md5.AsSpan(first * 16, 16));
                        }

                        first++;
                        read += n;
                        advance(n);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(block.Buffer);
                }
            }
        }
        finally
        {
            stop.Cancel();
            while (queue.TryTake(out var left))
            {
                ArrayPool<byte>.Shared.Return(left.Buffer);
            }

            reader.Join();
        }

        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return read;
    }

    private static void ReadLoop(FileStream stream, long length, int count, bool[]? skip, BlockingCollection<Block> queue, CancellationToken stop)
    {
        var i = 0;
        while (i < count)
        {
            if (skip != null && skip[i])
            {
                i++;
                continue;
            }

            var end = i;
            while (end < count && (skip == null || !skip[end]))
            {
                end++;
            }

            var offset = (long)i * ContentHasher.ChunkSize;
            if (stream.Position != offset)
            {
                stream.Seek(offset, SeekOrigin.Begin);
            }

            for (var c = i; c < end; c += BlockChunks)
            {
                stop.ThrowIfCancellationRequested();
                var chunks = Math.Min(BlockChunks, end - c);
                var bytes = (int)Math.Min((long)chunks * ContentHasher.ChunkSize, length - (long)c * ContentHasher.ChunkSize);
                var buffer = ArrayPool<byte>.Shared.Rent(BlockChunks * ContentHasher.ChunkSize);
                try
                {
                    var filled = 0;
                    while (filled < bytes)
                    {
                        var n = stream.Read(buffer, filled, bytes - filled);
                        if (n <= 0)
                        {
                            throw new InvalidDataException("the file size changed while it was hashed");
                        }

                        filled += n;
                    }

                    queue.Add(new Block(buffer, c, bytes), stop);
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    throw;
                }
            }

            i = end;
        }

        if (skip == null && stream.Read(new byte[1], 0, 1) > 0)
        {
            throw new InvalidDataException("the file size changed while it was hashed");
        }
    }
}
