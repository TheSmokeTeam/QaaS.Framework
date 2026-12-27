using System.Buffers.Binary;
using System.Globalization;
using System.Net;

namespace QaaS.Framework.Protocols.Utils.PacketUtils;

internal static class PacketHeaders
{
    internal const int EthernetHeaderSize = 14;
    private const int Ipv4HeaderSize = 20;
    private const int Ipv6HeaderSize = 40;
    private const ushort Ipv4 = 0x0800;
    private const ushort Ipv6 = 0x86dd;

    private static string Decimal(uint value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Mac(ReadOnlySpan<byte> bytes) =>
        BitConverter.ToString(bytes.ToArray()).Replace('-', ':').ToLowerInvariant();

    /// <summary>Extracts available link and network metadata, preserving partial snapshots.</summary>
    internal static void Decode(
        ushort linkType,
        ReadOnlySpan<byte> frame,
        IDictionary<string, string> fields
    )
    {
        int etherType;
        switch (linkType)
        {
            case 1 when frame.Length >= EthernetHeaderSize:
                fields["l2.dst_mac"] = Mac(frame[..6]);
                fields["l2.src_mac"] = Mac(frame[6..12]);
                etherType = BinaryPrimitives.ReadUInt16BigEndian(frame[12..]);
                frame = frame[EthernetHeaderSize..];
                while (etherType is 0x8100 or 0x88a8 or 0x9100)
                {
                    if (frame.Length < 4)
                        return;
                    var vlan = Decimal(BinaryPrimitives.ReadUInt16BigEndian(frame) & 0xfffu);
                    fields["l2.vlan"] = fields.TryGetValue("l2.vlan", out var outer)
                        ? $"{outer},{vlan}"
                        : vlan;
                    etherType = BinaryPrimitives.ReadUInt16BigEndian(frame[2..]);
                    frame = frame[4..];
                }
                fields["l2.ethertype"] = $"0x{etherType:x4}";
                break;
            case 113 when frame.Length >= 16:
                etherType = BinaryPrimitives.ReadUInt16BigEndian(frame[14..]);
                frame = frame[16..];
                break;
            case 276 when frame.Length >= 20:
                etherType = BinaryPrimitives.ReadUInt16BigEndian(frame);
                frame = frame[20..];
                break;
            case 101 or 228 or 229 when !frame.IsEmpty:
                etherType = (frame[0] >> 4) switch
                {
                    4 => 0x0800,
                    6 => 0x86dd,
                    _ => 0,
                };
                break;
            default:
                return;
        }

        if (etherType == Ipv4 && frame.Length >= Ipv4HeaderSize && frame[0] >> 4 == 4)
            DecodeIpv4(frame, fields);
        else if (etherType == Ipv6 && frame.Length >= Ipv6HeaderSize && frame[0] >> 4 == 6)
            DecodeIpv6(frame, fields);
    }

    /// <summary>Skips transport decoding for non-initial fragments, options outside the snapshot and padding.</summary>
    private static void DecodeIpv4(ReadOnlySpan<byte> frame, IDictionary<string, string> fields)
    {
        fields["l3.src_ip"] = new IPAddress(frame[12..16]).ToString();
        fields["l3.dst_ip"] = new IPAddress(frame[16..20]).ToString();
        var protocol = frame[9];
        fields["l3.protocol"] = Decimal(protocol);
        var headerSize = (frame[0] & 15) * 4;
        var end = Math.Min(frame.Length, BinaryPrimitives.ReadUInt16BigEndian(frame[2..]));
        if (
            (BinaryPrimitives.ReadUInt16BigEndian(frame[6..]) & 0x1fff) != 0
            || headerSize < Ipv4HeaderSize
            || headerSize > end
        )
            return;
        DecodeTransport(protocol, frame[headerSize..end], fields);
    }

    /// <summary>Follows complete IPv6 extension headers up to the transport header or a later fragment.</summary>
    private static void DecodeIpv6(ReadOnlySpan<byte> frame, IDictionary<string, string> fields)
    {
        fields["l3.src_ip"] = new IPAddress(frame[8..24]).ToString();
        fields["l3.dst_ip"] = new IPAddress(frame[24..40]).ToString();
        var protocol = frame[6];
        fields["l3.protocol"] = Decimal(protocol);
        frame = frame[
            Ipv6HeaderSize..Math.Min(
                frame.Length,
                Ipv6HeaderSize + BinaryPrimitives.ReadUInt16BigEndian(frame[4..])
            )
        ];
        while (protocol is 0 or 43 or 44 or 51 or 60)
        {
            if (
                frame.Length < 8
                || (
                    protocol == 44
                    && (BinaryPrimitives.ReadUInt16BigEndian(frame[2..]) & 0xfff8) != 0
                )
            )
                return;
            var size = protocol switch
            {
                44 => 8,
                51 => (frame[1] + 2) * 4,
                _ => (frame[1] + 1) * 8,
            };
            if (size > frame.Length)
                return;
            protocol = frame[0];
            frame = frame[size..];
        }
        DecodeTransport(protocol, frame, fields);
    }

    /// <summary>Includes ports and TCP fields only when captured in full.</summary>
    private static void DecodeTransport(
        byte protocol,
        ReadOnlySpan<byte> frame,
        IDictionary<string, string> fields
    )
    {
        fields["l4.protocol"] = protocol switch
        {
            6 => "TCP",
            17 => "UDP",
            1 => "ICMP",
            58 => "ICMPv6",
            132 => "SCTP",
            _ => Decimal(protocol),
        };
        if (protocol is not (6 or 17 or 132) || frame.Length < 4)
            return;
        fields["l4.src_port"] = Decimal(BinaryPrimitives.ReadUInt16BigEndian(frame));
        fields["l4.dst_port"] = Decimal(BinaryPrimitives.ReadUInt16BigEndian(frame[2..]));
        if (protocol != 6)
            return;
        if (frame.Length >= 8)
            fields["l4.seq"] = Decimal(BinaryPrimitives.ReadUInt32BigEndian(frame[4..]));
        if (frame.Length >= 14)
            fields["l4.flags"] = $"0x{frame[13]:x2}";
    }
}
