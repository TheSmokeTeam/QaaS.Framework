using Microsoft.Extensions.Logging;
using Moq;
using QaaS.Framework.SDK.Session.DataObjects;
using Temporalio.Converters;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

public partial class TemporalProtocolTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task DisabledLifecycleLoggingPreservesDeliveryAndActivityIdentity(bool asynchronous)
    {
        var (client, handle) = AcceptEcho("completed");
        handle.Setup(ReadResult).ReturnsAsync((IRawValue?)null);
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(LogLevel.Information)).Returns(false);
        using var protocol = CreateProtocol(client, TimeSpan.FromSeconds(2), logger.Object);
        var input = new Data<object> { Body = new byte[] { 1, 3 } };
        var (request, response) = asynchronous ? await protocol.TransactAsync(input) : protocol.Transact(input);

        Assert.That(input.MetaData, Is.Null);
        Assert.That(request.Body, Is.SameAs(input.Body));
        Assert.That(request.MetaData!.Temporal!.ActivityId, Is.EqualTo(SentStartOptions(client).Id));
        Assert.That(request.MetaData.Temporal.RunId, Is.EqualTo("completed"));
        Assert.That(response!.MetaData!.Temporal, Is.SameAs(request.MetaData.Temporal));
        Assert.That(request.Timestamp, Is.Not.Null);
        Assert.That(response.Timestamp, Is.GreaterThanOrEqualTo(request.Timestamp!.Value));
        Assert.That(
            logger.Invocations.Any(i =>
                i.Method.Name == nameof(ILogger.Log) && Equals(i.Arguments[0], LogLevel.Information)
            ),
            Is.False
        );
    }
}
