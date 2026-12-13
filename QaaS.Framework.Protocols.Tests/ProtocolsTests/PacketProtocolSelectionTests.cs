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

        var linuxCommand = PacketProtocolSupport.BuildCaptureStartCommand(linux, "/tmp/capture.pcap", "/tmp/capture.pid", "/tmp/capture.out", "/tmp/capture.err");
        var windowsCommand = PacketProtocolSupport.BuildCaptureStartCommand(windows, "C:\\capture.pcap", "C:\\capture.pid", "C:\\capture.out", "C:\\capture.err");

        Assert.That(linuxCommand, Does.Contain("Capturing on"));
        Assert.That(linuxCommand, Does.Contain("-f 'tcp port 80'"));
        Assert.That(windowsCommand, Does.Contain("Start-Process"));
        Assert.That(windowsCommand, Does.Contain("Capturing on"));
        Assert.That(PacketProtocolSupport.BuildEnsureDirectoryCommand(windows), Does.Contain("New-Item"));

        var sender = new PacketSenderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            TransmitInterface = "eth 0",
            ReplayRatePacketsPerSecond = 100
        };
        var replayCommand = PacketProtocolSupport.BuildReplayCommand(sender, "/tmp/capture file.pcap");

        Assert.That(replayCommand, Does.Contain("--intf1='eth 0'"));
        Assert.That(replayCommand, Does.Contain("--pps=100"));
        Assert.That(
            PacketProtocolSupport.BuildCaptureWaitCommand(linux, "/tmp/capture.pid", "/tmp/capture.err", TimeSpan.FromSeconds(2)),
            Does.Contain("kill -0"));
        Assert.That(
            PacketProtocolSupport.BuildCaptureWaitCommand(windows, "C:\\capture.pid", "C:\\capture.err", TimeSpan.FromSeconds(2)),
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

        var command = PacketProtocolSupport.BuildCaptureStopCommand(configuration, "C:\\capture.pid");

        Assert.That(command, Does.Contain("$capturePid"));
        Assert.That(command, Does.Not.Contain("$pid="));
    }
}
