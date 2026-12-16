using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Policies.ConfigurationObjects;
using QaaS.Framework.Policies.Extentions.Stopwatch;

namespace QaaS.Framework.Policies.Tests;

[TestFixture]
public class BurstLoadBalancePolicyTests
{
    private sealed class Clock(IEnumerable<double> samples) : IHighResolutionTimer
    {
        private readonly Queue<double> _samples = new(samples);

        internal int Starts { get; private set; }
        internal int Remaining => _samples.Count;
        public void Restart() => Starts++;
        public long ElapsedMilliseconds => throw new AssertionException("Lost fractional time.");
        public double ElapsedTotalMilliseconds => _samples.Dequeue();
    }

    [Test]
    public void Builder_UsesExistingPolicyUnlessABurstIsRequested()
    {
        var builder = new PolicyBuilder().WithLoadBalance(new LoadBalancePolicyConfig { Rate = 10 });
        Assert.That(builder.Build(), Is.TypeOf<LoadBalancePolicy>());

        var configured = builder.WithLoadBalance(new LoadBalancePolicyConfig { Rate = 10, MaxBurstSize = 3 });
        Assert.That(configured.Clone().Build(), Is.TypeOf<BurstLoadBalancePolicy>());
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void BurstSize_MustBePositive(int size)
    {
        var config = new LoadBalancePolicyConfig { Rate = 10, MaxBurstSize = size };
        Assert.That(Validator.TryValidateObject(config, new ValidationContext(config), null, true), Is.False);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PolicyBuilder().WithLoadBalance(config).Build());
    }

    [TestCase(double.NaN, 1000)]
    [TestCase(double.PositiveInfinity, 1000)]
    [TestCase(0.5, 1000)]
    [TestCase(1, 0)]
    public void InvalidRateOrInterval_RejectsUnusableSchedules(double rate, int interval)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BurstLoadBalancePolicy(rate, (ulong)interval, 1));
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(8)]
    [TestCase(32)]
    [TestCase(64)]
    [TestCase(128)]
    public void LongPause_AllowsAtMostTheConfiguredBurst(int size)
    {
        const double period = 1d / 128;
        var clock = new Clock(Enumerable.Repeat(100d, size + 1).Append(100 + period));
        var policy = new BurstLoadBalancePolicy(128000, 1000, size, clock);
        policy.SetupChain();

        for (var i = 0; i < size; i++)
            Assert.That(policy.RunChain(), Is.True);

        Assert.That(clock.Remaining, Is.EqualTo(2));
        Assert.That(policy.RunChain(), Is.True);
        Assert.That(clock.Remaining, Is.Zero);
        Assert.That(clock.Starts, Is.EqualTo(1));
    }

    [Test]
    public void FractionalSlots_KeepTheirOriginalDeadlinesUntilSetupRestartsTheSchedule()
    {
        // Each slot is 0.25 ms. A late first return must not move the second to 0.625 ms.
        var clock = new Clock([0.125, 0.375, 0.375, 0.5, 0.625, 0.75, 0.125, 0.25]);
        var policy = new BurstLoadBalancePolicy(2000, 500, 2, clock);

        Assert.That(policy.RunChain(), Is.True);
        Assert.That(policy.RunChain(), Is.True);
        Assert.That(policy.RunChain(), Is.True);
        Assert.That(clock.Remaining, Is.EqualTo(2));
        policy.SetupChain();
        Assert.That(policy.RunChain(), Is.True);
        Assert.That(clock.Remaining, Is.Zero);
        Assert.That(clock.Starts, Is.EqualTo(2));
    }

    [Test]
    public void CountPolicy_StopsBeforeWaitingForAnotherSlot()
    {
        var clock = new Clock([2]);
        var chain = new BurstLoadBalancePolicy(1000, 1000, 3, clock).Add(new CountPolicy(2));
        chain.SetupChain();

        Assert.That(chain.RunChain(), Is.True);
        Assert.That(chain.RunChain(), Is.False);
        Assert.That(clock.Remaining, Is.Zero);
    }
}
