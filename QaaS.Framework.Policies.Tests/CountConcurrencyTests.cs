namespace QaaS.Framework.Policies.Tests;

[TestFixture]
public class CountConcurrencyTests
{
    [Test]
    public void RunChain_ConcurrentCalls_AdvanceExactlyOncePerCompletedItem()
    {
        const int total = 50_000;
        var policy = new CountPolicy(total);
        for (var pass = 0; pass < 3; pass++)
        {
            policy.SetupChain();
            var proceed = 0;
            Parallel.For(0, total, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
            {
                if (policy.RunChain())
                    Interlocked.Increment(ref proceed);
            });
            Assert.That(proceed, Is.EqualTo(total - 1));
            Assert.That(policy.RunChain(), Is.False);
        }
    }
}
