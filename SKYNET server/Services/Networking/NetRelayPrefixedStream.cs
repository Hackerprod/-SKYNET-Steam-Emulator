namespace SKYNET_server.Services.Networking;

/// <summary>
/// Replays a read that was started to sniff the first bytes of a flow, then continues on the inner stream.
/// Lets a TLS handshake or a pump see the bytes that were already read ahead.
/// </summary>
internal sealed class NetRelayPrefixedStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _first;
    private Task<int>? _firstRead;
    private int _offset;
    private int _count;

    public NetRelayPrefixedStream(Stream inner, byte[] firstBuffer, Task<int> firstRead)
    {
        _inner = inner;
        _first = firstBuffer;
        _firstRead = firstRead;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_firstRead != null)
        {
            _count = await _firstRead.WaitAsync(cancellationToken);
            _firstRead = null;
        }

        if (_offset < _count)
        {
            var take = Math.Min(_count - _offset, buffer.Length);
            _first.AsMemory(_offset, take).CopyTo(buffer);
            _offset += take;
            return take;
        }

        return await _inner.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => _inner.WriteAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override void Flush() => _inner.Flush();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
