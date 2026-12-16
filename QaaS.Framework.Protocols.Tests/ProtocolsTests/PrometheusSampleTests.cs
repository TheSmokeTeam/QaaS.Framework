using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Protocols.ConfigurationObjects.Prometheus;
using QaaS.Framework.Protocols.Protocols;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class PrometheusSampleTests
{
    private sealed class Series(string times, bool fractional = false) : PrometheusProtocol(
        new PrometheusFetcherConfig { Url = "http://localhost", Expression = "test", AllowFractionalTimestamps = fractional },
        NullLogger.Instance)
    {
        protected override string HttpGetResultBodyAsString(string queryRequestUri) =>
            """{"Status":"success","Data":{"ResultType":"matrix","Result":[{"Metric":{"series":"a"},"Values":["""
            + times + "]}]}}";
    }

    [Test]
    public void Collect_MixedEpochFormats_PreservesStableSortingAndTimestamps()
    {
        var series = new Series("""[5,"late"],["2","first"],[-1,"negative"],[2,"second"]""");
        var rows = series.Collect(DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(1)).ToArray();
        Assert.That(rows.Select(row => ((JsonObject)row.Body!)["value"]!.ToString()),
            Is.EqualTo(new[] { "negative", "first", "second", "late" }));
        Assert.That(rows[0].Timestamp, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(-1).DateTime));
        Assert.That(rows.All(r => r.Timestamp?.Kind == DateTimeKind.Unspecified), Is.True);
    }

    [TestCase("0.5")]
    [TestCase("1e2")]
    [TestCase("\"x\"")]
    public void Collect_InvalidEpoch_StillFailsDuringEnumeration(string epoch)
    {
        var series = new Series("[" + epoch + ",\"value\"]");
        var results = series.Collect(DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(1));
        Assert.Throws<ArgumentException>(() => results.ToList());
    }

    [Test]
    public void Collect_FractionalSamplesPreserveOrderAndPrecisionOnlyWhenEnabled()
    {
        Assert.That(new PrometheusFetcherConfig().AllowFractionalTimestamps, Is.False);
        var series = new Series(
            """[1738368000.123,"a"],[-0.005,"b"],[1738368000.123,"c"],[1738368000,"d"]""",
            fractional: true);
        var rows = series.Collect(DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(1)).ToArray();
        Assert.That(rows.Select(row => ((JsonObject)row.Body!)["value"]!.ToString()),
            Is.EqualTo(new[] { "b", "d", "a", "c" }));
        Assert.That(rows[0].Timestamp, Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(-5).DateTime));
        Assert.That(rows[2].Timestamp, Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1738368000123).DateTime));
        Assert.That(rows.All(r => r.Timestamp?.Kind == DateTimeKind.Unspecified), Is.True);
    }

    [TestCase("0.000000100", 1L)]
    [TestCase("-0.0000001", -1L)]
    [TestCase("-62135596800.0", -621355968000000000L)]
    [TestCase("253402300799.9999999", 2534023007999999999L)]
    public void Collect_FractionalSamplesKeepTicks(string epoch, long ticks)
    {
        var sample = new Series("[" + epoch + ",\"x\"]", fractional: true)
            .Collect(DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1)).Single();
        Assert.That(sample.Timestamp, Is.EqualTo(DateTimeOffset.UnixEpoch.AddTicks(ticks).DateTime));
    }

    [TestCase("1e50")]
    [TestCase("0.00000000000000000000000000001")]
    [TestCase("-62135596800.0000001")]
    [TestCase("253402300800.0")]
    [TestCase("0.00000001")]
    [TestCase("\"bad\"")]
    public void Collect_FractionalModeRejectsInvalidOrUnrepresentableSamples(string epoch)
    {
        var data = new Series("[" + epoch + ",\"x\"]", fractional: true);
        var results = data.Collect(DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(1));
        Assert.Throws<ArgumentException>(() => results.ToList());
    }
}
