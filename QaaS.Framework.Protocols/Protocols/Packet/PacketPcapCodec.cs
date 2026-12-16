using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using PacketMetadata = QaaS.Framework.SDK.Session.MetaDataObjects.Packet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Compatibility adapter between packet protocols and the shared capture codec.</summary>
internal static class PacketPcapCodec
{
    public static byte[] Write(IReadOnlyList<Data<object>> data) => PcapCaptureWriter.Write(data);

    public static IEnumerable<DetailedData<object>> Read(Stream stream) =>
        PcapCaptureReader.Read(stream).Select((packet, index) => new DetailedData<object>
        {
            Body = packet.Data,
            Timestamp = packet.TimestampUtc,
            MetaData = new MetaData
            {
                Packet = new PacketMetadata
                {
                    SequenceIndex = index,
                    TimestampUtc = packet.TimestampUtc,
                    CapturedLength = packet.CapturedLength,
                    OriginalLength = packet.OriginalLength,
                    LinkType = packet.LinkType,
                    ProtocolMetadata = packet.ProtocolMetadata.ToDictionary()
                }
            }
        });
}
