using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.Protocols.Utils.PacketUtils;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class PacketSenderTests
{
    [TestCase(null, null, null)]
    [TestCase(10, null, 10L)]
    [TestCase(null, 2, 20L)]
    [TestCase(5, 2, 5L)]
    [TestCase(25, 2, 20L)]
    [TestCase(null, int.MaxValue, 21474836470L)]
    public void ReplayLimit_UsesTheFirstStopCondition(int? count, int? seconds, long? expected)
    {
        var config = new PacketSenderConfig
        {
            ReplayRatePacketsPerSecond = 10,
            ReplayPacketCount = count,
            ReplayDurationSeconds = seconds,
        };

        using var sender = new PacketSenderProtocol(config, NullLogger.Instance);
        Assert.That(sender.RemainingItems, Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase(5)]
    public void RecordedTimingUsesThePacketCapWithoutAssumingAFixedRate(int? count)
    {
        var config = new PacketSenderConfig
        {
            ReplayPacketCount = count,
            ReplayDurationSeconds = 2,
        };
        using var sender = new PacketSenderProtocol(config, NullLogger.Instance);
        Assert.That(sender.RemainingItems, Is.EqualTo(count));
    }

    [TestCase("Successful packets: 4\nFailed packets: 0\nTruncated packets: 0", 4, false, 4)]
    [TestCase("Successful packets: 2\nFailed packets: 0\nTruncated packets: 0", 4, true, 2)]
    public void Replay_ReportsOnlyConfirmedFrames(
        string output,
        int expected,
        bool timed,
        int sent
    ) =>
        Assert.That(PacketSenderProtocol.ConfirmedCount(output, expected, timed), Is.EqualTo(sent));

    [TestCase("")]
    [TestCase("Successful packets: 2\nFailed packets: 1\nTruncated packets: 0")]
    [TestCase("Successful packets: 3\nFailed packets: 0\nTruncated packets: 1")]
    [TestCase("Successful packets: 2\nFailed packets: 0\nTruncated packets: 0")]
    public void Replay_RejectsUnconfirmedOrFailedFrames(string output) =>
        Assert.Throws<IOException>(() => PacketSenderProtocol.ConfirmedCount(output, 3, false));

    private static Data<object> Frame(int length = 60) => new() { Body = new byte[length] };

    private sealed class TestClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Milliseconds;
    }

    private static PacketTestCommand Replay(int count, int status = 0, Action? onExit = null) =>
        new(new MemoryStream([(byte)'P']))
        {
            Exit = () =>
            {
                onExit?.Invoke();
                return (
                    $"Successful packets: {count}\nFailed packets: 0\nTruncated packets: 0",
                    "",
                    status
                );
            },
        };

    [TestCase(1, 1, 0, 900, 1900)]
    [TestCase(5, 2, 0, 100, 2500)]
    [TestCase(2, 2, 800, 800, 1600)]
    [TestCase(2, 2, 0, 2500, 3000)]
    [TestCase(2, null, 500, 800, 1300)]
    [TestCase(2, null, 0, 800, 800)]
    public void Pacing_CreditsElapsedTimeWithoutCatchingUp(
        int count,
        int? rate,
        int pause,
        int confirmation,
        int next
    )
    {
        var clock = new TestClock();
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { ReplayRatePacketsPerSecond = rate, BurstPauseMs = pause },
            NullLogger.Instance
        )
        {
            Clock = clock,
        };
        sender.SendBurst(Enumerable.Repeat(Frame(), count), default, _ =>
            Replay(count, onExit: () => clock.Milliseconds = confirmation)
        );
        Assert.That(
            sender.NextBurstDelay,
            Is.EqualTo(TimeSpan.FromMilliseconds(next - confirmation))
        );
        clock.Milliseconds = next + 100;
        Assert.That(sender.NextBurstDelay, Is.EqualTo(TimeSpan.Zero));
        sender.SendBurst([Frame()], default, _ => Replay(1));
        Assert.That(
            sender.NextBurstDelay,
            Is.EqualTo(
                TimeSpan.FromMilliseconds(Math.Max(pause, rate.HasValue ? 1000 / rate.Value : 0))
            )
        );
    }

    [Test]
    public void Send_PreDispatchExpiryIsTerminalWithoutStartingAnotherTool()
    {
        var clock = new TestClock();
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { ReplayDurationSeconds = 1, ReplayRatePacketsPerSecond = 2 },
            NullLogger.Instance
        )
        {
            Clock = clock,
        };
        sender.SendBurst([Frame()], default, _ =>
            Replay(1, onExit: () => clock.Milliseconds = 600)
        );
        Assert.That(
            sender.SendBurst([Frame()], default, _ =>
                throw new AssertionException("Staged after deadline")
            ),
            Is.Empty
        );
        Assert.That(sender.RemainingItems, Is.Zero);
    }

    [Test]
    public void Send_DelayedSuccessfulExitStillRequiresAllDispatchedPackets()
    {
        var clock = new TestClock();
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { ReplayDurationSeconds = 1 },
            NullLogger.Instance
        )
        {
            Clock = clock,
        };
        Assert.Throws<IOException>(() =>
            sender.SendBurst([Frame(), Frame()], default, _ =>
                Replay(1, onExit: () => clock.Milliseconds = 1500)
            )
        );
    }

    [Test]
    public void Send_OnlyConfirmedCutoffCanReturnAShortPrefix()
    {
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { ReplayDurationSeconds = 1 },
            NullLogger.Instance
        );
        var sent = sender.SendBurst([Frame(), Frame()], default, _ => Replay(1, 124));
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(sender.RemainingItems, Is.Zero);
    }

    [TestCase("", 124)]
    [TestCase("Successful packets: 0\nFailed packets: 0\nTruncated packets: 0", 1)]
    [TestCase(
        "Successful packets: 1\nSuccessful packets: 0\nFailed packets: 0\nTruncated packets: 0",
        124
    )]
    public void Send_MissingOrConflictingCountersAndToolErrorsFail(string text, int status)
    {
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { ReplayDurationSeconds = 1 },
            NullLogger.Instance
        );
        Assert.Throws<IOException>(() =>
            sender.SendBurst([Frame()], default, _ => new PacketTestCommand(
                new MemoryStream([(byte)'P'])
            )
            {
                Exit = () => (text, "", status),
            })
        );
    }

    [Test]
    public void Send_ShortEthernetSnapshotFailsBeforeStaging()
    {
        var bytes = PacketPcapCodecTests.WriteCapture([Frame(13)]);
        using var stream = new MemoryStream(bytes);
        var snapshot = PacketPcapCodec.Read(stream).Single();
        using var sender = new PacketSenderProtocol(new PacketSenderConfig(), NullLogger.Instance);
        Assert.Throws<InvalidDataException>(() =>
            sender.SendBurst([snapshot], default, _ =>
                throw new AssertionException("Unexpected staging")
            )
        );
    }

    [Test]
    public void Send_FiveFrameLimitDoesNotReadASixthItem()
    {
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { ReplayPacketCount = 5 },
            NullLogger.Instance
        );
        sender.SendBurst([Frame(), Frame(), Frame()], default, _ => Replay(3));
        Assert.That(sender.RemainingItems, Is.EqualTo(2));
        IEnumerable<Data<object>> Tail()
        {
            yield return Frame();
            yield return Frame();
            throw new AssertionException("Read past cap");
        }
        Assert.That(sender.SendBurst(Tail(), default, _ => Replay(2)), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Send_QueuedWorkerCanCancelWithoutSpendingTheActiveBurstBudget()
    {
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { ReplayPacketCount = 1 },
            NullLogger.Instance
        );
        using var confirming = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var active = Task.Run(() =>
            sender.SendBurst([Frame()], default, _ =>
                Replay(1, onExit: () =>
                {
                    confirming.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5)))
                        throw new TimeoutException("Active replay was never released.");
                })
            )
        );
        try
        {
            Assert.That(confirming.Wait(TimeSpan.FromSeconds(5)), Is.True);
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            Assert.Throws<OperationCanceledException>(() =>
                sender.SendBurst([Frame()], stop.Token, _ =>
                    throw new AssertionException("A second worker started a simultaneous burst.")
                )
            );
        }
        finally
        {
            release.Set();
            await active;
        }

        Assert.That(sender.RemainingItems, Is.Zero);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.That(sender.SendBurst([Frame()], deadline.Token, _ => Replay(1)), Is.Empty);
    }

    [Test]
    public void Send_FailedStagingReleasesTheSenderForAnotherWorker()
    {
        using var sender = new PacketSenderProtocol(new PacketSenderConfig(), NullLogger.Instance);
        Assert.Throws<IOException>(() =>
            sender.SendBurst([Frame()], default, _ => throw new IOException("Cannot start replay"))
        );
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.That(
            sender.SendBurst([Frame()], deadline.Token, _ => Replay(1)),
            Has.Count.EqualTo(1)
        );
    }

    [Test]
    public void Send_CancelDuringPacingClosesTheStagedCommand()
    {
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { BurstPauseMs = 5000 },
            NullLogger.Instance
        );
        sender.SendBurst([Frame()], default, _ => Replay(1));
        using var stop = new CancellationTokenSource();
        var command = Replay(1);
        Assert.Throws<OperationCanceledException>(() => sender.SendBurst([Frame()], stop.Token, _ =>
            {
                stop.CancelAfter(80);
                return command;
            }));
        Assert.That(command.Disposed, Is.True);
    }

    [Test]
    public void RecordedReplay_ExcludesFramesAtAndAfterDeadline()
    {
        using var sender = new PacketSenderProtocol(
            new PacketSenderConfig { ReplayDurationSeconds = 2, CommandTimeoutSeconds = 3 },
            NullLogger.Instance
        );
        var frames = new[] { 0, 500, 2000, 2500 }.Select(ms =>
            Frame() with
            {
                MetaData = new()
                {
                    Packet = new() { TimestampUtc = DateTime.UnixEpoch.AddMilliseconds(ms) },
                },
            }
        );
        var command = Replay(2);

        var confirmed = sender.SendBurst(frames, default, _ => command);

        var staged = ((MemoryStream)command.Input).ToArray();
        Assert.That(staged.AsSpan().EndsWith("2000 2\n"u8), Is.True);
        Assert.That(command.FinishTimeout, Is.EqualTo(TimeSpan.FromMilliseconds(3500)));
        Assert.That(confirmed, Has.Count.EqualTo(2));
    }
}
