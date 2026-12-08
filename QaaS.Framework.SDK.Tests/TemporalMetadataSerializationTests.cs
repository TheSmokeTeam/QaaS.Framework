using System.Text.Json;
using QaaS.Framework.SDK.Session.MetaDataObjects;

namespace QaaS.Framework.SDK.Tests;

[TestFixture]
public class TemporalMetadataSerializationTests
{
    [Test]
    public void TemporalMetadata_SerializesActivityAndOptionalRunIds()
    {
        var metadata = new MetaData
        {
            Temporal = new Temporal
            {
                ActivityId = "activity-123",
                RunId = "run-456",
            },
        };

        var json = JsonSerializer.Serialize(metadata);

        Assert.That(json, Does.Contain("\"Temporal\""));
        Assert.That(json, Does.Contain("\"ActivityId\":\"activity-123\""));
        Assert.That(json, Does.Contain("\"RunId\":\"run-456\""));
    }
}
