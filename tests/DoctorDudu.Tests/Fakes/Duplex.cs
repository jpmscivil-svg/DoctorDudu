using System.Threading.Channels;

namespace DoctorDudu.Tests.Fakes;

/// <summary>
/// An in-memory, bidirectional byte stream pair. Never touches sockets or DNS.
/// Optional fragmentation splits every write into tiny chunks to exercise partial reads.
/// </summary>
public static class Duplex
{
    public static (PipeEnd A, PipeEnd B) Create(bool fragment = false)
    {
        var aToB = Channel.CreateUnbounded<byte[]>();
        var bToA = Channel.CreateUnbounded<byte[]>();
        return (new PipeEnd(bToA, aToB, fragment), new PipeEnd(aToB, bToA, fragment));
    }
}

public sealed class PipeEnd(Channel<byte[]> inbound, Channel<byte[]> outbound, bool fragment) : Stream
{
    private byte[]? _current;
    private int _offset;
    private bool _disposed;
    private int _rng = 7;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (_current is null || _offset >= _current.Length)
        {
            if (!await inbound.Reader.WaitToReadAsync(ct)) return 0;
            if (inbound.Reader.TryRead(out var next)) { _current = next; _offset = 0; }
        }
        var n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsSpan(_offset, n).CopyTo(buffer.Span);
        _offset += n;
        return n;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PipeEnd));
        if (!fragment)
        {
            if (!outbound.Writer.TryWrite(buffer.ToArray())) throw new IOException("Peer closed.");
            return ValueTask.CompletedTask;
        }
        var data = buffer.ToArray();
        var i = 0;
        while (i < data.Length)
        {
            _rng = (_rng * 1103515245 + 12345) & 0x7fffffff;
            var size = Math.Min(1 + _rng % 3, data.Length - i);
            if (!outbound.Writer.TryWrite(data.AsSpan(i, size).ToArray())) throw new IOException("Peer closed.");
            i += size;
        }
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Closes this end: the peer reads end-of-stream.</summary>
    public void CloseOutput() => outbound.Writer.TryComplete();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            outbound.Writer.TryComplete();
            inbound.Writer.TryComplete();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Records every byte in both directions (T10 wire capture).</summary>
public sealed class TapStream(Stream inner) : Stream
{
    public MemoryStream Sent { get; } = new();
    public MemoryStream Received { get; } = new();

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct);
        lock (Received) Received.Write(buffer.Span[..n]);
        return n;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        lock (Sent) Sent.Write(buffer.Span);
        await inner.WriteAsync(buffer, ct);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}
