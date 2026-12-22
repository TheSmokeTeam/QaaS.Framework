using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Configurations;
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
    [TestCase(typeof(PacketSenderConfig))]
    [TestCase(typeof(PacketReaderConfig))]
    public void PacketConfiguration_DescribesOptionalDefaults(Type type)
    {
        var config = Activator.CreateInstance(type);
        foreach (var property in type.GetProperties().Where(p => !p.IsDefined(typeof(RequiredAttribute))))
        {
            var declared = property.GetCustomAttribute<DefaultValueAttribute>();
            Assert.That(declared, Is.Not.Null, property.Name);
            Assert.That(declared!.Value, Is.EqualTo(property.GetValue(config)), property.Name);
        }
    }

    [Test]
    public void PacketConfiguration_ExposesOnlyToolsUsedByTheAction()
    {
        Assert.That(typeof(PacketReaderConfig).GetProperty(nameof(PacketSenderConfig.TcpreplayPath)), Is.Null);
        Assert.That(typeof(PacketReaderConfig).GetProperty(nameof(PacketSenderConfig.RemoteTempDirectory)), Is.Null);
        Assert.That(typeof(PacketSenderConfig).GetProperty(nameof(PacketReaderConfig.DumpcapPath)), Is.Null);
    }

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
                    OriginalLength = 3
                }
            }
        };

        using var stream = new MemoryStream(PacketPcapCodec.Write([source]));
        var result = PacketPcapCodec.Read(stream).Single();

        Assert.That(result.Body, Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(result.Timestamp, Is.EqualTo(timestamp).Within(TimeSpan.FromMicroseconds(1)));
        Assert.That(result.MetaData?.Packet?.CapturedLength, Is.EqualTo(3));
        Assert.That(result.MetaData?.Packet?.OriginalLength, Is.EqualTo(3));
        Assert.That(result.MetaData?.Packet?.SequenceIndex, Is.EqualTo(0));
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

        var linuxCommand = PacketProtocolSupport.CaptureCommand(linux);
        var windowsCommand = PacketProtocolSupport.CaptureCommand(windows);
        var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(windowsCommand.Split(' ').Last()));
        Assert.That(linuxCommand, Does.Contain("-F pcap -w -"));
        Assert.That(linuxCommand, Does.Contain("tcp port 80"));
        Assert.That(linuxCommand, Does.Not.Contain("Capturing on"));
        Assert.That(script, Does.Contain("tcp port 80"));
        Assert.That(script, Does.Contain("eth 0"));
        Assert.That(script, Does.Not.Contain("Capturing on"));
        Assert.That(script, Does.Contain("HasExited"));
    }

    [TestCase(null, null, null)]
    [TestCase(10, null, 10L)]
    [TestCase(null, 2, 20L)]
    [TestCase(5, 2, 5L)]
    [TestCase(25, 2, 20L)]
    [TestCase(null, int.MaxValue, 21474836470L)]
    public void ReplayLimit_UsesTheFirstStopCondition(int? count, int? seconds, long? expected)
    {
        var config = new PacketSenderConfig
        {
            ReplayRatePacketsPerSecond = 10,
            ReplayPacketCount = count,
            ReplayDurationSeconds = seconds
        };

        Assert.That(PacketSenderProtocol.GetReplayLimit(config), Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase(5)]
    public void RecordedTimingUsesThePacketCapWithoutAssumingAFixedRate(int? count)
    {
        var config = new PacketSenderConfig { ReplayPacketCount = count, ReplayDurationSeconds = 2 };
        Assert.That(PacketSenderProtocol.GetReplayLimit(config), Is.EqualTo(count));
    }

    [Test]
    public void ReplayOffsetsFollowEmittedTimestampsWithoutGoingBackwards()
    {
        var first = DateTime.UnixEpoch.AddDays(1);
        var data = new int?[] { null, 0, 750, 250, 1250, null }.Select(ms => new Data<object>
        {
            Body = new byte[] { 1 },
            MetaData = new MetaData { Packet = new PacketMetadata { TimestampUtc = ms is { } value ? first.AddMilliseconds(value) : null } }
        }).ToArray();
        using var stream = new MemoryStream();
        var offsets = new List<TimeSpan>();

        PacketPcapCodec.Write(stream, data, offsets);

        Assert.That(offsets, Is.EqualTo(new[] { 0, 0, 750, 750, 1250, 1250 }.Select(ms => TimeSpan.FromMilliseconds(ms))));
    }

    [Test]
    public void TimedReplay_UsesAnOrderlyPacketLimitBeforeTheDeadline()
    {
        var config = new PacketSenderConfig { ReplayRatePacketsPerSecond = 10, ReplayDurationSeconds = 3 };
        var linux = PacketProtocolSupport.ReplayCommand(config, 123);
        var windows = PacketProtocolSupport.ReplayCommand(config with { OperatingSystem = PacketOperatingSystem.Windows }, 123);
        var powershell = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(windows.Split(' ').Last()));
        Assert.That(linux, Does.Contain("--limit="));
        Assert.That(powershell, Does.Contain("--limit="));
    }

    [Test]
    public void Sender_UsesRecordedTimingAndDefaultToolPathsWhenOmitted()
    {
        var config = new PacketSenderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            TransmitInterface = "eth0"
        };
        var errors = new List<ValidationResult>();
        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, errors), Is.True);
        Assert.That(errors, Is.Empty);
        foreach (var name in new[] { nameof(config.RemoteTempDirectory), nameof(config.TcpreplayPath) })
            Assert.That(typeof(PacketSenderConfig).GetProperty(name)!.IsDefined(typeof(RequiredAttribute), true), Is.False);
        var linux = PacketProtocolSupport.ReplayCommand(config, 123);
        Assert.That(linux, Does.Not.Contain("--pps"));
        Assert.That(linux, Does.Contain("/tmp/qaas"));
        var windowsCommand = PacketProtocolSupport.ReplayCommand(
            config with { OperatingSystem = PacketOperatingSystem.Windows }, 123);
        var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(windowsCommand.Split(' ').Last()));
        Assert.That(script, Does.Not.Contain("--pps"));
        Assert.That(script, Does.Contain("[IO.Path]::GetTempPath()"));
    }

    [TestCase(0, false)]
    [TestCase(301, true)]
    [TestCase(int.MaxValue / 1000, true)]
    [TestCase(int.MaxValue / 1000 + 1, false)]
    [TestCase(int.MaxValue, false)]
    public void CommandTimeout_AllowsLongSetupsWithinTimerLimits(int seconds, bool valid)
    {
        var config = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "secret",
            CaptureInterface = "eth0",
            CapturePacketCount = 1,
            CommandTimeoutSeconds = seconds
        };

        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, []), Is.EqualTo(valid));
    }

    [TestCase("password", null, null, true)]
    [TestCase(null, "key", "passphrase", true)]
    [TestCase("password", null, "passphrase", false)]
    [TestCase(" ", null, null, false)]
    [TestCase(null, " ", null, false)]
    [TestCase("", null, null, false)]
    [TestCase(null, "", null, false)]
    [TestCase("password", " ", null, false)]
    public void Reader_ValidatesAuthenticationWithAttributes(string? password, string? key, string? passphrase, bool valid)
    {
        var config = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            CaptureInterface = "eth0",
            CaptureDurationSeconds = 1,
            Password = password,
            PrivateKeyPath = key,
            PrivateKeyPassphrase = passphrase
        };

        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, []), Is.EqualTo(valid));
    }

    [TestCase("dumpcap", true)]
    [TestCase(" ", false)]
    public void Reader_RequiresTheCaptureTool(string captureTool, bool valid)
    {
        var config = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            Password = "password",
            CaptureInterface = "eth0",
            CapturePacketCount = 1,
            DumpcapPath = captureTool
        };

        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, []), Is.EqualTo(valid));
    }

    [Test]
    public void ReaderConfiguration_RequiresAStopConditionAndAuthentication()
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            CaptureInterface = "eth0"
        };
        var errors = new List<ValidationResult>();

        var valid = ValidationUtils.TryValidateObjectRecursive(configuration, errors);

        Assert.That(valid, Is.False);
        Assert.That(errors.Select(error => error.ErrorMessage), Has.Some.Contains("CapturePacketCount"));
        Assert.That(errors.Select(error => error.ErrorMessage), Has.Some.Contains("Password"));
    }

    [TestCase("Successful packets: 4\nFailed packets: 0\nTruncated packets: 0", 4, false, 4)]
    [TestCase("Successful packets: 2\nFailed packets: 0\nTruncated packets: 0", 4, true, 2)]
    public void Replay_ReportsOnlyConfirmedFrames(string output, int expected, bool timed, int sent) =>
        Assert.That(PacketSenderProtocol.ConfirmedCount(output, expected, timed), Is.EqualTo(sent));

    [TestCase("")]
    [TestCase("Successful packets: 2\nFailed packets: 1\nTruncated packets: 0")]
    [TestCase("Successful packets: 3\nFailed packets: 0\nTruncated packets: 1")]
    [TestCase("Successful packets: 2\nFailed packets: 0\nTruncated packets: 0")]
    public void Replay_RejectsUnconfirmedOrFailedFrames(string output) =>
        Assert.Throws<IOException>(() => PacketSenderProtocol.ConfirmedCount(output, 3, false));

    [Test]
    public void Replay_RejectsInvalidLimits()
    {
        var config = new PacketSenderConfig
        {
            Host = "host",
            Username = "user",
            Password = "password",
            ReplayPacketCount = 0,
            ReplayDurationSeconds = -1,
            BurstPauseMs = -1,
            ReplayRatePacketsPerSecond = -1,
            TransmitInterface = "nic"
        };
        var errors = new List<ValidationResult>();
        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, errors), Is.False);
        Assert.That(errors.SelectMany(e => e.MemberNames), Is.EquivalentTo(new[]
            { "ReplayPacketCount", "ReplayDurationSeconds", "BurstPauseMs", "ReplayRatePacketsPerSecond" }));
    }
}
