using QaaS.Framework.SDK.Session;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using QaaS.Framework.SDK.Session.SessionDataObjects;

namespace QaaS.Framework.SDK.Tests.Session;

[TestFixture]
public class PacketMetadataTests
{
    [Test]
    public void SessionData_RoundTripsFrameBytesAndPacketMetadata()
    {
        var original = new MetaData
        {
            Packet = new Packet
            {
                SequenceIndex = 4,
                CapturedLength = 12,
                OriginalLength = 16,
                TimestampUtc = DateTime.UnixEpoch,
                LinkType = "Ethernet",
                ProtocolMetadata = new Dictionary<string, string>
                {
                    { "timestamp_nanoseconds", "123456789" },
                },
            },
        };

        var bytes = new byte[12];
        var session = new SessionData
        {
            Name = "capture",
            Outputs =
            [
                new()
                {
                    Name = "rx",
                    Data =
                    [
                        new()
                        {
                            Body = bytes,
                            MetaData = original,
                            Timestamp = DateTime.UnixEpoch.AddSeconds(1),
                        },
                    ],
                },
            ],
        };
        var serialized = SessionDataSerialization.SerializeSessionData(session);
        var frame = SessionDataSerialization
            .DeserializeSessionData(serialized)
            .Outputs!.Single()
            .Data.Single();
        Assert.That(frame.Body, Is.EqualTo(bytes));
        Assert.That(frame.Timestamp, Is.EqualTo(DateTime.UnixEpoch.AddSeconds(1)));
        var metadata = frame.MetaData!;
        Assert.That(
            metadata.Packet?.ProtocolMetadata?["timestamp_nanoseconds"],
            Is.EqualTo("123456789")
        );
        Assert.That(metadata.Packet!.SequenceIndex, Is.EqualTo(4));
        Assert.That(metadata.Packet.CapturedLength, Is.EqualTo(12));
        Assert.That(metadata.Packet.OriginalLength, Is.EqualTo(16));
        Assert.That(metadata.Packet.TimestampUtc, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(metadata.Packet.LinkType, Is.EqualTo("Ethernet"));
    }
}
