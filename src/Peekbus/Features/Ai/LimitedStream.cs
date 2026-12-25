namespace Peekbus.Features.Ai;

internal sealed class LimitedStream(Stream inner, long most) : Stream
{
    public const long MostInAnswer = 64L * 1024 * 1024;
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Counted(inner.Read(buffer, offset, count));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default) => Counted(await inner.ReadAsync(buffer, cancel));
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel) => ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Counted(int read) => (_read += read) <= most ? read : throw new AiException("The answer was larger than Peekbus accepts, so it stopped reading.");

    protected override void Dispose(bool isDisposing)
    {
        if (isDisposing) inner.Dispose();
        base.Dispose(isDisposing);
    }
}
