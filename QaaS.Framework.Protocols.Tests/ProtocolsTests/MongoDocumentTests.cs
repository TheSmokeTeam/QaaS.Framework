using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.MongoDb;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class MongoDocumentTests
{
    private sealed record NamedRow([property: JsonPropertyName("user")] string Name, int Age);

    [JsonConverter(typeof(RawWriter))]
    private sealed record RawDocument(string Content, bool InvalidEncoding = false);

    private sealed class SinglePass
    {
        private readonly RawDocument _value = new("""{"$numberLong":"44"}""");
        internal int Reads;

        public object Value =>
            ++Reads == 1 ? _value : throw new InvalidOperationException("Repeated serialization");
    }

    private sealed class RawWriter : JsonConverter<RawDocument>
    {
        public override RawDocument Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, RawDocument value, JsonSerializerOptions options)
        {
            if (value.InvalidEncoding)
            {
                writer.WriteRawValue([123, 125, 255], skipInputValidation: true);
                return;
            }
            writer.WriteRawValue(value.Content, skipInputValidation: true);
        }
    }

    private static MongoDbProtocol Protocol(List<BsonDocument> documents)
    {
        var collection = new Mock<IMongoCollection<BsonDocument>>();
        collection.Setup(c => c.InsertMany(It.IsAny<IEnumerable<BsonDocument>>(), null, default))
            .Callback<IEnumerable<BsonDocument>, InsertManyOptions?, CancellationToken>(
                (rows, _, _) => documents.AddRange(rows)
            );
        return new MongoDbProtocol(new MongoDbCollectionSenderConfig(), NullLogger.Instance, collection.Object);
    }

    private static void Check(IEnumerable<object> bodies)
    {
        var sent = bodies.Select(body => new Data<object> { Body = body }).ToArray();
        var expected = sent.Select(d => BsonDocument.Parse(JsonSerializer.Serialize(d.Body)).ToBson()).ToArray();
        var documents = new List<BsonDocument>();
        using var protocol = Protocol(documents);
        var result = protocol.SendChunk(sent).ToArray();
        Assert.That(result, Has.Length.EqualTo(sent.Length));
        Assert.That(documents, Has.Count.EqualTo(sent.Length));
        for (var i = 0; i < sent.Length; i++)
        {
            Assert.That(documents[i].ToBson(), Is.EqualTo(expected[i]), $"BSON bytes at index {i}");
            Assert.That(result[i].Body, Is.SameAs(sent[i].Body));
            Assert.That(result[i].Timestamp, Is.Not.Null.And.EqualTo(result[0].Timestamp));
        }
    }

    [TestCase("\u061C-", "+", -1L)]
    [TestCase("\u061C-", "+", -2147483649L)]
    [TestCase("-", "1", 1L)]
    public void SendChunk_NonstandardSigns_PreserveDriverFailure(
        string negativeSign,
        string positiveSign,
        long number
    )
    {
        var previous = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = negativeSign;
        culture.NumberFormat.PositiveSign = positiveSign;
        try
        {
            CultureInfo.CurrentCulture = culture;
            var body = new { number };
            var expected = Assert.Throws<FormatException>(() =>
                BsonDocument.Parse(JsonSerializer.Serialize(body))
            );
            var docs = new List<BsonDocument>();
            using var protocol = Protocol(docs);
            var actual = Assert.Throws<FormatException>(() =>
                protocol.SendChunk([new Data<object> { Body = body }]).ToArray()
            );
            Assert.That(actual!.Message, Is.EqualTo(expected!.Message));
            Assert.That(docs, Is.Empty);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public void SendChunk_PreservesBsonTypesOrderAndAcknowledgements()
    {
        Check([
            new JsonObject(),
            new { id = 1L, enabled = true, value = (object?)null, empty = "", version = "001" },
            new NamedRow("a\r\nb\0<>", 17),
            new JsonObject { ["a.b"] = "אב ♥🙂", ["s"] = "\ud800", [""] = false },
            new { letter = 'a', time = DateTime.UnixEpoch, number = 12.50m, data = new byte[] { 1, 2 } },
            JsonNode.Parse("""{"x":-0,"y":2147483647,"z":-2147483648}""")!,
            JsonNode.Parse("""{"a":1e2,"b":0.0,"c":-0.50}""")!,
            JsonNode.Parse("""{"x":-2147483649,"y":2147483648,"m":9223372036854775807,"n":-9223372036854775808}""")!,
            JsonNode.Parse("""{"bucket":{"$oid":"000000000000000000000001"},"n":{"$numberLong":"1"}}""")!,
            JsonNode.Parse("""{"x":[true,false,null,1,2,3,"hi",[],{}],"y":{"nested":{"when":{"$date":"2025-06-10T00:00:00Z"}}}}""")!,
            new { key = new string('z', 100_000) },
        ]);
    }

    [Test]
    public void SendChunk_DifferentIntegralValuesHaveSameNumericWidthsAsDocumentParse()
    {
        var rng = new Random(780);
        Check(Enumerable.Range(0, 64).Select(i => new
        {
            label = $"sample-{i}",
            small = (long)rng.Next(int.MinValue, int.MaxValue),
            large = rng.NextInt64(long.MinValue, long.MaxValue),
            maybe = i % 4 == 0 ? null : "ok",
            flag = i % 2 == 1
        }));
    }

    [Test]
    public void SendChunk_NestedArraysAndDecimalForms_PreserveExactBsonBytes()
    {
        var random = new Random(118);
        var cases = new List<object>
        {
            JsonSerializer.Deserialize<JsonElement>(
                """{"numbers":[-0,0.0,-0.0,1E3,0.901,1e-320,1.7976931348623157e308],"labels":["$date","a\\b","中文"]}"""),
            JsonSerializer.Deserialize<JsonElement>(
                """{"id":123,"data":[{"$numberDecimal":"1.00"},{"$date":{"$numberLong":"1836"}},{"$numberInt":"42"}]}"""),
            new { readings = new[] { double.Epsilon, Math.PI, double.MaxValue, -double.MaxValue } },
            new { credit = decimal.MaxValue / 100, debit = decimal.MinValue / 100 },
            new { name = new string('a', 4000), groups = new[] { new { items = new[] { 1, 2, 3 } } } },
        };
        for (var i = 0; i < 256; i++)
        {
            cases.Add(new
            {
                price = (decimal)(random.NextDouble() * 1e6),
                readings = Enumerable.Range(0, 4)
                    .Select(_ => (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-307, 307))).ToArray()
            });
        }
        Check(cases);
    }

    [TestCase("null")]
    [TestCase("[]")]
    [TestCase("1")]
    [TestCase("""{"a":{"$oid":"not an id"}}""")]
    [TestCase("""{"a":9223372036854775808}""")]
    [TestCase("""{"k":1,"k":2}""")]
    public void SendChunk_RejectsInvalidDocumentsWithTheDriverException(string raw)
    {
        var body = JsonSerializer.Deserialize<JsonElement>(raw);
        var expected = Assert.Catch(() => BsonDocument.Parse(JsonSerializer.Serialize((object)body)));
        var docs = new List<BsonDocument>();
        using var protocol = Protocol(docs);
        var actual = Assert.Catch(() => protocol.SendChunk([new Data<object> { Body = body }]).ToArray());
        Assert.That(actual, Is.TypeOf(expected!.GetType()));
        Assert.That(docs, Is.Empty);
    }

    [Test]
    public void SendChunk_RawConverterOutput_PreservesTheDriverJsonDialect()
    {
        Check([
            new RawDocument("""{"value":NaN,"n":-Infinity}"""),
            new { child = new RawDocument("""{"date":ISODate("2025-06-10T00:00:00Z")}""") },
            new RawDocument("""{name:'value',}"""),
            new RawDocument("{\"array\":" + new string('[', 65) + "1" + new string(']', 65) + "}"),
        ]);
    }

    [TestCase("""{"a":1}{"b":2}""")]
    [TestCase("""{"a":1}suffix""")]
    [TestCase("""{"value":001}""")]
    public void SendChunk_RawConverterOutput_RejectsMalformedInputLikeTheDriver(string content)
    {
        var body = new RawDocument(content);
        var expected = Assert.Catch(() => BsonDocument.Parse(JsonSerializer.Serialize((object)body)));
        var docs = new List<BsonDocument>();
        using var protocol = Protocol(docs);
        var actual = Assert.Catch(() => protocol.SendChunk([new Data<object> { Body = body }]).ToArray());
        Assert.That(actual, Is.TypeOf(expected!.GetType()));
        Assert.That(actual!.Message, Is.EqualTo(expected.Message));
        Assert.That(docs, Is.Empty);
    }

    [TestCase("""{"v":"\uD800"}""")]
    [TestCase("""{"\uDC00":"low"}""")]
    public void SendChunk_RawConverterUnpairedSurrogate_PreservesTheDriverValue(string content)
    {
        var body = new RawDocument(content);
        var expected = BsonDocument.Parse(JsonSerializer.Serialize((object)body));
        var docs = new List<BsonDocument>();
        using var protocol = Protocol(docs);
        var result = protocol.SendChunk([new Data<object> { Body = body }]).Single();
        Assert.That(result.Body, Is.SameAs(body));
        Assert.That(docs.Single(), Is.EqualTo(expected));
    }

    [Test]
    public void SendChunk_RawInvalidUtf8_RemainsASerializationError()
    {
        var body = new RawDocument("", InvalidEncoding: true);
        var expected = Assert.Throws<InvalidOperationException>(() => JsonSerializer.Serialize((object)body));
        var docs = new List<BsonDocument>();
        using var protocol = Protocol(docs);
        var actual = Assert.Throws<InvalidOperationException>(() =>
            protocol.SendChunk([new Data<object> { Body = body }]).ToArray());
        Assert.That(actual!.Message, Is.EqualTo(expected!.Message));
        Assert.That(docs, Is.Empty);
    }

    [Test]
    public void SendChunk_ExtendedJsonAfterALargeDocument_SerializesEachBodyOnce()
    {
        var bytes = new string('x', 128 * 1024);
        var middle = new SinglePass();
        var docs = new List<BsonDocument>();
        using var protocol = Protocol(docs);
        var acks = protocol.SendChunk([
            new Data<object> { Body = new { bytes } },
            new Data<object> { Body = middle },
            new Data<object> { Body = new { bytes = "short" } }
        ]).ToList();
        Assert.That(acks, Has.Count.EqualTo(3));
        Assert.That(middle.Reads, Is.EqualTo(1));
        Assert.That(docs[0]["bytes"].AsString, Is.EqualTo(bytes));
        Assert.That(docs[1]["Value"].AsInt64, Is.EqualTo(44));
        Assert.That(docs[2]["bytes"].AsString, Is.EqualTo("short"));
    }
}
