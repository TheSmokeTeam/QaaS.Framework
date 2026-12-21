using QaaS.Framework.Protocols.Protocols.Packet;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class PacketPcapCodecTests
{
    private static readonly byte[] TcpFrame = Convert.FromHexString(
        "00112233445566778899AABB8100002A0800" +
        "450000280000000040060000C0000201C6336402" +
        "04D201BB0000002A000000005012000000000000");

    [TestCase(1, 2)]
    [TestCase(2, 60)]
    [TestCase(2, 1)]
    public void Replay_RejectsTruncatedOrInconsistentFrameBeforeStaging(int captured, int original)
    {
        var item = new Data<object>
        {
            Body = new byte[] { 1, 2 },
            MetaData = new QaaS.Framework.SDK.Session.MetaDataObjects.MetaData
            {
                Packet = new QaaS.Framework.SDK.Session.MetaDataObjects.Packet
                {
                    CapturedLength = captured,
                    OriginalLength = original,
                    LinkType = "Ethernet"
                }
            }
        };
        using var stream = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => PacketPcapCodec.Write(stream, [item]));
    }

    [Test]
    public void Read_DecodesVlanTcpWithoutChangingFrame()
    {
        using var stream = new MemoryStream(PacketPcapCodec.Write([new Data<object> { Body = TcpFrame }]));
        var item = PacketPcapCodec.Read(stream).Single();
        Assert.That(item.Body, Is.EqualTo(TcpFrame));
        var fields = item.MetaData!.Packet!.ProtocolMetadata!;
        Assert.That(fields, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(fields["l2.src_mac"], Is.EqualTo("66:77:88:99:aa:bb"));
            Assert.That(fields["l2.dst_mac"], Is.EqualTo("00:11:22:33:44:55"));
            Assert.That(fields["l2.ethertype"], Is.EqualTo("0x0800"));
            Assert.That(fields["l2.vlan"], Is.EqualTo("42"));
            Assert.That(fields["l3.src_ip"], Is.EqualTo("192.0.2.1"));
            Assert.That(fields["l3.dst_ip"], Is.EqualTo("198.51.100.2"));
            Assert.That(fields["l3.protocol"], Is.EqualTo("6"));
            Assert.That(fields["l4.protocol"], Is.EqualTo("TCP"));
            Assert.That(fields["l4.src_port"], Is.EqualTo("1234"));
            Assert.That(fields["l4.dst_port"], Is.EqualTo("443"));
            Assert.That(fields["l4.flags"], Is.EqualTo("0x12"));
            Assert.That(fields["l4.seq"], Is.EqualTo("42"));
        });
    }

    [Test]
    public void Read_BigEndianNanosecondsPreservesExactFractionAndLengths()
    {
        using var stream = new MemoryStream(Convert.FromHexString(
            "A1B23C4D0002000400000000000000000000FFFF00000001" +
            "00000001075BCD15000000020000003C0102"));
        var packet = PacketPcapCodec.Read(stream).Single().MetaData!.Packet!;
        Assert.That(packet.TimestampUtc, Is.EqualTo(DateTime.UnixEpoch.AddSeconds(1).AddTicks(1234567)));
        Assert.That(packet.OriginalLength, Is.EqualTo(60));
        Assert.That(packet.CapturedLength, Is.EqualTo(2));
        Assert.That(packet.ProtocolMetadata?["timestamp_nanoseconds"], Is.EqualTo("123456789"));
        Assert.That(packet.ProtocolMetadata!.ContainsKey("l4.src_port"), Is.False);
    }

    [Test]
    public void Read_Ipv6WithHopByHopExtensionDecodesUdp()
    {
        var data = Convert.FromHexString("00112233445566778899AABB86DD6000000000100040" +
            "20010DB8000000000000000000000001" + "20010DB8000000000000000000000002" +
            "110000000000000004D2003500080000");
        using var stream = new MemoryStream(PacketPcapCodec.Write([new Data<object> { Body = data }]));
        var fields = PacketPcapCodec.Read(stream).Single().MetaData!.Packet!.ProtocolMetadata!;
        Assert.That(fields["l3.src_ip"], Is.EqualTo("2001:db8::1"));
        Assert.That(fields["l4.protocol"], Is.EqualTo("UDP"));
        Assert.That(fields["l4.dst_port"], Is.EqualTo("53"));
        Assert.That(fields.ContainsKey("l4.seq"), Is.False);
    }

    [Test]
    public void Read_NonInitialIpFragmentPreservesBodyWithoutFalseTransportFields()
    {
        var frame = TcpFrame.ToArray();
        frame[25] = 1;
        using var stream = new MemoryStream(PacketPcapCodec.Write([new Data<object> { Body = frame }]));
        var item = PacketPcapCodec.Read(stream).Single();
        Assert.That(item.Body, Is.EqualTo(frame));
        Assert.That(item.MetaData!.Packet!.ProtocolMetadata!.ContainsKey("l4.src_port"), Is.False);
    }

    [Test]
    public void Read_TruncatedTrailingRecordFailsOnlyWhenEnumerated()
    {
        var bytes = PacketPcapCodec.Write([new Data<object> { Body = TcpFrame }]);
        using var stream = new MemoryStream([.. bytes, 1, 2]);
        using var items = PacketPcapCodec.Read(stream).GetEnumerator();
        Assert.That(items.MoveNext(), Is.True);
        Assert.Throws<InvalidDataException>(() => items.MoveNext());
    }

    [Test]
    public void Read_PcapngUsesInterfaceAndEnhancedPacketLength()
    {
        using var stream = new MemoryStream(Convert.FromHexString(
            "0A0D0D0A1C0000004D3C2B1A01000000FFFFFFFFFFFFFFFF1C000000" +
            "010000001400000001000000FFFF000014000000" +
            "0600000024000000000000000000000040420F00030000003C0000000102030024000000"));
        var item = PacketPcapCodec.Read(stream).Single();
        Assert.That(item.Body, Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(item.Timestamp, Is.EqualTo(DateTime.UnixEpoch.AddSeconds(1)));
        Assert.That(item.MetaData!.Packet!.OriginalLength, Is.EqualTo(60));
        Assert.That(item.MetaData.Packet.LinkType, Is.EqualTo("Ethernet"));
        Assert.That(item.MetaData.Packet.ProtocolMetadata?["format"], Is.EqualTo("pcapng"));
    }
}
