using System.Collections.Immutable;
using NUnit.Framework;
using QaaS.Framework.SDK.DataSourceObjects;
using QaaS.Framework.SDK.Hooks.Generator;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.SessionDataObjects;

namespace QaaS.Framework.SDK.Tests;

[TestFixture]
public class ConcurrentDataSourceTests
{
    private sealed class Generator(Func<int, IEnumerable<Data<object>>> generate) : BaseGenerator<object>
    {
        public int Calls;

        public override IEnumerable<Data<object>> Generate(IImmutableList<SessionData> sessionDataList,
            IImmutableList<DataSource> dataSourceList) => generate(Interlocked.Increment(ref Calls));
    }

    private static DataSource Source(Generator generator, bool lazy = false) =>
        new() { Generator = generator, DataSourceList = [], Name = "orders", Lazy = lazy };

    [TestCase(true)]
    [TestCase(false)]
    public async Task Retrieve_ConcurrentReaders_ShareOnlyTheCachedGeneration(bool lazy)
    {
        const int readers = 4;
        var generator = new Generator(call =>
            Enumerable.Range(0, 512).Select(_ => new Data<object> { Body = call }));
        var source = Source(generator, lazy);
        var timeout = TimeSpan.FromSeconds(10);
        using var start = new Barrier(readers);
        var tasks = Enumerable.Range(0, readers).Select(_ => Task.Factory.StartNew(() =>
        {
            if (!start.SignalAndWait(timeout))
                throw new TimeoutException("Readers did not start together.");
            return source.Retrieve().ToArray();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        var results = await Task.WhenAll(tasks).WaitAsync(timeout);
        Assert.That(generator.Calls, Is.EqualTo(lazy ? readers : 1));
        Assert.That(results.Select(rows => rows.Length), Is.All.EqualTo(512));
        Assert.That(results.Select(rows => rows[0].Body).Distinct().Count(), Is.EqualTo(lazy ? readers : 1));
        if (!lazy)
            foreach (var rows in results)
                Assert.That(rows[^1], Is.SameAs(results[0][^1]));
    }

    [Test]
    public void Retrieve_FailedEnumerationDoesNotCacheThePartialListOrChangeRecordEquality()
    {
        static IEnumerable<Data<object>> Generate(int call)
        {
            yield return new Data<object> { Body = call };
            if (call == 1)
                throw new InvalidDataException("incomplete");
        }

        var generator = new Generator(Generate);
        var source = Source(generator);
        var copy = source with { };
        Assert.Throws<InvalidDataException>(() => source.Retrieve());
        Assert.That(source, Is.EqualTo(copy));
        var retry = source.Retrieve();
        Assert.That(retry.Single().Body, Is.EqualTo(2));
        Assert.That(source.Retrieve(), Is.SameAs(retry));
        Assert.That(copy.Retrieve().Single().Body, Is.EqualTo(3));
        Assert.That((source with { }).Retrieve(), Is.SameAs(retry));
    }

    [Test]
    public void Retrieve_NestedSourcesCacheTheirOwnResults()
    {
        var upstream = new Generator(call => [new Data<object> { Body = call }]);
        var inner = Source(upstream);
        var outer = Source(new Generator(_ => inner.Retrieve()));
        Assert.That(outer.Retrieve().Single(), Is.SameAs(inner.Retrieve().Single()));
        Assert.That(upstream.Calls, Is.EqualTo(1));
    }
}
