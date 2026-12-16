using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Protocols.Factories;
using QaaS.Framework.Protocols.Protocols.Packet;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using PacketMetadata = QaaS.Framework.SDK.Session.MetaDataObjects.Packet;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class PacketProtocolSelectionTests
{
    [Test]
    public void SenderFactory_CreatesPacketChunkSender()
    {
        var configuration = new PacketSenderConfig
        {
            Host = "bench.example",
            Username = "qaas",
            TransmitInterface = "eth0",
            ReplayRatePacketsPerSecond = 100
        };

        var (sender, chunkSender) = SenderFactory.CreateSender(
            true,
            configuration,
            NullLogger.Instance,
            null);

        Assert.That(sender, Is.Null);
        Assert.That(chunkSender, Is.Not.Null);
    }

    [Test]
    public void ReaderFactory_CreatesPacketChunkReader()
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench.example",
            Username = "qaas",
            CaptureInterface = "eth1",
            CapturePacketCount = 1
        };

        var (reader, chunkReader) = ReaderFactory.CreateReader(
            configuration,
            NullLogger.Instance,
            null);

        Assert.That(reader, Is.Null);
        Assert.That(chunkReader, Is.Not.Null);
    }

    [Test]
    public void PcapCodec_RoundTripsPacketBodyAndMetadata()
    {
        var timestamp = DateTime.UnixEpoch.AddSeconds(3).AddTicks(120);
        var source = new Data<object>
        {
            Body = new byte[] { 1, 2, 3 },
            MetaData = new MetaData
            {
                Packet = new PacketMetadata
                {
                    TimestampUtc = timestamp,
                    OriginalLength = 5
                }
            }
        };

        using var stream = new MemoryStream(PacketPcapCodec.Write([source]));
        var result = PacketPcapCodec.Read(stream).Single();

        Assert.That(result.Body, Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(result.Timestamp, Is.EqualTo(timestamp).Within(TimeSpan.FromMicroseconds(1)));
        Assert.That(result.MetaData?.Packet?.CapturedLength, Is.EqualTo(3));
        Assert.That(result.MetaData?.Packet?.OriginalLength, Is.EqualTo(5));
        Assert.That(result.MetaData?.Packet?.SequenceIndex, Is.EqualTo(0));
    }

    [Test]
    public void PcapCodec_RejectsTruncatedPacketHeader()
    {
        var pcapHeader = PacketPcapCodec.Write([]);
        using var stream = new MemoryStream([.. pcapHeader, 0]);

        Assert.That(
            () => PacketPcapCodec.Read(stream).ToArray(),
            Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void PcapCaptureReader_DecodesEthernetIpv4TcpMetadata()
    {
        var packet = CreateEthernetIpv4TcpPacket();
        var capture = CreateSamplePcap(packet);

        var result = PcapCaptureReader.Read(capture).Single();

        Assert.That(result.Data, Is.EqualTo(packet));
        Assert.That(result.LinkType, Is.EqualTo("Ethernet"));
        Assert.That(result.ProtocolMetadata["l2.src_mac"], Is.EqualTo("66:77:88:99:aa:bb"));
        Assert.That(result.ProtocolMetadata["l2.dst_mac"], Is.EqualTo("00:11:22:33:44:55"));
        Assert.That(result.ProtocolMetadata["l2.ethertype"], Is.EqualTo("0x0800"));
        Assert.That(result.ProtocolMetadata["l3.protocol"], Is.EqualTo("IPv4"));
        Assert.That(result.ProtocolMetadata["l3.src_ip"], Is.EqualTo("192.0.2.1"));
        Assert.That(result.ProtocolMetadata["l3.dst_ip"], Is.EqualTo("198.51.100.2"));
        Assert.That(result.ProtocolMetadata["l4.protocol"], Is.EqualTo("TCP"));
        Assert.That(result.ProtocolMetadata["l4.src_port"], Is.EqualTo("1234"));
        Assert.That(result.ProtocolMetadata["l4.dst_port"], Is.EqualTo("80"));
        Assert.That(result.ProtocolMetadata["l4.flags"], Is.EqualTo("0x0018"));
        Assert.That(result.ProtocolMetadata["l4.seq"], Is.EqualTo("16909060"));
        Assert.That(result.ProtocolMetadata["frame.length"], Is.EqualTo(packet.Length.ToString()));
        Assert.That(result.ProtocolMetadata["packet.sequence"], Is.EqualTo("0"));
        Assert.That(result.ProtocolMetadata["timestamp"], Is.EqualTo(result.TimestampUtc.ToString("O")));
    }

    [Test]
    public void PcapCaptureReader_ReadsPcapngInput()
    {
        var packet = CreateEthernetIpv4TcpPacket();
        var result = PcapCaptureReader.Read(CreateSamplePcapng(packet)).Single();

        Assert.That(result.Data, Is.EqualTo(packet));
        Assert.That(result.OriginalLength, Is.EqualTo(packet.Length + 10));
        Assert.That(result.ProtocolMetadata["format"], Is.EqualTo("pcapng"));
        Assert.That(result.LinkType, Does.Contain("Ethernet"));
    }

    [Test]
    public void CommandBuilder_UsesOsSpecificQuotingAndReadiness()
    {
        var linux = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            CaptureInterface = "eth 0",
            CapturePacketCount = 2,
            BpfFilter = "tcp port 80"
        };
        var windows = linux with { OperatingSystem = PacketOperatingSystem.Windows };

        var linuxCommand = PacketRemoteCommands.BuildCaptureStartCommand(linux, "/tmp/capture.pcap", "/tmp/capture.pid", "/tmp/capture.out", "/tmp/capture.err");
        var windowsCommand = PacketRemoteCommands.BuildCaptureStartCommand(windows, "C:\\capture.pcap", "C:\\capture.pid", "C:\\capture.out", "C:\\capture.err");

        Assert.That(linuxCommand, Does.Contain("Capturing on"));
        Assert.That(linuxCommand, Does.Contain("-f 'tcp port 80'"));
        Assert.That(windowsCommand, Does.Contain("Start-Process"));
        Assert.That(windowsCommand, Does.Contain("Capturing on"));
        Assert.That(PacketRemoteCommands.BuildEnsureDirectoryCommand(windows), Does.Contain("New-Item"));

        var sender = new PacketSenderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            TransmitInterface = "eth 0",
            ReplayRatePacketsPerSecond = 100
        };
        var replayCommand = PacketRemoteCommands.BuildReplayCommand(sender, "/tmp/capture file.pcap");

        Assert.That(replayCommand, Does.Contain("--intf1='eth 0'"));
        Assert.That(replayCommand, Does.Contain("--pps=100"));

        var pacedSender = sender with { BurstPauseMs = 250 };
        Assert.That(
            PacketRemoteCommands.BuildReplayCommand(pacedSender, "/tmp/capture.pcap", pauseBeforeReplay: true),
            Does.Contain("sleep 0.25"));
        Assert.That(
            PacketRemoteCommands.BuildCaptureWaitCommand(linux, "/tmp/capture.pid", "/tmp/capture.err", TimeSpan.FromSeconds(2)),
            Does.Contain("kill -0"));
        Assert.That(
            PacketRemoteCommands.BuildCaptureWaitCommand(windows, "C:\\capture.pid", "C:\\capture.err", TimeSpan.FromSeconds(2)),
            Does.Contain("Get-Process"));
    }

    [Test]
    public void ReaderConfiguration_RequiresAStopConditionAndAuthentication()
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            CaptureInterface = "eth0",
            CapturePacketCount = 1
        };
        var errors = new List<ValidationResult>();

        var valid = Validator.TryValidateObject(
            configuration,
            new ValidationContext(configuration),
            errors,
            validateAllProperties: true);

        Assert.That(valid, Is.False);
        Assert.That(errors.Select(error => error.ErrorMessage), Has.Some.Contains("Password"));
    }

    [Test]
    public void ReaderConfiguration_RequiresACaptureStopCondition()
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            CaptureInterface = "eth0"
        };
        var errors = new List<ValidationResult>();

        var valid = Validator.TryValidateObject(
            configuration,
            new ValidationContext(configuration),
            errors,
            validateAllProperties: true);

        Assert.That(valid, Is.False);
        Assert.That(errors.Select(error => error.ErrorMessage), Has.Some.Contains("CapturePacketCount"));
    }

    [Test]
    public void ReaderConfiguration_AllowsPacketCountAndDurationTogether()
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            CaptureInterface = "eth0",
            CapturePacketCount = 10,
            CaptureDurationSeconds = 5
        };

        var errors = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(
            configuration,
            new ValidationContext(configuration),
            errors,
            validateAllProperties: true);

        Assert.That(valid, Is.True, string.Join(Environment.NewLine, errors.Select(error => error.ErrorMessage)));
    }

    [Test]
    public void SenderConfiguration_AcceptsReplayRateBurstAndLimits()
    {
        var configuration = new PacketSenderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            TransmitInterface = "eth0",
            ReplayRatePacketsPerSecond = 100,
            BurstPauseMs = 25,
            PacketCount = 10,
            DurationSeconds = 5
        };
        var errors = new List<ValidationResult>();

        var valid = Validator.TryValidateObject(
            configuration,
            new ValidationContext(configuration),
            errors,
            validateAllProperties: true);

        Assert.That(valid, Is.True, string.Join(Environment.NewLine, errors.Select(error => error.ErrorMessage)));
    }

    [Test]
    public void ReaderConfiguration_RejectsUndefinedOperatingSystem()
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            CaptureInterface = "eth0",
            CapturePacketCount = 1,
            OperatingSystem = (PacketOperatingSystem)999
        };
        var errors = new List<ValidationResult>();

        var valid = Validator.TryValidateObject(
            configuration,
            new ValidationContext(configuration),
            errors,
            validateAllProperties: true);

        Assert.That(valid, Is.False);
    }

    [Test]
    public void BenchConfiguration_RequiresPrivateKeyWhenPassphraseIsConfigured()
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            PrivateKeyPassphrase = "passphrase",
            CaptureInterface = "eth0",
            CapturePacketCount = 1
        };
        var errors = new List<ValidationResult>();

        var valid = Validator.TryValidateObject(
            configuration,
            new ValidationContext(configuration),
            errors,
            validateAllProperties: true);

        Assert.That(valid, Is.False);
        Assert.That(errors.Select(error => error.MemberNames), Has.Some.Contains(nameof(PacketBenchConfig.PrivateKeyPath)));
    }

    [Test]
    public void WindowsStopCommand_DoesNotAssignPowerShellPidVariable()
    {
        var configuration = new PacketReaderConfig
        {
            OperatingSystem = PacketOperatingSystem.Windows,
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            CaptureInterface = "Ethernet",
            CapturePacketCount = 1
        };

        var command = PacketRemoteCommands.BuildCaptureStopCommand(configuration, "C:\\capture.pid");

        Assert.That(command, Does.Contain("$capturePid"));
        Assert.That(command, Does.Not.Contain("$pid="));
    }

    private static byte[] CreateSamplePcap(byte[] packet)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0xa1b2c3d4u);
        writer.Write((ushort)2);
        writer.Write((ushort)4);
        writer.Write(0);
        writer.Write(0u);
        writer.Write(65535u);
        writer.Write(1u);
        writer.Write(1000u);
        writer.Write(500u);
        writer.Write((uint)packet.Length);
        writer.Write((uint)packet.Length);
        writer.Write(packet);
        return stream.ToArray();
    }

    private static byte[] CreateSamplePcapng(byte[] packet)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WritePcapngBlock(writer, 0x0A0D0D0A, [0x4D, 0x3C, 0x2B, 0x1A, 1, 0, 0, 0, .. BitConverter.GetBytes(-1L)]);

        using var interfacePayload = new MemoryStream();
        using (var interfaceWriter = new BinaryWriter(interfacePayload, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            interfaceWriter.Write((ushort)1);
            interfaceWriter.Write((ushort)0);
            interfaceWriter.Write(65535u);
        }
        WritePcapngBlock(writer, 1, interfacePayload.ToArray());

        using var packetPayload = new MemoryStream();
        using (var packetWriter = new BinaryWriter(packetPayload, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            packetWriter.Write(0u);
            packetWriter.Write(0u);
            packetWriter.Write(3_000_120u);
            packetWriter.Write((uint)packet.Length);
            packetWriter.Write((uint)(packet.Length + 10));
            packetWriter.Write(packet);
            while (packetPayload.Length % 4 != 0)
                packetWriter.Write((byte)0);
        }
        WritePcapngBlock(writer, 6, packetPayload.ToArray());
        return stream.ToArray();
    }

    private static void WritePcapngBlock(BinaryWriter writer, uint type, byte[] payload)
    {
        var length = checked((uint)(payload.Length + 12));
        writer.Write(type);
        writer.Write(length);
        writer.Write(payload);
        writer.Write(length);
    }

    private static byte[] CreateEthernetIpv4TcpPacket()
    {
        var packet = new byte[54];
        new byte[] { 0x00, 0x11, 0x22, 0x33, 0x44, 0x55 }.CopyTo(packet, 0);
        new byte[] { 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb }.CopyTo(packet, 6);
        packet[12] = 0x08;
        packet[13] = 0x00;
        packet[14] = 0x45;
        packet[16] = 0;
        packet[17] = 40;
        packet[22] = 64;
        packet[23] = 6;
        new byte[] { 192, 0, 2, 1 }.CopyTo(packet, 26);
        new byte[] { 198, 51, 100, 2 }.CopyTo(packet, 30);
        packet[34] = 0x04;
        packet[35] = 0xd2;
        packet[36] = 0;
        packet[37] = 80;
        packet[38] = 1;
        packet[39] = 2;
        packet[40] = 3;
        packet[41] = 4;
        packet[46] = 0;
        packet[47] = 0x18;
        return packet;
    }
}
