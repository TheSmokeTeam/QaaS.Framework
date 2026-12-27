using System.Reflection;
using System.Runtime.CompilerServices;
using MessagePack;

namespace QaaS.Framework.Serialization.Deserializers;

/// <summary>
/// Deserializes a byte[] to a C# object serializable to messagepack
/// </summary>
public class MessagePack : IDeserializer
{
    // Resolve the generic overload once, without rooting types from unloadable hook assemblies.
    private static readonly ConditionalWeakTable<Type, Func<byte[], object?>> TypedReaders = new();

    /// <inheritdoc />
    public object? Deserialize(byte[]? data, Type? deserializeType = null)
    {
        if (data is null) return null;
        if (deserializeType is null) return MessagePackSerializer.Deserialize<object?>(data);

        return TypedReaders.GetValue(deserializeType, CreateReader)(data);
    }

    private static Func<byte[], object?> CreateReader(Type type)
    {
        if (type.ContainsGenericParameters || type.IsByRefLike)
        {
            // Preserve the reflection errors for unsupported target types.
            var method = ((Func<ReadOnlyMemory<byte>, MessagePackSerializerOptions?, CancellationToken, object?>)
                MessagePackSerializer.Deserialize<object?>).Method.GetGenericMethodDefinition().MakeGenericMethod(type);
            return data => method.Invoke(null, [(ReadOnlyMemory<byte>)data, null, null]);
        }

        return ((Func<byte[], object?>)Read<object?>).Method.GetGenericMethodDefinition()
            .MakeGenericMethod(type).CreateDelegate<Func<byte[], object?>>();
    }

    private static object? Read<T>(byte[] data)
    {
        try
        {
            return MessagePackSerializer.Deserialize<T>(data);
        }
        catch (MessagePackSerializationException error)
        {
            // Callers previously received the exception wrapped by MethodInfo.Invoke.
            throw new TargetInvocationException(error);
        }
    }
}
