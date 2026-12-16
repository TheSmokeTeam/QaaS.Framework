namespace QaaS.Framework.Serialization.Serializers;

/// <summary>
/// Collects encoded XML without allocating a string or a growing array for every document.
/// Only the final copy belongs to the caller.
/// </summary>
internal sealed class XmlOutputStream : Stream
{
    private readonly SerializationBuffer<byte> _buffer = new();

    public byte[] ToArray() => _buffer.Written.ToArray();

    public override void Write(byte[] bytes, int offset, int count) =>
        _buffer.Append(bytes.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> bytes) => _buffer.Append(bytes);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _buffer.Dispose();
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override bool CanWrite => true;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] bytes, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
