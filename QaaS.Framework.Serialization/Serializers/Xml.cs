using System.Xml.Linq;

namespace QaaS.Framework.Serialization.Serializers;

/// <summary>
/// Serializes an XML document using its declared encoding and no additional formatting.
/// </summary>
public class Xml : ISerializer
{
    /// <inheritdoc />
    public byte[]? Serialize(object? data)
    {
        if (data is null) return null;
        using var stream = new XmlOutputStream();
        ((XDocument)data).Save(stream, SaveOptions.DisableFormatting);
        return stream.ToArray();
    }
}
