using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using QaaS.Framework.Configurations;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class PacketConfigurationTests
{
    [TestCase(typeof(PacketSenderConfig))]
    [TestCase(typeof(PacketReaderConfig))]
    public void PacketConfiguration_DescribesOptionalDefaults(Type type)
    {
        var config = Activator.CreateInstance(type);
        foreach (
            var property in type.GetProperties().Where(p => !p.IsDefined(typeof(RequiredAttribute)))
        )
        {
            var declared = property.GetCustomAttribute<DefaultValueAttribute>();
            Assert.That(declared, Is.Not.Null, property.Name);
            Assert.That(declared!.Value, Is.EqualTo(property.GetValue(config)), property.Name);
        }
    }

    [Test]
    public void PacketConfiguration_ExposesOnlyToolsUsedByTheAction()
    {
        Assert.That(
            typeof(PacketReaderConfig).GetProperty(nameof(PacketSenderConfig.TcpreplayPath)),
            Is.Null
        );
        Assert.That(
            typeof(PacketReaderConfig).GetProperty(nameof(PacketSenderConfig.RemoteTempDirectory)),
            Is.Null
        );
        Assert.That(
            typeof(PacketSenderConfig).GetProperty(nameof(PacketReaderConfig.DumpcapPath)),
            Is.Null
        );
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
            CommandTimeoutSeconds = seconds,
        };

        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, []), Is.EqualTo(valid));
    }

    [TestCase("password", null, null, true)]
    [TestCase(null, "key", "passphrase", true)]
    [TestCase(null, null, null, false)]
    [TestCase("password", null, "passphrase", false)]
    [TestCase(" ", null, null, false)]
    [TestCase(null, " ", null, false)]
    [TestCase("", null, null, false)]
    [TestCase(null, "", null, false)]
    [TestCase("password", " ", null, false)]
    public void Reader_ValidatesAuthenticationWithAttributes(
        string? password,
        string? key,
        string? passphrase,
        bool valid
    )
    {
        var config = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            CaptureInterface = "eth0",
            CaptureDurationSeconds = 1,
            Password = password,
            PrivateKeyPath = key,
            PrivateKeyPassphrase = passphrase,
        };

        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, []), Is.EqualTo(valid));
    }

    [TestCase(null, true)]
    [TestCase("SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true)]
    [TestCase("SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", false)]
    [TestCase("SHA256:short", false)]
    [TestCase("", false)]
    [TestCase(" ", false)]
    public void PacketConfiguration_ValidatesOptionalHostKeyFingerprint(
        string? fingerprint,
        bool valid
    )
    {
        BasePacketConfig[] configs =
        [
            new PacketReaderConfig { CaptureInterface = "eth0" },
            new PacketSenderConfig { TransmitInterface = "eth0" },
        ];
        foreach (var config in configs)
        {
            config.Host = "bench";
            config.Username = "qaas";
            config.Password = "password";
            config.HostKeySha256 = fingerprint;
            Assert.That(ValidationUtils.TryValidateObjectRecursive(config, []), Is.EqualTo(valid));
        }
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
            DumpcapPath = captureTool,
        };

        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, []), Is.EqualTo(valid));
    }

    [TestCase(null, null, true)]
    [TestCase(1, null, true)]
    [TestCase(null, 1, true)]
    [TestCase(1, 1, true)]
    [TestCase(0, 1, false)]
    [TestCase(1, -1, false)]
    public void Reader_ValidatesOnlySuppliedLimits(int? count, int? duration, bool valid)
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench",
            Username = "qaas",
            CaptureInterface = "eth0",
            Password = "password",
            CapturePacketCount = count,
            CaptureDurationSeconds = duration,
        };
        Assert.That(
            ValidationUtils.TryValidateObjectRecursive(configuration, []),
            Is.EqualTo(valid)
        );
    }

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
            TransmitInterface = "nic",
        };
        var errors = new List<ValidationResult>();
        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, errors), Is.False);
        Assert.That(
            errors.SelectMany(e => e.MemberNames),
            Is.EquivalentTo(
                new[]
                {
                    "ReplayPacketCount",
                    "ReplayDurationSeconds",
                    "BurstPauseMs",
                    "ReplayRatePacketsPerSecond",
                }
            )
        );
    }

    [TestCase(" ", false)]
    [TestCase("\r\n", false)]
    [TestCase("C:\\Users\\QA Bench\\Temp", true)]
    public void Replay_RejectsBlankStagingPaths(string path, bool valid)
    {
        var config = new PacketSenderConfig
        {
            Host = "bench",
            Username = "qaas",
            TransmitInterface = "nic",
            Password = "password",
            RemoteTempDirectory = path,
        };
        Assert.That(ValidationUtils.TryValidateObjectRecursive(config, []), Is.EqualTo(valid));
    }
}
