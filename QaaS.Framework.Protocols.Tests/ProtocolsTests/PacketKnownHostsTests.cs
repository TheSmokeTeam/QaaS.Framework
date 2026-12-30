using QaaS.Framework.Protocols.Utils.PacketUtils;
using Renci.SshNet;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class PacketKnownHostsTests
{
    private const string Key =
        "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAINDfdzpX6rjlOjW1IMyE82rM6mZPn/PbiWybUlMJK6Jm";
    private string _file = null!;

    [SetUp]
    public void SetUp() => _file = Path.GetTempFileName();

    [TearDown]
    public void TearDown() => File.Delete(_file);

    [TestCase("bench", 22)]
    [TestCase("[bench]:2222", 2222)]
    [TestCase("test,bench", 22)]
    public void MatchingHost_OffersOnlyTrustedKeyTypes(string entry, int port)
    {
        File.WriteAllText(_file, $"{entry} {Key} test bench\n");
        using var client = new SshClient("bench", port, "user", "password");

        PacketConnection.ConfigureKnownHosts(client, _file);

        Assert.That(
            client.ConnectionInfo.HostKeyAlgorithms.Keys,
            Is.EquivalentTo(new[] { "ssh-ed25519" })
        );
    }

    [TestCase("other")]
    [TestCase("[bench]:2222")]
    [TestCase("@cert-authority bench")]
    [TestCase("@revoked *")]
    public void MissingDirectTrust_StopsBeforeConnect(string entry)
    {
        File.WriteAllText(_file, $"{entry} {Key}\n");
        using var client = new SshClient("bench", "user", "password");

        Assert.Throws<InvalidOperationException>(() =>
            PacketConnection.ConfigureKnownHosts(client, _file)
        );
    }

    [Test]
    public void RevocationOverridesAnExplicitEntry()
    {
        File.WriteAllText(_file, $"bench {Key}\n@revoked * {Key}\n");
        using var client = new SshClient("bench", "user", "password");

        Assert.Throws<InvalidOperationException>(() =>
            PacketConnection.ConfigureKnownHosts(client, _file)
        );
    }
}
