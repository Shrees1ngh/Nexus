namespace Nexus.Runtime.PhoneStorage;

// Media Foundation can seek to the MP4 index at the end without downloading the intervening data.
internal sealed class GalleryVideoStream(long length, Func<long, int, CancellationToken, Task<byte[]>> fetch) : Stream
{
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _gate = new(1);
    private long _start;
    private byte[] _window = [];
    public override bool CanRead => !_closed.IsCancellationRequested;
    public override bool CanSeek => CanRead;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get; set; }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var next = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));
        return Position = next >= 0 ? next : throw new IOException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, cancellationToken);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var position = Position;
            if (position >= length || count == 0) return 0;
            if (position < _start || position >= _start + _window.Length)
            {
                _window = await fetch(position, (int)Math.Min(512 * 1024, length - position), linked.Token).ConfigureAwait(false);
                _start = position;
            }
            linked.Token.ThrowIfCancellationRequested();
            var index = (int)(position - _start);
            var size = Math.Min(count, _window.Length - index);
            Buffer.BlockCopy(_window, index, buffer, offset, size);
            Position = position + size;
            return size;
        }
        finally { _gate.Release(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _closed.Cancel();
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
