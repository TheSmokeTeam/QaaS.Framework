using System.Reflection;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;
using MessagePack;
using MessagePackDeserializer = QaaS.Framework.Serialization.Deserializers.MessagePack;
using ProtobufReader = QaaS.Framework.Serialization.Deserializers.ProtobufMessage;
using YamlReader = QaaS.Framework.Serialization.Deserializers.Yaml;

namespace QaaS.Framework.Serialization.Tests;

[TestFixture]
public class DeserializationContractTests
{
    // Earlier generators and custom messages can implement IMessage without IBufferMessage.
    private sealed class LegacyMessage : IMessage
    {
        private LegacyMessage() { }
        public StringValue Payload { get; } = new();
        public MessageDescriptor Descriptor => StringValue.Descriptor;
        public void MergeFrom(CodedInputStream input) => Payload.MergeFrom(input);
        public void WriteTo(CodedOutputStream output) => Payload.WriteTo(output);
        public int CalculateSize() => Payload.CalculateSize();
    }

    [Test]
    public void ProtobufMessage_HandlesLegacyMessagesAndUnknownFields()
    {
        var bytes = new StringValue { Value = "hello 🌍" }.ToByteArray();
        byte[] withUnknownField = [.. bytes, 0x10, 7];
        var result = new ProtobufReader().Deserialize(withUnknownField, typeof(LegacyMessage));

        Assert.That(result, Is.TypeOf<LegacyMessage>());
        var legacy = (LegacyMessage)result!;
        Assert.That(legacy.Payload.Value, Is.EqualTo("hello 🌍"));
        Assert.That(legacy.ToByteArray(), Is.EqualTo(withUnknownField));
    }

    [Test]
    public void ProtobufMessage_ReturnedBytesAreIndependentOfTheInput()
    {
        byte[] bytes = [10, 3, 1, 2, 3];
        var result = (BytesValue)new ProtobufReader().Deserialize(bytes, typeof(BytesValue))!;
        Array.Clear(bytes);

        Assert.That(result.Value.ToByteArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
    }

    [Test]
    public void ProtobufMessage_IncompleteLengthDelimitedField_StillFails()
    {
        var reader = new ProtobufReader();

        Assert.Throws<InvalidProtocolBufferException>(() =>
            reader.Deserialize([10, 4, 1, 2, 3], typeof(StringValue)));
    }

    [Test]
    public void MessagePack_CanUseDifferentTypesOnOneReaderConcurrently()
    {
        var reader = new MessagePackDeserializer();
        byte[] number = MessagePackSerializer.Serialize(37);
        byte[] text = MessagePackSerializer.Serialize("message");
        var results = new object?[32];

        Parallel.For(0, results.Length, i =>
            results[i] = i % 2 == 0
                ? reader.Deserialize(number, typeof(int))
                : reader.Deserialize(text, typeof(string)));

        for (var i = 0; i < results.Length; i++)
            Assert.That(results[i], Is.EqualTo(i % 2 == 0 ? (object)37 : "message"));
        Assert.That(reader.Deserialize(text), Is.EqualTo("message"));
    }

    [Test]
    public void MessagePack_TypedFailuresRemainWrappedAndUntypedFailuresRemainDirect()
    {
        var reader = new MessagePackDeserializer();
        byte[] reservedCode = [0xc1];

        var error = Assert.Throws<TargetInvocationException>(() =>
            reader.Deserialize(reservedCode, typeof(int)));

        Assert.That(error!.InnerException, Is.TypeOf<MessagePackSerializationException>());
        Assert.Throws<MessagePackSerializationException>(() => reader.Deserialize(reservedCode));
        Assert.That(reader.Deserialize([1], typeof(int)), Is.EqualTo(1));
    }

    [Test]
    public void MessagePack_InvalidTargetTypesStillFailBeforeReadingBytes()
    {
        var reader = new MessagePackDeserializer();

        Assert.Throws<InvalidOperationException>(() => reader.Deserialize([1], typeof(List<>)));
        Assert.Throws<ArgumentException>(() => reader.Deserialize([1], typeof(Span<byte>)));
        Assert.That(reader.Deserialize([1], typeof(int?)), Is.EqualTo(1));
        Assert.That(reader.Deserialize([0xc0], typeof(int?)), Is.Null);
    }

    [Test]
    public void Yaml_PreservesEncodingDetectionForShortScalars()
    {
        const string text = "שלום 🌏";
        Encoding[] encodings = [new UTF8Encoding(false), Encoding.UTF8, Encoding.Unicode,
            Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true)];
        var reader = new YamlReader();

        foreach (var encoding in encodings)
        {
            byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
            Assert.That(reader.Deserialize(bytes, typeof(string)), Is.EqualTo(text), encoding.WebName);
            Assert.That(reader.Deserialize(bytes), Is.EqualTo(text), encoding.WebName);
        }
    }

    [TestCase(128)]
    [TestCase(1024)]
    [TestCase(1025)]
    public void Yaml_HandlesShortAndLongInputsWithAnIncompleteUtf8Suffix(int length)
    {
        var reader = new YamlReader();
        var value = new string('x', length - 2);
        byte[] bytes = [.. Encoding.UTF8.GetBytes(value), 0xe2, 0x82];

        Assert.That(reader.Deserialize(bytes, typeof(string)), Is.EqualTo(value + "\uFFFD"));
    }
}
