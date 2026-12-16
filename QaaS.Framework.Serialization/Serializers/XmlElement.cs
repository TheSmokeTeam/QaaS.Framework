using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace QaaS.Framework.Serialization.Serializers;

/// <summary>
/// Serializes an XML element as UTF-8 without a byte order mark or declaration.
/// </summary>
public class XmlElement : ISerializer
{
    private static readonly XmlWriterSettings Settings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = true,
        OmitXmlDeclaration = true,
    };

    /// <inheritdoc />
    public byte[]? Serialize(object? data)
    {
        if (data is null) return null;

        // Honor custom ToString implementations and LINQ to XML formatting annotations,
        // including settings inherited from an ancestor or the containing document.
        if (data is not XElement element || element.GetType() != typeof(XElement) || HasSaveOptions(element))
            return Encoding.UTF8.GetBytes(data.ToString() ?? string.Empty);

        using var stream = new XmlOutputStream();
        using (var writer = XmlWriter.Create(stream, Settings))
            element.WriteTo(writer);
        return stream.ToArray();
    }

    private static bool HasSaveOptions(XElement element)
    {
        for (var current = element; current != null; current = current.Parent)
            if (current.Annotation(typeof(SaveOptions)) != null)
                return true;

        return element.Document?.Annotation(typeof(SaveOptions)) != null;
    }
}
