using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson;

namespace QaaS.Framework.Protocols.Protocols;

/// <summary>
/// Converts the serializer's UTF-8 output directly to BSON for ordinary JSON objects.
/// The driver remains responsible for extended JSON, unusual numbers and invalid inputs.
/// Use one writer per chunk. All returned BSON values own their data.
/// </summary>
internal sealed class MongoDbDocumentWriter : IBufferWriter<byte>, IDisposable
{
    private Utf8JsonWriter? _writer;
    private byte[]? _buffer;
    private int _used;

    public BsonDocument Serialize(object? body)
    {
        if (_writer == null)
            _writer = new Utf8JsonWriter(this, new JsonWriterOptions { MaxDepth = 64, SkipValidation = true });
        else
            _writer.Reset();
        // Some converters inspect the writer's progress. Start each document
        // at the default capacity and return larger buffers between writes.
        if (_buffer is { } buffer && buffer.Length > JsonSerializerOptions.Default.DefaultBufferSize)
            ReleaseBuffer();
        _used = 0;
        JsonSerializer.Serialize(_writer, body);
        return ToDocument(_buffer.AsMemory(0, _used));
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, (_buffer?.Length ?? 0) - _used);
        _used += count;
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        var size = (long)_used + Math.Max(1, sizeHint);
        if (size > Array.MaxLength)
            throw new OutOfMemoryException();
        if (_buffer == null || _buffer.Length < size)
        {
            var capacity = _buffer == null ? JsonSerializerOptions.Default.DefaultBufferSize : Math.Min(2L * _buffer.Length, Array.MaxLength);
            var next = ArrayPool<byte>.Shared.Rent((int)Math.Max(size, capacity));
            _buffer.AsSpan(0, _used).CopyTo(next);
            ReleaseBuffer();
            _buffer = next;
        }
        return _buffer.AsMemory(_used);
    }

    private void ReleaseBuffer()
    {
        if (_buffer == null)
            return;
        ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        _buffer = null;
    }

    public void Dispose()
    {
        try
        {
            _writer?.Dispose();
        }
        finally
        {
            ReleaseBuffer();
        }
    }

    // A converter can write raw JSON. Pass its bytes through the serializer's
    // original UTF-8 conversion without invoking the user's converter a second time.
    private static readonly JsonSerializerOptions Passthrough = new()
    {
        Converters = { new RawJsonConverter() }
    };

    private sealed class RawJsonConverter : JsonConverter<ReadOnlyMemory<byte>>
    {
        public override ReadOnlyMemory<byte> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, ReadOnlyMemory<byte> value, JsonSerializerOptions options) =>
            writer.WriteRawValue(value.Span, skipInputValidation: true);
    }

    private static BsonDocument ToDocument(ReadOnlyMemory<byte> json)
    {
        // The driver parses integers with the current culture. Utf8JsonReader uses invariant signs.
        var format = NumberFormatInfo.CurrentInfo;
        if (
            format.NegativeSign != "-"
            || format.PositiveSign != "+"
            || json.Span.IndexOf("\"$"u8) >= 0
        )
            return ParseWithDriver(json);

        var reader = new Utf8JsonReader(json.Span);
        try
        {
            if (reader.Read() && reader.TokenType == JsonTokenType.StartObject &&
                ReadValue(ref reader) is BsonDocument document && reader.BytesConsumed == json.Length)
                return document;
        }
        catch (JsonException)
        {
            // The driver also accepts shell literals and deeply nested raw values.
        }
        catch (InvalidOperationException) when (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
        {
            // A string may contain unpaired surrogate escapes.
        }

        return ParseWithDriver(json);
    }

    private static BsonDocument ParseWithDriver(ReadOnlyMemory<byte> json) =>
        BsonDocument.Parse(System.Text.Unicode.Utf8.IsValid(json.Span)
            ? Encoding.UTF8.GetString(json.Span)
            : JsonSerializer.Serialize(json, Passthrough));

    private static BsonValue? ReadValue(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var document = new BsonDocument();
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var name = reader.GetString()!;
                    if (name.StartsWith('$') || document.Contains(name) ||
                        !reader.Read() || ReadValue(ref reader) is not { } value)
                        return null;
                    document.Add(name, value);
                }
                return document;
            case JsonTokenType.StartArray:
                var array = new BsonArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (ReadValue(ref reader) is not { } item)
                        return null;
                    array.Add(item);
                }
                return array;
            case JsonTokenType.Null:
                return BsonNull.Value;
            case JsonTokenType.True:
            case JsonTokenType.False:
                return BsonBoolean.Create(reader.GetBoolean());
            case JsonTokenType.String:
                return new BsonString(reader.GetString());
            case JsonTokenType.Number when reader.TryGetInt32(out var small):
                return BsonInt32.Create(small);
            case JsonTokenType.Number when reader.TryGetInt64(out var large):
                return BsonInt64.Create(large);
            case JsonTokenType.Number when reader.ValueSpan.IndexOfAny((byte)'.', (byte)'e', (byte)'E') >= 0 &&
                                           reader.TryGetDouble(out var number) && double.IsFinite(number):
                return BsonDouble.Create(number);
            default:
                return null;
        }
    }
}
