using QaaS.Framework.Protocols.ConfigurationObjects.Temporal;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.Protocols.Protocols.Factories;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class TemporalProtocolTests
{
    private static TemporalTransactorConfig Config() => new()
    {
        Endpoint = "localhost:7233",
        Namespace = "default",
        TaskQueue = "qaas",
        ActivityName = "ProcessRequest",
        ScheduleToCloseTimeoutMs = 120_000,
        S3 = new TemporalS3Config { Bucket = "payloads" },
    };

    [Test]
    public void Factory_CreatesTemporalProtocolThroughSyncContracts()
    {
        var protocol = TransactorFactory.CreateTransactor(
            Config(),
            Globals.Logger,
            TimeSpan.FromSeconds(15)
        );

        Assert.Multiple(() =>
        {
            Assert.That(protocol, Is.TypeOf<TemporalProtocol>());
            Assert.That(protocol, Is.AssignableTo<ITransactor>());
            Assert.That(protocol, Is.AssignableTo<IConnectable>());
            Assert.That(protocol.GetInputCommunicationSerializationType(), Is.Null);
            Assert.That(protocol.GetOutputCommunicationSerializationType(), Is.Null);
        });
    }

    [Test]
    public void TemporalProtocol_RequiresConnectBeforeTransact()
    {
        var protocol = new TemporalProtocol(Config(), Globals.Logger, TimeSpan.FromSeconds(15));

        Assert.Throws<InvalidOperationException>(() => protocol.Transact(new()));
    }
}
