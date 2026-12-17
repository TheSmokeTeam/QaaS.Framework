using QaaS.Framework.SDK.Session.MetaDataObjects;

namespace QaaS.Framework.SDK.Tests.Session;

[TestFixture]
public class PacketMetadataTests
{
    [Test]
    public void MetaData_RetainsPacketMetadata()
    {
        var metadata = new MetaData
        {
            Packet = new Packet
            {
                SequenceIndex = 4,
                CapturedLength = 12,
                OriginalLength = 16,
                TimestampUtc = DateTime.UnixEpoch,
                LinkType = "Ethernet"
            }
        };

        Assert.That(metadata.Packet, Is.Not.Null);
        Assert.That(metadata.Packet!.SequenceIndex, Is.EqualTo(4));
        Assert.That(metadata.Packet.CapturedLength, Is.EqualTo(12));
        Assert.That(metadata.Packet.OriginalLength, Is.EqualTo(16));
        Assert.That(metadata.Packet.TimestampUtc, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(metadata.Packet.LinkType, Is.EqualTo("Ethernet"));
    }
}
