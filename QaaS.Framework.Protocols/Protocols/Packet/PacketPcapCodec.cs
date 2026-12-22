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
    private const uint Section = 0x0a0d0d0a;

    internal static byte[] Write(IReadOnlyList<Data<object>> data)
    {
        using var stream = new MemoryStream();
        Write(stream, data);
        return stream.ToArray();
    }

    internal static void Write(Stream stream, IReadOnlyList<Data<object>> data, List<TimeSpan>? replayOffsets = null)
    {
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        var nano = data.Any(item => item.MetaData?.Packet?.ProtocolMetadata?.ContainsKey("timestamp_nanoseconds") == true);
        writer.Write(nano ? Nanoseconds : Microseconds);
        writer.Write((ushort)2);
        writer.Write((ushort)4);
        writer.Write(0L);
        writer.Write(Math.Max(65535, data.Max(item => (item.Body as byte[])?.Length ?? 0)));
        writer.Write(1u);
        long? firstTimestamp = null;
        long latestTimestamp = 0;
        var fallbackTimestamp = data.Select(item => item.MetaData?.Packet?.TimestampUtc)
            .FirstOrDefault(timestamp => timestamp.HasValue) ?? DateTime.UtcNow;
        foreach (var item in data)
        {
            if (item.Body is not byte[] { Length: > 0 } body)
                throw new ArgumentException("Packet replay requires nonempty frame bytes.");
            var packet = item.MetaData?.Packet;
            if ((packet?.CapturedLength is { } captured && captured != body.Length) ||
                (packet?.OriginalLength is { } original && original != body.Length))
                throw new InvalidDataException("Packet replay requires a complete frame with matching captured and original lengths.");
            if (packet?.LinkType is not (null or "Ethernet" or "1"))
                throw new InvalidDataException($"Cannot replay {packet.LinkType} as Ethernet.");
            var utc = (packet?.TimestampUtc ?? fallbackTimestamp).ToUniversalTime();
            fallbackTimestamp = utc;
            var ns = (uint)((utc.Ticks % TimeSpan.TicksPerSecond) * 100);
            if (packet?.ProtocolMetadata?.TryGetValue("timestamp_nanoseconds", out var exact) == true &&
                (!uint.TryParse(exact, NumberStyles.None, CultureInfo.InvariantCulture, out ns) || ns >= 1_000_000_000))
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

    /// <summary>Enumerates a seekable PCAP or PCAPNG stream in file order, leaving it open.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public static IEnumerable<DetailedData<object>> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek) throw new ArgumentException("The capture stream must be seekable.", nameof(stream));
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        Require(reader, 4);
        var magic = reader.ReadUInt32();
        if (magic == Section)
        {
            stream.Position -= 4;
            foreach (var item in ReadPcapNg(reader)) yield return item;
            yield break;
        }

        var little = magic is Microseconds or Nanoseconds;
        if (!little) magic = BinaryPrimitives.ReverseEndianness(magic);
        if (magic is not (Microseconds or Nanoseconds)) throw new InvalidDataException("Unknown PCAP magic.");
        Require(reader, 20);
        if (U16(reader, little) != 2 || U16(reader, little) != 4)
            throw new InvalidDataException("Unsupported PCAP version.");
        stream.Position += 8;
        var snapLen = U32(reader, little);
        var link = (ushort)(U32(reader, little) & 0xffff);
        var nano = magic == Nanoseconds;
        long index = 0;
        while (stream.Position < stream.Length)
        {
            Require(reader, 16);
            var seconds = U32(reader, little);
            var fraction = U32(reader, little);
            var captured = U32(reader, little);
            var original = U32(reader, little);
            if (fraction >= (nano ? 1_000_000_000 : 1_000_000) || captured > snapLen)
                throw new InvalidDataException($"Invalid PCAP record {index}.");
            yield return Frame(reader, index++, link, captured, original, seconds, nano ? fraction : fraction * 1000,
                nano ? "pcap-nanosecond" : "pcap");
        }
    }

    private static DetailedData<object> Frame(BinaryReader reader, long index, ushort link, uint captured,
        uint original, long? seconds, uint ns, string format)
    {
        if (original > int.MaxValue || captured > original)
            throw new InvalidDataException($"Invalid lengths in packet {index}.");
        Require(reader, captured);
        var body = reader.ReadBytes((int)captured);
        var fields = new Dictionary<string, string>
        {
            ["format"] = format,
            ["link_type_code"] = link.ToString(CultureInfo.InvariantCulture)
        };
        if (ns % 1000 != 0 || format == "pcap-nanosecond")
            fields["timestamp_nanoseconds"] = ns.ToString(CultureInfo.InvariantCulture);
        PacketHeaders.Decode(link, body, fields);
        DateTime? timestamp = seconds.HasValue
            ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).UtcDateTime.AddTicks(ns / 100)
            : null;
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
                        _ => link.ToString(CultureInfo.InvariantCulture)
                    }
                }
            }
        };
    }

    private static void Require(BinaryReader reader, long size)
    {
        if (size > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException($"Truncated capture at byte {reader.BaseStream.Position}.");
    }

    private static ushort U16(BinaryReader reader, bool little) =>
        little ? reader.ReadUInt16() : BinaryPrimitives.ReverseEndianness(reader.ReadUInt16());

    private static uint U32(BinaryReader reader, bool little) =>
        little ? reader.ReadUInt32() : BinaryPrimitives.ReverseEndianness(reader.ReadUInt32());

    private static IEnumerable<DetailedData<object>> ReadPcapNg(BinaryReader reader)
    {
        var stream = reader.BaseStream;
        var interfaces = new List<(ushort Link, uint Snap, decimal Units, long Offset)>();
        bool little = true;
        long index = 0;
        while (stream.Position < stream.Length)
        {
            Require(reader, 12);
            var start = stream.Position;
            var type = U32(reader, little);
            if (type == Section)
            {
                stream.Position += 4;
                little = reader.ReadUInt32() switch
                {
                    0x1a2b3c4d => true,
                    0x4d3c2b1a => false,
                    _ => throw new InvalidDataException("Invalid PCAPNG byte order.")
                };
                stream.Position = start + 4;
                interfaces.Clear();
            }
            var length = U32(reader, little);
            if (length < 12 || length % 4 != 0 || length > stream.Length - start)
                throw new InvalidDataException($"Invalid block length at byte {start}.");
            var end = start + length - 4;
            stream.Position = end;
            if (U32(reader, little) != length)
                throw new InvalidDataException($"Mismatched PCAPNG length at byte {start}.");
            stream.Position = start + 8;

            if (type == Section && length < 28) throw new InvalidDataException("Short PCAPNG section header.");
            if (type == 1)
            {
                if (length < 20) throw new InvalidDataException("Short PCAPNG interface.");
                var link = U16(reader, little);
                stream.Position += 2;
                var snap = U32(reader, little);
                decimal units = 1_000_000;
                long offset = 0;
                while (stream.Position < end)
                {
                    var code = U16(reader, little);
                    var size = U16(reader, little);
                    var next = stream.Position + ((size + 3) & ~3);
                    if (next > end) throw new InvalidDataException("Invalid PCAPNG interface option.");
                    if (code == 0) break;
                    if (code == 9 && size == 1)
                    {
                        var resolution = reader.ReadByte();
                        units = 1;
                        for (var i = 0; i < (resolution & 127) && units < 1e28m; i++)
                            units *= resolution < 128 ? 10 : 2;
                    }
                    if (code == 14 && size == 8)
                        offset = little ? reader.ReadInt64() : BinaryPrimitives.ReverseEndianness(reader.ReadInt64());
                    stream.Position = next;
                }
                interfaces.Add((link, snap, units, offset));
            }
            else if (type is 2 or 3 or 6)
            {
                var simple = type == 3;
                if (length < (simple ? 16 : 32)) throw new InvalidDataException("Short PCAPNG packet.");
                var id = simple ? 0u : type == 2 ? U16(reader, little) : U32(reader, little);
                if (type == 2) stream.Position += 2;
                if (id >= interfaces.Count) throw new InvalidDataException("Missing PCAPNG interface.");
                var (link, snap, units, offset) = interfaces[(int)id];
                var ticks = simple ? 0UL : ((ulong)U32(reader, little) << 32) | U32(reader, little);
                var captured = simple ? 0u : U32(reader, little);
                var original = U32(reader, little);
                if (simple) captured = snap == 0 ? original : Math.Min(original, snap);
                if (captured > end - stream.Position || (snap != 0 && captured > snap))
                    throw new InvalidDataException("Invalid PCAPNG captured length.");
                var seconds = decimal.Truncate(ticks / units);
                var ns = (uint)((ticks % units) * 1_000_000_000m / units);
                yield return Frame(reader, index++, link, captured, original,
                    simple ? null : checked((long)seconds + offset), ns, "pcapng");
            }
            stream.Position = end + 4;
        }
    }
}
