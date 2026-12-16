using YamlDotNet.Serialization;

namespace QaaS.Framework.Serialization.Deserializers;

/// <summary>
/// Deserializes a byte[] to a C# object representing yaml
/// </summary>
public class Yaml: IDeserializer
{
    private readonly YamlDotNet.Serialization.IDeserializer _deserializer = new DeserializerBuilder().Build();

    /// <inheritdoc />
    public object? Deserialize(byte[]? data, Type? deserializeType = null)
    {
        if (data is null) return null;
        if (deserializeType == typeof(string) && data.Length == 0)
        {
            return string.Empty;
        }

        using var stream = new MemoryStream(data);
        // A small scalar does not need full-sized byte and character buffers.
        // Keep StreamReader's BOM detection and incremental UTF-8 decoding.
        using var reader = new StreamReader(stream, bufferSize: Math.Clamp(data.Length, 128, 1024));
        return deserializeType != null
            ? _deserializer.Deserialize(reader, deserializeType)
            : _deserializer.Deserialize(reader);
    }
}
