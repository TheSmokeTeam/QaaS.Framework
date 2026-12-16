using System.Buffers;
using System.Runtime.CompilerServices;

namespace QaaS.Framework.Serialization.Serializers;

/// <summary>
/// Scratch space for one serialization. Only the final, exactly sized byte array
/// belongs to the caller. Return intermediate buffers even on encoding failures.
/// </summary>
internal sealed class SerializationBuffer<T> : IDisposable where T : unmanaged
{
    private T[] _buffer = [];
    private int _length;

    public ReadOnlySpan<T> Written => _buffer.AsSpan(0, _length);

    // YamlDotNet writes the body of a scalar one character at a time.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(T value)
    {
        var destination = _buffer;
        var index = _length;
        if ((uint)index < (uint)destination.Length)
        {
            destination[index] = value;
            _length = index + 1;
        }
        else
        {
            GrowAndAppend(value);
        }
    }

    private void GrowAndAppend(T value)
    {
        Grow(1);
        _buffer[_length++] = value;
    }

    public void Append(ReadOnlySpan<T> values)
    {
        if (values.Length > _buffer.Length - _length)
            Grow(values.Length);

        values.CopyTo(_buffer.AsSpan(_length));
        _length += values.Length;
    }

    private void Grow(int additional)
    {
        var capacity = Math.Max(256, (int)Math.Min(Array.MaxLength, 2L * _buffer.Length));
        var next = ArrayPool<T>.Shared.Rent(Math.Max(checked(_length + additional), capacity));
        Written.CopyTo(next);
        if (_buffer.Length != 0)
            ArrayPool<T>.Shared.Return(_buffer, clearArray: true);
        _buffer = next;
    }

    public void Dispose()
    {
        if (_buffer.Length == 0)
            return;

        ArrayPool<T>.Shared.Return(_buffer, clearArray: true);
        _buffer = [];
        _length = 0;
    }
}
