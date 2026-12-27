using Microsoft.Extensions.Logging.Abstractions;
using QaaS.Framework.Protocols.ConfigurationObjects.Packet;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class PacketReaderTests
{
    private static PacketReaderProtocol Reader() =>
        new(new PacketReaderConfig { CommandTimeoutSeconds = 1 }, NullLogger.Instance);

    private static byte[] Capture() =>
        PacketPcapCodecTests.WriteCapture([
            new Data<object> { Body = new byte[] { 1 } },
            new Data<object> { Body = new byte[] { 2 } },
        ]);

    [TestCase(0)]
    [TestCase(23)]
    [TestCase(24)]
    public void Startup_BadHeaderOrEarlyEofInterruptsALivePeer(int size)
    {
        using var reader = Reader();
        var command = new PacketTestCommand(new MemoryStream(new byte[size]))
        {
            Exit = () => throw new AssertionException("Unexpected wait for peer"),
        };
        Assert.Throws<InvalidDataException>(() => reader.StartCapture(command, default));
        Assert.That(command.Interrupted, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Startup_ImmediateFailureIncludesToolDiagnostic(bool header)
    {
        using var reader = Reader();
        var command = new PacketTestCommand(new MemoryStream(header ? Capture() : []))
        {
            Active = false,
            Exit = () => ("", "invalid BPF", 2),
        };
        var error = Assert.Throws<IOException>(() => reader.StartCapture(command, default));
        Assert.That(error!.Message, Does.Contain("invalid BPF"));
    }

    [Test]
    public void Read_FirstRecordIsVisibleBeforeEofAndEarlyDisposalStopsCapture()
    {
        using var reader = Reader();
        var stream = new MemoryStream(Capture());
        var command = new PacketTestCommand(stream)
        {
            Exit = () => throw new AssertionException("Unexpected wait for EOF"),
        };
        reader.StartCapture(command, default);
        Assert.That(stream.Position, Is.EqualTo(24));
        using (var frames = reader.ReadChunk(TimeSpan.FromSeconds(1)).GetEnumerator())
        {
            Assert.That(frames.MoveNext(), Is.True);
            Assert.That(stream.Position, Is.EqualTo(41));
            Assert.That(command.Disposed, Is.False);
        }
        Assert.That(command.Disposed, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Read_ChecksExitEvenAfterDeliveringAllFrames(bool networkLoss)
    {
        using var reader = Reader();
        var command = new PacketTestCommand(new MemoryStream(Capture()))
        {
            Exit = () =>
                networkLoss ? throw new IOException("connection lost") : ("", "capture failed", 1),
        };
        reader.StartCapture(command, default);
        using var frames = reader.ReadChunk(TimeSpan.FromSeconds(1)).GetEnumerator();
        Assert.That(frames.MoveNext(), Is.True);
        Assert.That(frames.MoveNext(), Is.True);
        Assert.Throws<IOException>(() => frames.MoveNext());
        Assert.That(command.Disposed, Is.True);
    }

    private sealed class DelayedPipe(byte[] bytes, Action delay, int readSize = 16)
        : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override int Read(Span<byte> buffer)
        {
            if (Position >= 24 && buffer.Length == readSize)
                delay();
            return base.Read(buffer);
        }
    }

    [Test]
    public void Read_EachCompleteFrameGetsANewIdleWindow()
    {
        using var reader = Reader();
        var command = new PacketTestCommand(new DelayedPipe(Capture(), () => Thread.Sleep(90)));
        reader.StartCapture(command, default);
        Assert.That(reader.ReadChunk(TimeSpan.FromMilliseconds(220)).Count(), Is.EqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Read_InterruptsPartialRecordOnTimeoutOrCancellation(bool cancel)
    {
        using var reader = Reader();
        using var blocked = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();
        var stream = new DelayedPipe(
            Capture(),
            () =>
            {
                if (cancel)
                    stop.Cancel();
                if (!blocked.Wait(TimeSpan.FromSeconds(2)))
                    Assert.Fail("Read did not unblock");
            },
            readSize: 1
        );
        var command = new PacketTestCommand(stream) { OnInterrupt = blocked.Set };
        reader.StartCapture(command, default);
        Assert.Throws(cancel ? typeof(OperationCanceledException) : typeof(TimeoutException), () =>
            reader.ReadChunk(TimeSpan.FromMilliseconds(75), stop.Token).ToArray()
        );
        Assert.That(command.Interrupted, Is.True);
        Assert.That(command.Disposed, Is.True);
    }

    private sealed class OpenPipe(byte[] bytes, ManualResetEventSlim interrupted)
        : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override int Read(Span<byte> buffer)
        {
            if (Position == Length && !interrupted.Wait(TimeSpan.FromSeconds(2)))
                Assert.Fail("Reader left the capture running.");
            return base.Read(buffer);
        }
    }

    [TestCase(24, 0)]
    [TestCase(41, 1)]
    [TestCase(58, 2)]
    public void Read_IdleAtRecordBoundaryStopsCaptureAndReturnsCompleteFrames(int bytes, int count)
    {
        using var reader = Reader();
        using var interrupted = new ManualResetEventSlim();
        var command = new PacketTestCommand(new OpenPipe(Capture()[..bytes], interrupted))
        {
            OnInterrupt = interrupted.Set,
            Exit = () => throw new AssertionException("Unexpected wait for interrupted tool"),
        };
        reader.StartCapture(command, default);
        Assert.That(reader.ReadChunk(TimeSpan.FromMilliseconds(75)).Count(), Is.EqualTo(count));
        Assert.That(((MemoryStream)command.Input).ToArray(), Is.EqualTo("\n"u8.ToArray()));
        Assert.That(command.Interrupted, Is.True);
        Assert.That(command.Disposed, Is.True);
    }

    [Test]
    public void Read_IdleDeadlinePreservesAnAlreadyReportedFailure()
    {
        using var reader = Reader();
        using var interrupted = new ManualResetEventSlim();
        var command = new PacketTestCommand(new OpenPipe(Capture()[..24], interrupted))
        {
            OnInterrupt = interrupted.Set,
            Exit = () => ("", "interface disconnected", 2),
        };
        reader.StartCapture(command, default);
        command.Active = false;
        var error = Assert.Throws<IOException>(() =>
            reader.ReadChunk(TimeSpan.FromMilliseconds(75)).ToArray()
        );
        Assert.That(error!.Message, Does.Contain("interface disconnected"));
        Assert.That(command.Disposed, Is.True);
    }

    [Test]
    public void Read_CancellationBetweenFramesIsNotIdleCompletion()
    {
        using var reader = Reader();
        using var stop = new CancellationTokenSource();
        var command = new PacketTestCommand(new DelayedPipe(Capture()[..24], stop.Cancel));
        reader.StartCapture(command, default);
        Assert.Throws<OperationCanceledException>(() =>
            reader.ReadChunk(TimeSpan.FromSeconds(1), stop.Token).ToArray()
        );
        Assert.That(command.Interrupted, Is.True);
        Assert.That(command.Disposed, Is.True);
    }

    [TestCase(25)]
    [TestCase(40)]
    public void Read_TimeoutInRecordHeaderOrBodyIsStillAnError(int bytes)
    {
        using var reader = Reader();
        using var interrupted = new ManualResetEventSlim();
        var command = new PacketTestCommand(new OpenPipe(Capture()[..bytes], interrupted))
        {
            OnInterrupt = interrupted.Set,
        };
        reader.StartCapture(command, default);
        Assert.Throws<TimeoutException>(() =>
            reader.ReadChunk(TimeSpan.FromMilliseconds(75)).ToArray()
        );
        Assert.That(command.Disposed, Is.True);
    }

    [Test]
    public void Read_PolicyStopAfterToolFailurePreservesExitAndClosesCapture()
    {
        using var reader = Reader();
        var command = new PacketTestCommand(new MemoryStream(Capture()))
        {
            Exit = () => ("", "capture interface disappeared", 2),
        };
        reader.StartCapture(command, default);
        var frames = reader.ReadChunk(TimeSpan.FromSeconds(1)).GetEnumerator();
        Assert.That(frames.MoveNext(), Is.True);
        command.Active = false;
        var error = Assert.Throws<IOException>(frames.Dispose);
        Assert.That(error!.Message, Does.Contain("capture interface disappeared"));
        Assert.That(command.Disposed, Is.True);
    }
}
