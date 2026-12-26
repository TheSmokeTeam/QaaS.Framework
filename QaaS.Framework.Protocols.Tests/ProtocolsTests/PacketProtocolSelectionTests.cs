using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Protocols.Factories;
using QaaS.Framework.Protocols.Protocols.Packet;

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
            ReplayRatePacketsPerSecond = 100,
        };

        var (sender, chunkSender) = SenderFactory.CreateSender(
            true,
            configuration,
            NullLogger.Instance,
            null
        );

        Assert.That(sender, Is.Null);
        using var protocol = chunkSender as IDisposable;
        Assert.That(chunkSender, Is.TypeOf<PacketSenderProtocol>());
        Assert.Throws<InvalidOperationException>(() =>
            SenderFactory.CreateSender(false, configuration, NullLogger.Instance, null)
        );
    }

    [Test]
    public void ReaderFactory_CreatesPacketChunkReader()
    {
        var configuration = new PacketReaderConfig
        {
            Host = "bench.example",
            Username = "qaas",
            CaptureInterface = "eth1",
            CapturePacketCount = 1,
        };

        var (reader, chunkReader) = ReaderFactory.CreateReader(
            configuration,
            NullLogger.Instance,
            null
        );

        Assert.That(reader, Is.Null);
        using var protocol = chunkReader as IDisposable;
        Assert.That(chunkReader, Is.TypeOf<PacketReaderProtocol>());
    }
}
