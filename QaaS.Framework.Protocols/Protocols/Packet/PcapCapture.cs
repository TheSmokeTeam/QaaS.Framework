using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>One frame read from a pcap or pcapng capture.</summary>
public sealed record CapturedPacket(
    byte[] Data,
    DateTime TimestampUtc,
    int CapturedLength,
    int OriginalLength,
    string? LinkType,
    IReadOnlyDictionary<string, string> ProtocolMetadata);

/// <summary>Reads classic pcap and pcapng captures into QaaS packet records.</summary>
public static class PcapCaptureReader
{
    private const uint LittleEndianMicrosecondMagic = 0xa1b2c3d4;
    private const uint BigEndianMicrosecondMagic = 0xd4c3b2a1;
    private const uint LittleEndianNanosecondMagic = 0xa1b23c4d;
    private const uint BigEndianNanosecondMagic = 0x4d3cb2a1;

    /// <summary>Reads a capture without materialising its individual packets.</summary>
    public static IEnumerable<CapturedPacket> Read(byte[] captureBytes)
    {
        ArgumentNullException.ThrowIfNull(captureBytes);
        return Read((ReadOnlyMemory<byte>)captureBytes);
    }

    /// <summary>Reads a capture without materialising its individual packets.</summary>
    public static IEnumerable<CapturedPacket> Read(ReadOnlyMemory<byte> captureBytes)
    {
        if (captureBytes.Length < sizeof(uint))
            throw new InvalidDataException("The capture is too short to identify its format.");

        var span = captureBytes.Span;
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(span);
        return magic is LittleEndianMicrosecondMagic or BigEndianMicrosecondMagic
            or LittleEndianNanosecondMagic or BigEndianNanosecondMagic
            ? ReadClassicPcap(captureBytes.ToArray(), magic)
            : ReadPcapng(captureBytes.ToArray());
    }

    /// <summary>Reads a capture stream and leaves the supplied stream open.</summary>
    public static IEnumerable<CapturedPacket> Read(Stream captureStream)
    {
        ArgumentNullException.ThrowIfNull(captureStream);
        using var buffer = new MemoryStream();
        captureStream.CopyTo(buffer);
        return Read(buffer.ToArray());
    }

    private static IEnumerable<CapturedPacket> ReadClassicPcap(byte[] captureBytes, uint magic)
    {
        var littleEndian = magic is LittleEndianMicrosecondMagic or LittleEndianNanosecondMagic;
        var nanosecond = magic is LittleEndianNanosecondMagic or BigEndianNanosecondMagic;
        using var stream = new MemoryStream(captureBytes, writable: false);
        using var reader = new BinaryReader(stream);

        ReadUInt32(reader, littleEndian);
        var majorVersion = ReadUInt16(reader, littleEndian);
        var minorVersion = ReadUInt16(reader, littleEndian);
        if (majorVersion != 2 || minorVersion != 4)
            throw new InvalidDataException($"Unsupported pcap version {majorVersion}.{minorVersion}.");

        ReadUInt32(reader, littleEndian);
        ReadUInt32(reader, littleEndian);
        ReadUInt32(reader, littleEndian);
        var linkTypeCode = ReadUInt32(reader, littleEndian);
        var linkType = GetLinkType(linkTypeCode);
        var protocolMetadata = new Dictionary<string, string>
        {
            ["format"] = nanosecond ? "pcap-nanosecond" : "pcap",
            ["link_type_code"] = linkTypeCode.ToString(CultureInfo.InvariantCulture)
        };
        var maxFraction = nanosecond ? 1_000_000_000u : 1_000_000u;
        var sequence = 0L;

        while (stream.Position < stream.Length)
        {
            if (stream.Length - stream.Position < 16)
                throw new InvalidDataException("The pcap packet header is truncated.");

            var seconds = ReadUInt32(reader, littleEndian);
            var fraction = ReadUInt32(reader, littleEndian);
            var capturedLength = ReadUInt32(reader, littleEndian);
            var originalLength = ReadUInt32(reader, littleEndian);
            if (fraction >= maxFraction)
                throw new InvalidDataException("The pcap packet timestamp is invalid.");

            var capturedLengthInt = GetLength(capturedLength);
            var originalLengthInt = GetLength(originalLength);
            if (capturedLengthInt > stream.Length - stream.Position)
                throw new InvalidDataException("The pcap packet body is truncated.");

            var body = ReadBytes(reader, capturedLengthInt);
            var timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.AddTicks(
                nanosecond ? fraction / 100 : fraction * 10L);
            var packetMetadata = new Dictionary<string, string>(protocolMetadata);
            PacketMetadataDecoder.Add(packetMetadata, body, linkType, linkTypeCode);
            AddCaptureMetadata(packetMetadata, capturedLengthInt, timestamp, sequence);

            yield return new CapturedPacket(
                body,
                timestamp,
                capturedLengthInt,
                originalLengthInt,
                linkType,
                packetMetadata);
            sequence++;
        }
    }

    private static IEnumerable<CapturedPacket> ReadPcapng(byte[] captureBytes)
    {
        const uint sectionHeaderBlock = 0x0a0d0d0a;
        const uint interfaceDescriptionBlock = 1;
        const uint packetBlock = 2;
        const uint simplePacketBlock = 3;
        const uint enhancedPacketBlock = 6;

        var position = 0;
        var littleEndian = true;
        var sectionStarted = false;
        var interfaces = new List<PcapNgInterface>();
        var sequence = 0L;

        while (position < captureBytes.Length)
        {
            if (captureBytes.Length - position < 12)
                throw new InvalidDataException("The pcapng block header is truncated.");

            var rawType = BinaryPrimitives.ReadUInt32LittleEndian(
                captureBytes.AsSpan(position, sizeof(uint)));
            if (rawType == sectionHeaderBlock)
            {
                littleEndian = GetPcapNgByteOrder(captureBytes.AsSpan(position + 8, sizeof(uint)));
            }
            else if (!sectionStarted)
            {
                throw new InvalidDataException("The pcapng capture does not start with a section header.");
            }

            var blockType = rawType == sectionHeaderBlock
                ? sectionHeaderBlock
                : ReadUInt32(captureBytes.AsSpan(position, sizeof(uint)), littleEndian);
            var blockLength = ReadUInt32(captureBytes.AsSpan(position + 4, sizeof(uint)), littleEndian);
            if (blockLength < 12 || blockLength > int.MaxValue || blockLength > captureBytes.Length - position)
                throw new InvalidDataException("The pcapng block length is invalid.");

            var blockLengthInt = (int)blockLength;
            var trailingLength = ReadUInt32(
                captureBytes.AsSpan(position + blockLengthInt - sizeof(uint), sizeof(uint)),
                littleEndian);
            if (trailingLength != blockLength)
                throw new InvalidDataException("The pcapng block length trailer is invalid.");

            var payload = captureBytes.AsSpan(position + 8, blockLengthInt - 12).ToArray();
            switch (blockType)
            {
                case sectionHeaderBlock:
                    sectionStarted = true;
                    interfaces.Clear();
                    break;
                case interfaceDescriptionBlock:
                    interfaces.Add(ReadPcapNgInterface(payload, littleEndian));
                    break;
                case enhancedPacketBlock:
                    if (TryReadEnhancedPacket(payload, littleEndian, interfaces, out var enhancedPacket))
                        yield return CreatePcapNgPacket(enhancedPacket, sequence++);
                    break;
                case packetBlock:
                    if (TryReadPacketBlock(payload, littleEndian, interfaces, out var packetBlockData))
                        yield return CreatePcapNgPacket(packetBlockData, sequence++);
                    break;
                case simplePacketBlock:
                    if (TryReadSimplePacket(payload, littleEndian, out var simplePacketData))
                        yield return CreatePcapNgPacket(simplePacketData, sequence++);
                    break;
            }

            position += blockLengthInt;
        }
    }

    private static CapturedPacket CreatePcapNgPacket(PcapNgPacket packet, long sequence)
    {
        var protocolMetadata = new Dictionary<string, string> { ["format"] = "pcapng" };
        if (packet.Interface is not null)
        {
            protocolMetadata["link_type_code"] = packet.Interface.LinkTypeCode
                .ToString(CultureInfo.InvariantCulture);
            protocolMetadata["link_type"] = packet.Interface.LinkType;
        }

        PacketMetadataDecoder.Add(
            protocolMetadata,
            packet.Data,
            packet.Interface?.LinkType,
            packet.Interface?.LinkTypeCode);
        AddCaptureMetadata(protocolMetadata, packet.Data.Length, packet.TimestampUtc, sequence);

        return new CapturedPacket(
            packet.Data,
            packet.TimestampUtc,
            packet.Data.Length,
            packet.OriginalLength,
            packet.Interface?.LinkType,
            protocolMetadata);
    }

    private static PcapNgInterface ReadPcapNgInterface(ReadOnlySpan<byte> payload, bool littleEndian)
    {
        if (payload.Length < 8)
            throw new InvalidDataException("The pcapng interface description is truncated.");

        var linkTypeCode = ReadUInt16(payload[..sizeof(ushort)], littleEndian);
        var timestampUnitsPerSecond = 1_000_000d;
        long timestampOffsetSeconds = 0;
        var optionPosition = 8;
        while (optionPosition + 4 <= payload.Length)
        {
            var optionCode = ReadUInt16(payload.Slice(optionPosition, sizeof(ushort)), littleEndian);
            var optionLength = ReadUInt16(payload.Slice(optionPosition + 2, sizeof(ushort)), littleEndian);
            optionPosition += 4;
            if (optionCode == 0)
                break;

            var paddedLength = checked((optionLength + 3) & ~3);
            if (optionPosition + paddedLength > payload.Length)
                throw new InvalidDataException("The pcapng interface option is truncated.");

            var optionValue = payload.Slice(optionPosition, optionLength);
            if (optionCode == 9 && optionValue.Length >= 1)
            {
                var resolution = optionValue[0];
                timestampUnitsPerSecond = resolution < 128
                    ? Math.Pow(10, resolution)
                    : Math.Pow(2, resolution & 0x7f);
            }
            else if (optionCode == 14 && optionValue.Length >= sizeof(long))
            {
                timestampOffsetSeconds = unchecked((long)ReadUInt64(optionValue[..sizeof(long)], littleEndian));
            }

            optionPosition += paddedLength;
        }

        return new PcapNgInterface(
            linkTypeCode,
            GetLinkType(linkTypeCode),
            timestampUnitsPerSecond,
            timestampOffsetSeconds);
    }

    private static bool TryReadEnhancedPacket(
        ReadOnlySpan<byte> payload,
        bool littleEndian,
        IReadOnlyList<PcapNgInterface> interfaces,
        out PcapNgPacket packet)
    {
        if (payload.Length < 20)
            throw new InvalidDataException("The pcapng enhanced packet block is truncated.");

        var interfaceId = ReadUInt32(payload[..sizeof(uint)], littleEndian);
        var timestampUnits = ((ulong)ReadUInt32(payload.Slice(4, sizeof(uint)), littleEndian) << 32)
            | ReadUInt32(payload.Slice(8, sizeof(uint)), littleEndian);
        var capturedLength = GetLength(ReadUInt32(payload.Slice(12, sizeof(uint)), littleEndian));
        var originalLength = GetLength(ReadUInt32(payload.Slice(16, sizeof(uint)), littleEndian));
        if (capturedLength > payload.Length - 20)
            throw new InvalidDataException("The pcapng enhanced packet data is truncated.");

        var packetInterface = interfaceId < interfaces.Count ? interfaces[(int)interfaceId] : null;
        packet = new PcapNgPacket(
            payload.Slice(20, capturedLength).ToArray(),
            originalLength,
            GetPcapNgTimestamp(timestampUnits, packetInterface),
            packetInterface);
        return true;
    }

    private static bool TryReadPacketBlock(
        ReadOnlySpan<byte> payload,
        bool littleEndian,
        IReadOnlyList<PcapNgInterface> interfaces,
        out PcapNgPacket packet)
    {
        if (payload.Length < 20)
            throw new InvalidDataException("The pcapng packet block is truncated.");

        var interfaceId = ReadUInt16(payload[..sizeof(ushort)], littleEndian);
        var timestampUnits = ((ulong)ReadUInt32(payload.Slice(4, sizeof(uint)), littleEndian) << 32)
            | ReadUInt32(payload.Slice(8, sizeof(uint)), littleEndian);
        var capturedLength = GetLength(ReadUInt32(payload.Slice(12, sizeof(uint)), littleEndian));
        var originalLength = GetLength(ReadUInt32(payload.Slice(16, sizeof(uint)), littleEndian));
        if (capturedLength > payload.Length - 20)
            throw new InvalidDataException("The pcapng packet data is truncated.");

        var packetInterface = interfaceId < interfaces.Count ? interfaces[interfaceId] : null;
        packet = new PcapNgPacket(
            payload.Slice(20, capturedLength).ToArray(),
            originalLength,
            GetPcapNgTimestamp(timestampUnits, packetInterface),
            packetInterface);
        return true;
    }

    private static bool TryReadSimplePacket(
        ReadOnlySpan<byte> payload,
        bool littleEndian,
        out PcapNgPacket packet)
    {
        if (payload.Length < 4)
            throw new InvalidDataException("The pcapng simple packet block is truncated.");

        var originalLength = GetLength(ReadUInt32(payload[..sizeof(uint)], littleEndian));
        var capturedLength = Math.Min(originalLength, payload.Length - 4);
        packet = new PcapNgPacket(
            payload.Slice(4, capturedLength).ToArray(),
            originalLength,
            DateTime.UnixEpoch,
            null);
        return true;
    }

    private static DateTime GetPcapNgTimestamp(ulong timestampUnits, PcapNgInterface? packetInterface)
    {
        var unitsPerSecond = packetInterface?.TimestampUnitsPerSecond ?? 1_000_000d;
        var wholeSecondsValue = Math.Floor(timestampUnits / unitsPerSecond);
        var wholeSeconds = (long)wholeSecondsValue + (packetInterface?.TimestampOffsetSeconds ?? 0);
        var fractionalUnits = timestampUnits - wholeSecondsValue * unitsPerSecond;
        var fractionalTicks = (long)Math.Round(
            fractionalUnits * TimeSpan.TicksPerSecond / unitsPerSecond,
            MidpointRounding.AwayFromZero);
        if (fractionalTicks == TimeSpan.TicksPerSecond)
        {
            wholeSeconds++;
            fractionalTicks = 0;
        }

        return DateTimeOffset.FromUnixTimeSeconds(wholeSeconds).UtcDateTime.AddTicks(fractionalTicks);
    }

    private static bool GetPcapNgByteOrder(ReadOnlySpan<byte> byteOrderMagic)
    {
        if (byteOrderMagic.Length == 4
            && byteOrderMagic[0] == 0x4d
            && byteOrderMagic[1] == 0x3c
            && byteOrderMagic[2] == 0x2b
            && byteOrderMagic[3] == 0x1a)
            return true;
        if (byteOrderMagic.Length == 4
            && byteOrderMagic[0] == 0x1a
            && byteOrderMagic[1] == 0x2b
            && byteOrderMagic[2] == 0x3c
            && byteOrderMagic[3] == 0x4d)
            return false;
        throw new InvalidDataException("The pcapng byte-order magic is invalid.");
    }

    private sealed record PcapNgInterface(
        ushort LinkTypeCode,
        string LinkType,
        double TimestampUnitsPerSecond,
        long TimestampOffsetSeconds);

    private sealed record PcapNgPacket(
        byte[] Data,
        int OriginalLength,
        DateTime TimestampUtc,
        PcapNgInterface? Interface);

    private static void AddCaptureMetadata(
        IDictionary<string, string> metadata,
        int frameLength,
        DateTime timestampUtc,
        long sequence)
    {
        metadata["frame.length"] = frameLength.ToString(CultureInfo.InvariantCulture);
        metadata["timestamp"] = timestampUtc.ToString("O", CultureInfo.InvariantCulture);
        metadata["packet.sequence"] = sequence.ToString(CultureInfo.InvariantCulture);
    }

    private static string GetLinkType(uint linkTypeCode) => linkTypeCode switch
    {
        1 => "Ethernet",
        101 => "Raw IPv4",
        113 => "Linux cooked capture",
        _ => linkTypeCode.ToString(CultureInfo.InvariantCulture)
    };

    private static int GetLength(uint length) => length <= int.MaxValue
        ? (int)length
        : throw new InvalidDataException("The pcap packet length exceeds the supported size.");

    private static byte[] ReadBytes(BinaryReader reader, int length)
    {
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new InvalidDataException("The pcap packet body is truncated.");
        return bytes;
    }

    private static ushort ReadUInt16(BinaryReader reader, bool littleEndian)
    {
        var bytes = ReadBytes(reader, sizeof(ushort));
        return littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt16BigEndian(bytes);
    }

    private static uint ReadUInt32(BinaryReader reader, bool littleEndian)
    {
        var bytes = ReadBytes(reader, sizeof(uint));
        return littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt16LittleEndian(bytes)
        : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt32LittleEndian(bytes)
        : BinaryPrimitives.ReadUInt32BigEndian(bytes);

    private static ulong ReadUInt64(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt64LittleEndian(bytes)
        : BinaryPrimitives.ReadUInt64BigEndian(bytes);
}

/// <summary>Writes packet data as a tcpreplay-compatible classic Ethernet pcap.</summary>
public static class PcapCaptureWriter
{
    /// <summary>Writes packet data as a little-endian microsecond pcap.</summary>
    public static byte[] Write(IReadOnlyList<Data<object>> data)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0xa1b2c3d4u);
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
}

internal static class PacketMetadataDecoder
{
    public static void Add(
        IDictionary<string, string> metadata,
        byte[] data,
        string? linkType,
        uint? linkTypeCode)
    {
        var linkTypeName = linkType?.ToLowerInvariant() ?? string.Empty;
        var isEthernet = linkTypeCode == 1 || linkTypeName.Contains("ethernet");
        var isRawIpv4 = linkTypeCode == 101 || linkTypeName.Contains("raw ipv4");
        var l3Offset = 0;

        if (isEthernet)
        {
            if (data.Length < 14)
                return;

            metadata["l2.dst_mac"] = FormatMac(data, 0);
            metadata["l2.src_mac"] = FormatMac(data, 6);
            var etherType = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(12, 2));
            l3Offset = 14;
            if (etherType is 0x8100 or 0x88a8)
            {
                if (data.Length < 18)
                    return;
                metadata["l2.vlan"] = (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(14, 2)) & 0x0fff)
                    .ToString(CultureInfo.InvariantCulture);
                etherType = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(16, 2));
                l3Offset = 18;
            }

            metadata["l2.ethertype"] = $"0x{etherType:x4}";
            DecodeNetworkLayer(metadata, data, l3Offset, etherType);
            return;
        }

        if (isRawIpv4)
            DecodeNetworkLayer(metadata, data, 0, 0x0800);
    }

    private static void DecodeNetworkLayer(
        IDictionary<string, string> metadata,
        byte[] data,
        int offset,
        int etherType)
    {
        if (offset >= data.Length)
            return;

        if (etherType == 0x0800 && data.Length >= offset + 20 && data[offset] >> 4 == 4)
        {
            var headerLength = (data[offset] & 0x0f) * 4;
            if (headerLength < 20 || data.Length < offset + headerLength)
                return;
            metadata["l3.protocol"] = "IPv4";
            metadata["l3.src_ip"] = new IPAddress(data.AsSpan(offset + 12, 4)).ToString();
            metadata["l3.dst_ip"] = new IPAddress(data.AsSpan(offset + 16, 4)).ToString();
            DecodeTransportLayer(metadata, data, offset + headerLength, data[offset + 9], isTcpSequence: true);
            return;
        }

        if (etherType == 0x86dd && data.Length >= offset + 40 && data[offset] >> 4 == 6)
        {
            metadata["l3.protocol"] = "IPv6";
            metadata["l3.src_ip"] = new IPAddress(data.AsSpan(offset + 8, 16)).ToString();
            metadata["l3.dst_ip"] = new IPAddress(data.AsSpan(offset + 24, 16)).ToString();
            DecodeTransportLayer(metadata, data, offset + 40, data[offset + 6], isTcpSequence: true);
        }
    }

    private static void DecodeTransportLayer(
        IDictionary<string, string> metadata,
        byte[] data,
        int offset,
        byte protocol,
        bool isTcpSequence)
    {
        var protocolName = protocol switch
        {
            6 => "TCP",
            17 => "UDP",
            1 => "ICMP",
            58 => "ICMPv6",
            _ => protocol.ToString(CultureInfo.InvariantCulture)
        };
        metadata["l4.protocol"] = protocolName;

        if ((protocol is 6 or 17) && data.Length >= offset + 4)
        {
            metadata["l4.src_port"] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2))
                .ToString(CultureInfo.InvariantCulture);
            metadata["l4.dst_port"] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 2, 2))
                .ToString(CultureInfo.InvariantCulture);
        }

        if (isTcpSequence && protocol == 6 && data.Length >= offset + 14)
        {
            var flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 12, 2));
            metadata["l4.flags"] = $"0x{flags:x4}";
            metadata["l4.seq"] = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + 4, 4))
                .ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string FormatMac(byte[] data, int offset) => string.Join(
        ":",
        data.AsSpan(offset, 6).ToArray().Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
}
