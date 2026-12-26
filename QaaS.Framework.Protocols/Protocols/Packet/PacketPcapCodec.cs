using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using PacketMetadata = QaaS.Framework.SDK.Session.MetaDataObjects.Packet;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Reads capture files as raw frames with QaaS packet metadata.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public static class PacketPcapCodec
{
    private const uint Microseconds = 0xa1b2c3d4;
    private const uint Nanoseconds = 0xa1b23c4d;
    private const int MaximumStreamingFrameSize = 16 * 1024 * 1024;

    /// <summary>Writes a little-endian Ethernet file and optionally estimates replay time from the first timestamp.</summary>
    /// <remarks>Untimed frames inherit the preceding time or the first known time. Without any timestamps the burst uses one UTC instant.
    /// Offsets never decrease, even when the recorded timestamps do.</remarks>
    internal static void Write(
        Stream stream,
        IReadOnlyList<Data<object>> data,
        List<TimeSpan>? replayOffsets = null
    )
    {
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        var nano = data.Any(item =>
            item.MetaData?.Packet?.ProtocolMetadata?.ContainsKey("timestamp_nanoseconds") == true
        );
        writer.Write(nano ? Nanoseconds : Microseconds);
        writer.Write((ushort)2);
        writer.Write((ushort)4);
        writer.Write(0L);
        writer.Write(Math.Max(65535, data.Max(item => (item.Body as byte[])?.Length ?? 0)));
        writer.Write(1u);
        long? firstTimestamp = null;
        long latestTimestamp = 0;
        var fallbackTimestamp = data.Select(item => item.MetaData?.Packet?.TimestampUtc)
            .FirstOrDefault(timestamp => timestamp.HasValue)
            ?? DateTime.UtcNow;
        foreach (var item in data)
        {
            if (item.Body is not byte[] { Length: > 0 } body)
                throw new ArgumentException("Packet replay requires nonempty frame bytes.");
            var packet = item.MetaData?.Packet;
            if (
                (packet?.CapturedLength is { } captured && captured != body.Length)
                || (packet?.OriginalLength is { } original && original != body.Length)
            )
                throw new InvalidDataException(
                    "Packet replay requires a complete frame with matching captured and original lengths."
                );
            if (packet?.LinkType is not (null or "Ethernet" or "1"))
                throw new InvalidDataException($"Cannot replay {packet.LinkType} as Ethernet.");
            var utc = (packet?.TimestampUtc ?? fallbackTimestamp).ToUniversalTime();
            fallbackTimestamp = utc;
            var ns = (uint)((utc.Ticks % TimeSpan.TicksPerSecond) * 100);
            if (
                packet?.ProtocolMetadata?.TryGetValue("timestamp_nanoseconds", out var exact)
                    == true
                && (
                    !uint.TryParse(exact, NumberStyles.None, CultureInfo.InvariantCulture, out ns)
                    || ns >= 1_000_000_000
                )
            )
                throw new InvalidDataException("Invalid packet timestamp fraction.");
            var seconds = checked((uint)new DateTimeOffset(utc).ToUnixTimeSeconds());
            var fraction = nano ? ns : ns / 1000;
            writer.Write(seconds);
            writer.Write(fraction);
            if (replayOffsets != null)
            {
                var timestamp = seconds * 1_000_000_000L + (nano ? fraction : fraction * 1000);
                firstTimestamp ??= timestamp;
                latestTimestamp = Math.Max(latestTimestamp, timestamp);
                var elapsed = latestTimestamp - firstTimestamp.Value;
                replayOffsets.Add(TimeSpan.FromTicks((elapsed + 99) / 100));
            }
            writer.Write(body.Length);
            writer.Write(body.Length);
            writer.Write(body);
        }
    }

    /// <summary>Enumerates classic PCAP records in capture order without seeking or closing the stream.</summary>
    /// <param name="stream">A readable stream positioned at the global header.</param>
    /// <remarks>Reads one record per iteration. A short snapshot is valid. An incomplete record is an error.
    /// Non-seekable streams are limited to 16 MiB per captured frame.</remarks>
    /// <exception cref="InvalidDataException">The capture is malformed or uses an unsupported format.</exception>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public static IEnumerable<DetailedData<object>> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = ReadHeader(stream);
        long index = 0;
        while (ReadFrame(stream, header, index++) is { } frame)
            yield return frame;
    }

    internal readonly record struct Header(
        bool LittleEndian,
        bool Nano,
        uint SnapshotLength,
        ushort LinkType
    );

    /// <summary>Validates the global header without consuming the first record. Used for dumpcap startup.</summary>
    internal static Header ReadHeader(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[24];
        if (stream.ReadAtLeast(bytes, bytes.Length, false) != bytes.Length)
            throw new InvalidDataException("Truncated PCAP header.");
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var little = magic is Microseconds or Nanoseconds;
        if (!little)
            magic = BinaryPrimitives.ReverseEndianness(magic);
        if (magic is not (Microseconds or Nanoseconds))
            throw new InvalidDataException("Expected a classic PCAP header.");
        if (ReadUInt16(bytes[4..], little) != 2 || ReadUInt16(bytes[6..], little) != 4)
            throw new InvalidDataException("Unsupported PCAP version.");
        var snapshotLength = ReadUInt32(bytes[16..], little);
        if (snapshotLength == 0)
            throw new InvalidDataException("Invalid PCAP snapshot length.");
        return new Header(
            little,
            magic == Nanoseconds,
            snapshotLength,
            (ushort)(ReadUInt32(bytes[20..], little) & 0xffff)
        );
    }

    /// <summary>Reads exactly one record. Only EOF at a record boundary ends the capture normally.</summary>
    internal static DetailedData<object>? ReadFrame(Stream stream, Header header, long index)
    {
        Span<byte> bytes = stackalloc byte[16];
        var length = stream.ReadAtLeast(bytes, bytes.Length, false);
        if (length == 0)
            return null;
        if (length != bytes.Length)
            throw new InvalidDataException($"Truncated PCAP record header {index}.");
        var seconds = ReadUInt32(bytes, header.LittleEndian);
        var fraction = ReadUInt32(bytes[4..], header.LittleEndian);
        var captured = ReadUInt32(bytes[8..], header.LittleEndian);
        var original = ReadUInt32(bytes[12..], header.LittleEndian);
        if (
            fraction >= (header.Nano ? 1_000_000_000 : 1_000_000)
            || captured > header.SnapshotLength
            || original > int.MaxValue
            || captured > original
            || captured
                > (stream.CanSeek ? stream.Length - stream.Position : MaximumStreamingFrameSize)
        )
            throw new InvalidDataException($"Invalid timestamp or length in PCAP record {index}.");

        var body = new byte[(int)captured];
        if (stream.ReadAtLeast(body, body.Length, false) != body.Length)
            throw new InvalidDataException($"Truncated PCAP record body {index}.");
        var link = header.LinkType;
        var ns = header.Nano ? fraction : fraction * 1000;
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.AddTicks(ns / 100);
        var fields = new Dictionary<string, string>
        {
            ["format"] = header.Nano ? "pcap-nanosecond" : "pcap",
            ["link_type_code"] = link.ToString(CultureInfo.InvariantCulture),
        };
        if (header.Nano)
            fields["timestamp_nanoseconds"] = ns.ToString(CultureInfo.InvariantCulture);
        PacketHeaders.Decode(link, body, fields);
        return new DetailedData<object>
        {
            Body = body,
            Timestamp = timestamp,
            MetaData = new MetaData
            {
                Packet = new PacketMetadata
                {
                    SequenceIndex = index,
                    TimestampUtc = timestamp,
                    CapturedLength = body.Length,
                    OriginalLength = (int)original,
                    ProtocolMetadata = fields,
                    LinkType = link switch
                    {
                        1 => "Ethernet",
                        101 => "Raw IP",
                        113 => "Linux cooked capture",
                        228 => "Raw IPv4",
                        229 => "Raw IPv6",
                        276 => "Linux cooked capture v2",
                        _ => link.ToString(CultureInfo.InvariantCulture),
                    },
                },
            },
        };
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, bool little) =>
        little
            ? BinaryPrimitives.ReadUInt16LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, bool little) =>
        little
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt32BigEndian(bytes);
}
