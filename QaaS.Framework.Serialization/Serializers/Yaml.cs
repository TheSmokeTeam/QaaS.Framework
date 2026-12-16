using System.Text;
using YamlDotNet.Serialization;

namespace QaaS.Framework.Serialization.Serializers;

/// <summary>
/// Serializes any C# object to a byte[] representing yaml
/// </summary>
public class Yaml : ISerializer
{
    private readonly YamlDotNet.Serialization.ISerializer _serializer = new SerializerBuilder().Build();

    /// <inheritdoc />
    public byte[]? Serialize(object? data)
    {
        if (data is null) return null;
        using var buffer = new SerializationBuffer<char>();
        using var writer = new YamlWriter(buffer);
        _serializer.Serialize(writer, data);

        var result = new byte[Encoding.UTF8.GetByteCount(buffer.Written)];
        Encoding.UTF8.GetBytes(buffer.Written, result);
        return result;
    }

    // YamlDotNet checks the text writer's encoding when deciding which characters
    // to escape. Match its StringWriter and encode the complete text only once.
    private sealed class YamlWriter(SerializationBuffer<char> buffer) : TextWriter
    {
        public override Encoding Encoding => Encoding.Unicode;
        public override void Write(char value) => buffer.Append(value);
        public override void Write(string? value) => buffer.Append(value.AsSpan());
        public override void Write(ReadOnlySpan<char> value) => buffer.Append(value);
        public override void Write(char[] chars, int index, int count) =>
            buffer.Append(chars.AsSpan(index, count));
    }
}
