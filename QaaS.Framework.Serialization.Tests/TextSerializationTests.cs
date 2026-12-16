using System.Text;
using System.Xml.Linq;
using YamlDotNet.Serialization;

namespace QaaS.Framework.Serialization.Tests;

[TestFixture]
public class TextSerializationTests
{
    private sealed class CustomElement() : XElement("ignored")
    {
        public override string ToString() => "custom 🌐";
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void XmlElement_PreservesFormattingNamespacesAndInheritedSettings(int annotationDepth)
    {
        XNamespace ns = "urn:example";
        var element = new XElement(ns + "Order",
            new XAttribute("label", "אב & \"\n"),
            new XElement(ns + "Text", "😀\r\n<quoted>" + new string('x', 16385)),
            new XElement(ns + "Empty"),
            new XCData("data ]]> tail"));
        var parent = new XElement("Root", new XAttribute(XNamespace.Xmlns + "q", ns), element);
        var document = new XDocument(parent);
        XObject? owner = annotationDepth switch
        {
            1 => element,
            2 => parent,
            3 => document,
            _ => null,
        };
        owner?.AddAnnotation(SaveOptions.DisableFormatting | SaveOptions.OmitDuplicateNamespaces);
        var expected = Encoding.UTF8.GetBytes(element.ToString());

        var result = new Serializers.XmlElement().Serialize(element);

        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void XmlElement_KeepsObjectConversionsAndRejectsInvalidText()
    {
        var serializer = new Serializers.XmlElement();
        var invalid = new XElement("invalid", "bad\0text");

        Assert.That(serializer.Serialize(null), Is.Null);
        Assert.That(serializer.Serialize("raw"), Is.EqualTo("raw"u8.ToArray()));
        Assert.That(serializer.Serialize(new CustomElement()), Is.EqualTo(Encoding.UTF8.GetBytes("custom 🌐")));
        Assert.Throws<ArgumentException>(() => serializer.Serialize(invalid));
        Assert.That(serializer.Serialize(new XElement("ok")), Is.EqualTo("<ok />"u8.ToArray()));
    }

    [TestCase(null, 0)]
    [TestCase("utf-8", 42)]
    [TestCase("utf-16", 2048)]
    [TestCase("utf-32", 6144)]
    [TestCase("iso-8859-1", 65537)]
    [TestCase("utf-8", 196608)]
    public void Xml_PreservesTheDeclarationPreambleEscapingAndDocumentOrder(string? encoding, int length)
    {
        XNamespace ns = "urn:example";
        var document = new XDocument(
            new XDeclaration("1.0", encoding, "yes"),
            new XComment("test"),
            new XElement(ns + "Payload",
                new XAttribute("id", "A&B"),
                new string('x', length) + "<text> אβ🌐\r\n",
                new XElement(ns + "Child", "last")));
        document.AddAnnotation(SaveOptions.OmitDuplicateNamespaces);
        using var expected = new MemoryStream();
        document.Save(expected, SaveOptions.DisableFormatting);

        var result = new Serializers.Xml().Serialize(document);

        Assert.That(result, Is.EqualTo(expected.ToArray()));
    }

    [Test]
    public void Xml_FailedSerializationDoesNotChangePreviousOrLaterResults()
    {
        var serializer = new Serializers.Xml();
        var value = new XDocument(new XElement("Body", "valid"));
        var first = serializer.Serialize(value);
        var invalid = new XDocument(new XElement("Body", new string('x', 32768) + "\u0001"));

        Assert.Throws<ArgumentException>(() => serializer.Serialize(invalid));
        Assert.Throws<InvalidCastException>(() => serializer.Serialize("not a document"));
        Assert.That(serializer.Serialize(null), Is.Null);

        var next = serializer.Serialize(value);
        Assert.That(next, Is.Not.SameAs(first));
        Assert.That(next, Is.EqualTo(first));
    }

    [TestCase(0)]
    [TestCase(254)]
    [TestCase(255)]
    [TestCase(4096)]
    [TestCase(90001)]
    public void Yaml_PreservesUnicodeLineBreaksQuotingAndAliases(int length)
    {
        var text = new string('z', length) + "🌍\n\tשלום: \"quoted\"\r\nlast";
        var items = new[] { text, "null", string.Empty, "英語" };
        var value = new { Name = "test", Value = items, Alias = items, Price = 12.32m };
        var expected = new SerializerBuilder().Build().Serialize(value);

        var result = new Serializers.Yaml().Serialize(value);

        Assert.That(result, Is.EqualTo(Encoding.UTF8.GetBytes(expected)));
    }

    [Test]
    public void ConcurrentSerializationsReturnIndependentArrays()
    {
        var xml = new Serializers.Xml();
        var yaml = new Serializers.Yaml();
        var responses = new (byte[]? Xml, byte[]? Yaml)[32];
        var payloads = Enumerable.Range(0, responses.Length)
            .Select(i => $"{i}🌐: " + new string((char)('A' + i % 26), i * 321))
            .ToArray();

        Parallel.For(0, payloads.Length, i =>
        {
            var document = new XDocument(new XElement("Payload", payloads[i]));
            responses[i] = (xml.Serialize(document), yaml.Serialize(payloads[i]));
        });

        var expectedYaml = new SerializerBuilder().Build();
        for (var i = 0; i < responses.Length; i++)
        {
            using var expectedXml = new MemoryStream();
            new XDocument(new XElement("Payload", payloads[i])).Save(expectedXml, SaveOptions.DisableFormatting);
            Assert.That(responses[i].Xml, Is.EqualTo(expectedXml.ToArray()));
            Assert.That(responses[i].Yaml, Is.EqualTo(Encoding.UTF8.GetBytes(expectedYaml.Serialize(payloads[i]))));
        }
    }
}
