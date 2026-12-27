using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nest;
using QaaS.Framework.Protocols.ConfigurationObjects.Elastic;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class ElasticMaterializationTests
{
    private sealed class Document
    {
        [JsonIgnore]
        public int Visits { get; private set; }

        [JsonPropertyName("@timestamp")]
        public string Timestamp
        {
            get
            {
                Visits++;
                return "2025-06-02T10:00:00+02:00";
            }
        }

        public object[] Payload { get; } = [14, "Ω", true];
    }

    private static ElasticProtocol Reader(string path, params object[] documents)
    {
        var page = new Mock<ISearchResponse<object>>();
        page.SetupGet(x => x.ScrollId).Returns("cursor");
        page.SetupGet(x => x.Documents).Returns(documents);
        var end = new Mock<ISearchResponse<object>>();
        end.SetupGet(x => x.Documents).Returns(Array.Empty<object>());
        var client = new Mock<IElasticClient>();
        client.Setup(x => x.Search(It.IsAny<Func<SearchDescriptor<object>, ISearchRequest>>()))
            .Returns(page.Object);
        client.Setup(x => x.Scroll<object>(It.IsAny<Time>(), "cursor", It.IsAny<Func<ScrollDescriptor<object>, IScrollRequest>>()))
            .Returns(end.Object);
        var protocol = new ElasticProtocol(client.Object, new DataFilter(), NullLogger.Instance);
        typeof(ElasticProtocol).GetField("_readerConfiguration", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(protocol, new ElasticReaderConfig { TimestampField = path, IndexPattern = "events-*" });
        return protocol;
    }

    [Test]
    public void Scroll_SerializesEachHitOnceAndKeepsTheRecordedBody()
    {
        var item = new Document();
        using var reader = Reader("@timestamp", new Document(), item);
        var hit = reader.ReadChunk(TimeSpan.Zero).Last();
        Assert.That(hit.Timestamp, Is.EqualTo(new DateTime(2025, 6, 2, 8, 0, 0, DateTimeKind.Utc)));
        Assert.That(hit.Timestamp!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
        Assert.That(hit.MetaData, Is.Null);
        Assert.That(hit.Body, Is.InstanceOf<JsonObject>());
        var body = (JsonObject)hit.Body!;
        Assert.That(body["@timestamp"]!.GetValue<string>(), Is.EqualTo("2025-06-02T10:00:00+02:00"));
        Assert.That(body["Payload"]![1]!.GetValue<string>(), Is.EqualTo("Ω"));
        Assert.That(item.Visits, Is.EqualTo(1));
    }

    [Test]
    public void Scroll_KeepsNestedPathsAndIndependentJsonObjects()
    {
        var item = new { values = new[] { new { sent = "2025-02-03T01:02:03Z" } } };
        using var reader = Reader("$.values[0].sent", item, item);
        var hits = reader.ReadChunk(TimeSpan.Zero).ToArray();
        var first = (JsonObject)hits[0].Body!;
        first["values"] = null;
        Assert.That(hits[1].Timestamp, Is.EqualTo(new DateTime(2025, 2, 3, 1, 2, 3, DateTimeKind.Utc)));
        Assert.That(JsonNode.DeepEquals((JsonNode?)hits[1].Body, JsonSerializer.SerializeToNode(item)), Is.True);
    }

    [TestCase("{\"x\":[],\"y\":{},\"n\":null,\"v\":[1,{\"amount\":0.42},false]}")]
    [TestCase("[1,-2,18446744073709551615,\"שלום\",0.0000000000000000000000000001]")]
    public void NormalizeDocument_PreservesValuesAndObjectOrder(string json)
    {
        using var input = JsonDocument.Parse(json);
        var normalized = ElasticProtocol.NormalizeDocument(input.RootElement);
        var actual = JsonSerializer.SerializeToElement(normalized);
        Assert.That(JsonElement.DeepEquals(input.RootElement, actual), Is.True);
        if (actual.ValueKind == JsonValueKind.Object)
            Assert.That(actual.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "x", "y", "n", "v" }));
    }

    [Test]
    public void NormalizeDocument_DuplicatePropertyStillFails()
    {
        using var input = JsonDocument.Parse("""{"id":1,"id":2}""");
        Assert.Throws<ArgumentException>(() => ElasticProtocol.NormalizeDocument(input.RootElement));
    }
}
