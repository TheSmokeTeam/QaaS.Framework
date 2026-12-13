using System.Buffers.Binary;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using PacketMetadata = QaaS.Framework.SDK.Session.MetaDataObjects.Packet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Reads and writes classic pcap streams used by the packet protocols.</summary>
internal static class PacketPcapCodec
{
    private const uint LittleEndianMicrosecondMagic = 0xa1b2c3d4;
    private const uint BigEndianMicrosecondMagic = 0xd4c3b2a1;
    private const uint LittleEndianNanosecondMagic = 0xa1b23c4d;
    private const uint BigEndianNanosecondMagic = 0x4d3cb2a1;

    /// <summary>Serializes packet data and metadata into a little-endian microsecond pcap stream.</summary>
    public static byte[] Write(IReadOnlyList<Data<object>> data)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(LittleEndianMicrosecondMagic);
        writer.Write((ushort)2);
        writer.Write((ushort)4);
        writer.Write(0);
        writer.Write(0u);
        writer.Write(65535u);
        writer.Write(1u);

        foreach (var item in data)
        {
            if (item.Body is not byte[] body)
                throw new ArgumentException("Packet publisher data must contain byte[] bodies.");

            var timestamp = item.MetaData?.Packet?.TimestampUtc ?? DateTime.UtcNow;
            var utc = timestamp.Kind == DateTimeKind.Utc ? timestamp : timestamp.ToUniversalTime();
            var unixSeconds = new DateTimeOffset(utc).ToUnixTimeSeconds();
            var microseconds = (utc.Ticks % TimeSpan.TicksPerSecond) / 10;
            var originalLength = item.MetaData?.Packet?.OriginalLength ?? body.Length;

            writer.Write((uint)Math.Max(0, unixSeconds));
            writer.Write((uint)microseconds);
            writer.Write((uint)body.Length);
            writer.Write((uint)Math.Max(body.Length, originalLength));
            writer.Write(body);
        }

        return stream.ToArray();
    }

    /// <summary>Reads packet data and metadata from a classic pcap stream.</summary>
    public static IEnumerable<DetailedData<object>> Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        var magic = reader.ReadUInt32();
        var (littleEndian, nano) = magic switch
        {
            LittleEndianMicrosecondMagic => (true, false),
            BigEndianMicrosecondMagic => (false, false),
            LittleEndianNanosecondMagic => (true, true),
            BigEndianNanosecondMagic => (false, true),
            _ => throw new InvalidDataException("The remote capture is not a classic pcap file.")
        };

        var majorVersion = ReadUInt16(reader, littleEndian);
        var minorVersion = ReadUInt16(reader, littleEndian);
        if (majorVersion != 2 || minorVersion != 4)
            throw new InvalidDataException($"Unsupported pcap version {majorVersion}.{minorVersion}.");

        ReadUInt32(reader, littleEndian); // timezone offset
        ReadUInt32(reader, littleEndian); // timestamp accuracy
        ReadUInt32(reader, littleEndian); // snapshot length
        var linkType = ReadUInt32(reader, littleEndian);
        var sequence = 0L;
        var maxFraction = nano ? 1_000_000_000u : 1_000_000u;

        while (stream.Position < stream.Length)
        {
            if (stream.Length - stream.Position < 16)
                throw new InvalidDataException("The remote capture contains a truncated packet header.");

            var seconds = ReadUInt32(reader, littleEndian);
            var fraction = ReadUInt32(reader, littleEndian);
            var capturedLength = ReadUInt32(reader, littleEndian);
            var originalLength = ReadUInt32(reader, littleEndian);
            if (fraction >= maxFraction)
                throw new InvalidDataException("The remote capture contains an invalid packet timestamp.");
            if (capturedLength > int.MaxValue || originalLength > int.MaxValue ||
                capturedLength > stream.Length - stream.Position)
                throw new InvalidDataException("The remote capture contains an invalid packet length.");

            var body = ReadBytes(reader, (int)capturedLength);
            var timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.AddTicks(
                nano ? fraction / 100 : fraction * 10);

            yield return new DetailedData<object>
            {
                Body = body,
                Timestamp = timestamp,
                MetaData = new MetaData
                {
                    Packet = new PacketMetadata
                    {
                        SequenceIndex = sequence++,
                        TimestampUtc = timestamp,
                        CapturedLength = (int)capturedLength,
                        OriginalLength = (int)originalLength,
                        LinkType = linkType == 1 ? "Ethernet" : linkType.ToString()
                    }
                }
            };
        }
    }

    private static byte[] ReadBytes(BinaryReader reader, int count)
    {
        var bytes = reader.ReadBytes(count);
        if (bytes.Length != count)
            throw new InvalidDataException("The remote capture ended unexpectedly.");
        return bytes;
    }

    private static ushort ReadUInt16(BinaryReader reader, bool littleEndian)
    {
        var bytes = ReadBytes(reader, sizeof(ushort));
        return littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);
    }

    private static uint ReadUInt32(BinaryReader reader, bool littleEndian)
    {
        var bytes = ReadBytes(reader, sizeof(uint));
        return littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }
}
