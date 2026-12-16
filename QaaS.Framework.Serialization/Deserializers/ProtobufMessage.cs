using Google.Protobuf;

namespace QaaS.Framework.Serialization.Deserializers;

/// <summary>
/// Deserializes a byte[] to the C# Protobuf Message object it represents
/// </summary>
public class ProtobufMessage: IDeserializer
{
    /// <inheritdoc />
    public object? Deserialize(byte[]? data, Type? deserializeType)
    {
        if (data is null) return null;
        if (deserializeType == null) throw new ArgumentException(
            "ProtobufMessage deserialization is not possible without specifying " +
            "a specific Protobuf Message object to deserialize to");
        var deserializedData = (IMessage)Activator.CreateInstance(deserializeType, true)!;
        // Decode directly from the existing array. Unlike the span overload this also
        // supports messages generated before IBufferMessage was introduced.
        deserializedData.MergeFrom(data);
        return deserializedData;
    }
}