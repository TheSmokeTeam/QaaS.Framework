using System.Collections.Concurrent;
using QaaS.Framework.SDK.Session.CommunicationDataObjects;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.SDK.Tests;

[TestFixture]
public class RunningHistoryTests
{
    private static DetailedData<int> Row(int index) => new() { Body = index };

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(32)]
    [TestCase(8193)]
    public void GetData_DrainsNotificationsButReplaysHistoryForSubsequentReaders(int size)
    {
        var stream = new RunningCommunicationData<int>();
        for (var i = 0; i < size; i++)
        {
            stream.Data.Add(Row(-1));
            stream.Queue.Enqueue(Row(i));
        }
        stream.Data.CompleteAdding();
        foreach (var read in new[] { stream.GetData(), stream.GetData() })
            Assert.That(read.Select(item => item.Body), Is.EqualTo(Enumerable.Range(0, size)));
        Assert.That(stream.Data.Count, Is.Zero);
        Assert.That(stream.Queue.Count, Is.EqualTo(size));
    }

    [Test]
    public void GetData_SkipsNullSignalsAndNullRowsAndPreservesTheUnsignalledTail()
    {
        var stream = new RunningCommunicationData<int>();
        stream.Data.Add(null);
        stream.Queue.Enqueue(null);
        stream.Queue.Enqueue(Row(1));
        stream.Data.Add(Row(-1));
        stream.Data.Add(Row(-2));
        using var iterator = stream.GetData().GetEnumerator();
        Assert.That(iterator.MoveNext(), Is.True);
        Assert.That(iterator.Current.Body, Is.EqualTo(1));
        stream.Queue.Enqueue(Row(2));
        stream.Queue.Enqueue(null);
        stream.Data.CompleteAdding();
        Assert.That(iterator.MoveNext(), Is.True);
        Assert.That(iterator.Current.Body, Is.EqualTo(2));
        stream.Queue.Enqueue(Row(3));
        Assert.That(iterator.MoveNext(), Is.True);
        Assert.That(iterator.Current.Body, Is.EqualTo(3));
        Assert.That(iterator.MoveNext(), Is.False);
    }

    [Test]
    public async Task GetData_IsLazyAndPropagatesCancellationWithNoPendingRows()
    {
        var stream = new RunningCommunicationData<int>();
        using var iterator = stream.GetData().GetEnumerator();
        var waiting = Task.Run(iterator.MoveNext);
        await stream.DataCancellationTokenSource.CancelAsync();
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Test]
    public async Task GetData_EachReaderObservesTheCompleteHistoryWhenNotificationsAreShared()
    {
        var stream = new RunningCommunicationData<int>();
        var readers = Enumerable.Range(0, 3)
            .Select(_ => Task.Run(() => stream.GetData().Select(item => item.Body).ToArray()))
            .ToArray();
        const int count = 1024;
        for (var i = 0; i < count; i++)
        {
            var row = Row(i);
            stream.Data.Add(row);
            stream.Queue.Enqueue(row);
        }
        stream.Data.CompleteAdding();
        foreach (var result in await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(10)))
            Assert.That(result, Is.EqualTo(Enumerable.Range(0, count)));
    }

    [Test]
    public void GetData_CompletedReplayStillObservesDirectEnqueuesAtTheNextNotification()
    {
        var stream = new RunningCommunicationData<int>();
        using var signals = stream.Data;
        using var cancellation = stream.DataCancellationTokenSource;
        for (var i = 0; i < 7; i++)
            stream.Record(Row(i));
        signals.CompleteAdding();

        using var reader = stream.GetData().GetEnumerator();
        Assert.That(reader.MoveNext(), Is.True);
        Assert.That(reader.Current.Body, Is.Zero);
        Assert.That(signals.Count, Is.EqualTo(6));

        // Access through a record copy also exposes the shared history.
        var copy = stream with { Name = "copy" };
        copy.Queue.Enqueue(Row(7));
        for (var i = 1; i <= 7; i++)
        {
            Assert.That(reader.MoveNext(), Is.True);
            Assert.That(reader.Current.Body, Is.EqualTo(i));
        }

        Assert.That(signals.Count, Is.EqualTo(5));
        Assert.That(reader.MoveNext(), Is.False);
        Assert.That(signals.Count, Is.Zero);
    }

    [Test]
    public void GetData_CompletedReplayStillHonorsCancellationWhileDrainingSignals()
    {
        var stream = new RunningCommunicationData<int>();
        using var signals = stream.Data;
        using var cancellation = stream.DataCancellationTokenSource;
        stream.Record(Row(0));
        stream.Record(Row(1));
        signals.CompleteAdding();

        using var reader = stream.GetData().GetEnumerator();
        Assert.That(reader.MoveNext(), Is.True);
        Assert.That(reader.MoveNext(), Is.True);
        Assert.That(signals.Count, Is.EqualTo(1));
        cancellation.Cancel();

        Assert.Catch<OperationCanceledException>(() => reader.MoveNext());
        Assert.That(signals.Count, Is.EqualTo(1));
    }

    [Test]
    public void Record_CanSwitchToCallerControlledQueueWithoutDroppingSignals()
    {
        var stream = new RunningCommunicationData<int>();
        stream.Record(Row(0));
        using var reader = stream.GetData().GetEnumerator();
        Assert.That(reader.MoveNext(), Is.True);
        Assert.That(reader.Current.Body, Is.Zero);

        stream.Record(Row(1));
        Assert.That(reader.MoveNext(), Is.True);
        Assert.That(reader.Current.Body, Is.EqualTo(1));
        var raw = stream.Queue;
        stream.Data.Add(Row(-1));
        raw.Enqueue(Row(2));
        stream.Record(null);
        stream.Record(Row(3));
        stream.Data.CompleteAdding();
        var rest = new List<int>();
        while (reader.MoveNext())
            rest.Add(reader.Current.Body);
        Assert.That(rest, Is.EqualTo(new[] { 2, 3 }));
        Assert.That(stream.GetData().Select(row => row.Body), Is.EqualTo(Enumerable.Range(0, 4)));
        Assert.That(raw.Count, Is.EqualTo(5));
        Assert.Throws<InvalidOperationException>(() => stream.Record(Row(4)));
        Assert.That(raw.Count, Is.EqualTo(5));
    }

    [Test]
    public void Record_SupportsLateReadersAndPartialEnumerationAcrossACopy()
    {
        var stream = new RunningCommunicationData<int>();
        var copy = stream with { Name = "Alias" };
        stream.Record(Row(1));
        using (var reader = copy.GetData().GetEnumerator())
        {
            Assert.That(reader.MoveNext(), Is.True);
            Assert.That(reader.Current.Body, Is.EqualTo(1));
            stream.Record(Row(2));
        }
        using var next = stream.GetData().GetEnumerator();
        Assert.That(next.MoveNext(), Is.True);
        copy.Record(Row(3));
        copy.Data.CompleteAdding();
        var tail = new List<int> { next.Current.Body };
        while (next.MoveNext())
            tail.Add(next.Current.Body);
        Assert.That(tail, Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(copy.GetData().Select(row => row.Body), Is.EqualTo(tail));
    }

    [Test]
    public async Task GetData_LateReaderAdvancesAcrossAnUnsignalledBacklog()
    {
        var stream = new RunningCommunicationData<int>();
        stream.Record(Row(1));
        Assert.That(stream.Data.TryTake(out _), Is.True);
        stream.Record(null);
        using var read = stream.GetData().GetEnumerator();
        stream.DataCancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(10));
        var next = Task.Run(read.MoveNext);
        // The null notification is consumed only after the live reader subscribes.
        Assert.That(SpinWait.SpinUntil(() => stream.Data.Count == 0, TimeSpan.FromSeconds(5)), Is.True);
        for (var i = 0; i < 1024; i++)
            stream.Record(null);
        stream.Data.Add(Row(-1));
        Assert.That(await next.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(read.Current.Body, Is.EqualTo(1));

        stream.Record(Row(2));
        stream.Data.CompleteAdding();
        Assert.That(read.MoveNext(), Is.True);
        Assert.That(read.Current.Body, Is.EqualTo(2));
        Assert.That(read.MoveNext(), Is.False);
    }

    [Test]
    public async Task Record_LiveReaderCanRespondBeforeTheNextRecordOrCompletion()
    {
        var stream = new RunningCommunicationData<int>();
        using var replies = new BlockingCollection<int>();
        var reader = Task.Factory.StartNew(() =>
        {
            foreach (var row in stream.GetData())
                replies.Add(row.Body);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            for (var i = 0; i < 512; i++)
            {
                stream.Record(Row(i));
                if (!replies.TryTake(out var reply, TimeSpan.FromSeconds(5)))
                    Assert.Fail($"Reader waiting for a second notification after record {i}.");
                Assert.That(reply, Is.EqualTo(i));
            }
        }
        finally
        {
            stream.Data.CompleteAdding();
            await reader.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.That(replies.Count, Is.Zero);
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(257)]
    [TestCase(8193)]
    public void CompleteRecording_LateAccessKeepsEverySignalAndQueueEntry(int count)
    {
        var stream = new RunningCommunicationData<int>();
        var copy = stream with { Name = "copy" };
        var rows = Enumerable.Range(0, count).Select(i => i % 5 == 1 ? null : Row(i)).ToArray();
        foreach (var item in rows)
            stream.Record(item);
        copy.CompleteRecording();
        stream.CompleteRecording();

        Assert.Throws<InvalidOperationException>(() => stream.Record(Row(-1)));
        using var signals = copy.Data;
        using var cancellation = stream.DataCancellationTokenSource;
        Assert.That(signals, Is.SameAs(stream.Data));
        Assert.That(signals.IsAddingCompleted, Is.True);
        Assert.That(signals.Count, Is.EqualTo(count));
        Assert.That(signals, Is.EqualTo(rows));
        Assert.That(stream.GetData(), Is.EqualTo(rows.Where(item => item != null)));
        Assert.That(signals.IsCompleted, Is.True);
        Assert.That(copy.Queue, Is.SameAs(stream.Queue));
        Assert.That(copy.Queue, Is.EqualTo(rows));
        if (count > 0)
            Assert.That(copy.Queue.First(), Is.SameAs(rows[0]));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Record_FirstAccessToEitherCollectionPreservesIndependentChanges(bool queueFirst)
    {
        var stream = new RunningCommunicationData<int>();
        var copy = stream with { Name = "observer" };
        stream.Record(Row(0));
        stream.Record(Row(1));
        if (queueFirst)
        {
            copy.Queue.Clear();
            copy.Queue.Enqueue(Row(2));
            Assert.That(stream.Data, Is.EqualTo(new[] { Row(0), Row(1) }));
        }
        else
        {
            Assert.That(copy.Data.TryTake(out var signal), Is.True);
            Assert.That(signal, Is.EqualTo(Row(0)));
            copy.Data.Add(Row(2));
            Assert.That(stream.Queue, Is.EqualTo(new[] { Row(0), Row(1) }));
        }

        stream.Record(Row(3));
        copy.CompleteRecording();
        using var signals = stream.Data;
        using var cancellation = stream.DataCancellationTokenSource;
        Assert.That(signals, Is.EqualTo(queueFirst ? new[] { Row(0), Row(1), Row(3) } : new[] { Row(1), Row(2), Row(3) }));
        Assert.That(stream.GetData(), Is.EqualTo(queueFirst ? new[] { Row(2), Row(3) } : new[] { Row(0), Row(1), Row(3) }));
        Assert.That(signals.IsCompleted, Is.True);
    }

    [Test]
    public void GetData_WhenBothInputsAreDisposed_ObtainsTheTokenFirst()
    {
        var stream = new RunningCommunicationData<int>();
        stream.Data.Dispose();
        stream.DataCancellationTokenSource.Dispose();

        var expected = Assert.Throws<ObjectDisposedException>(() => _ = stream.DataCancellationTokenSource.Token);
        var actual = Assert.Throws<ObjectDisposedException>(() => stream.GetData().FirstOrDefault());

        Assert.That(actual?.ObjectName, Is.EqualTo(expected?.ObjectName));
        Assert.That(actual?.Message, Is.EqualTo(expected?.Message));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void GetData_CancellationAfterTheLastRowStillInterruptsTheSignalReader(int count)
    {
        var stream = new RunningCommunicationData<int>();
        using var cancellation = stream.DataCancellationTokenSource;
        stream.Record(null);
        for (var i = 0; i < count; i++)
            stream.Record(Row(i));
        stream.CompleteRecording();
        using var reader = stream.GetData().GetEnumerator();
        for (var i = 0; i < count; i++)
        {
            Assert.That(reader.MoveNext(), Is.True);
            Assert.That(reader.Current.Body, Is.EqualTo(i));
        }

        cancellation.Cancel();

        var exception = Assert.Catch<OperationCanceledException>(() => reader.MoveNext());
        Assert.That(exception?.CancellationToken, Is.EqualTo(cancellation.Token));
        using var signals = stream.Data;
        Assert.That(signals.Count, Is.EqualTo(count - 1));
    }

    [Test]
    public void GetData_InterruptedReplaysShareNotificationsAndRespectSubsequentQueueEdits()
    {
        var stream = new RunningCommunicationData<int>();
        using var cancellation = stream.DataCancellationTokenSource;
        stream.Record(null);
        stream.Record(Row(0));
        stream.Record(null);
        stream.Record(Row(1));
        stream.Record(Row(2));
        stream.CompleteRecording();
        var copy = stream with { Name = "reader" };

        Assert.That(copy.GetData().First().Body, Is.Zero);
        using var first = stream.GetData().GetEnumerator();
        Assert.That(first.MoveNext(), Is.True);
        Assert.That(first.Current.Body, Is.Zero);
        using var signals = copy.Data;
        Assert.That(signals, Is.EqualTo(new[] { Row(2) }));
        copy.Queue.Enqueue(Row(3));

        var remaining = new List<int>();
        while (first.MoveNext())
            remaining.Add(first.Current.Body);
        Assert.That(remaining, Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(signals.IsCompleted, Is.True);
        Assert.That(stream.GetData().Select(item => item.Body), Is.EqualTo(new[] { 0, 1, 2, 3 }));
    }

    [Test]
    public void GetData_ConcurrentReplaysAndFirstPublicAccessPreserveEveryRow()
    {
        var stream = new RunningCommunicationData<int>();
        using var cancellation = stream.DataCancellationTokenSource;
        var expected = Enumerable.Range(0, 513).ToArray();
        foreach (var value in expected)
            stream.Record(Row(value));
        stream.CompleteRecording();

        var readers = new int[16][];
        Parallel.For(0, readers.Length, index =>
        {
            if (index == 5)
                _ = stream.Queue;
            if (index == 9)
                _ = stream.Data;
            readers[index] = stream.GetData().Select(item => item.Body).ToArray();
        });

        using var signals = stream.Data;
        foreach (var rows in readers)
            Assert.That(rows, Is.EqualTo(expected));
        Assert.That(stream.Queue.Count, Is.EqualTo(expected.Length));
        Assert.That(signals.IsCompleted, Is.True);
    }

    [Test]
    public void CompleteRecording_WhenReplayedBeforePublicAccess_LeavesOnlyTheFullReplayQueue()
    {
        var stream = new RunningCommunicationData<int>();
        using var cancellation = stream.DataCancellationTokenSource;
        var copy = stream with { };
        stream.Record(null);
        stream.Record(Row(1));
        stream.Record(null);
        stream.Record(Row(2));
        stream.CompleteRecording();

        Assert.That(copy.GetData().Select(item => item.Body), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(stream.GetData().Select(item => item.Body), Is.EqualTo(new[] { 1, 2 }));

        using var signals = stream.Data;
        Assert.That(signals.IsCompleted, Is.True);
        Assert.That(signals.Count, Is.Zero);
        Assert.That(copy.Queue, Is.EqualTo(new DetailedData<int>?[] { null, Row(1), null, Row(2) }));
        Assert.That(copy.GetData().Select(item => item.Body), Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public void CompleteRecording_FirstReplayConsumesOneSignalBeforeYieldingTheBacklog()
    {
        var stream = new RunningCommunicationData<int>();
        stream.Record(Row(0));
        stream.Record(Row(1));
        stream.Record(Row(2));
        stream.CompleteRecording();
        using var cancellation = stream.DataCancellationTokenSource;
        using var reader = stream.GetData().GetEnumerator();

        Assert.That(reader.MoveNext(), Is.True);
        Assert.That(reader.Current.Body, Is.Zero);
        using var signals = stream.Data;
        Assert.That(signals.Count, Is.EqualTo(2));
        Assert.That(stream.GetData().Select(row => row.Body), Is.EqualTo(new[] { 0, 1, 2 }));
        Assert.That(signals.Count, Is.Zero);
        Assert.That(reader.MoveNext(), Is.True);
        Assert.That(reader.Current.Body, Is.EqualTo(1));
        Assert.That(reader.MoveNext(), Is.True);
        Assert.That(reader.Current.Body, Is.EqualTo(2));
        Assert.That(reader.MoveNext(), Is.False);
    }

    [Test]
    public void Record_ConcurrentFirstAccessPublishesOnlyOnePairOfCollections()
    {
        var stream = new RunningCommunicationData<int>();
        var copy = stream with { Name = "second" };
        foreach (var i in Enumerable.Range(0, 137))
            stream.Record(Row(i));

        var signals = new BlockingCollection<DetailedData<int>?>[16];
        var queues = new ConcurrentQueue<DetailedData<int>?>[signals.Length];
        Parallel.For(0, signals.Length, i =>
        {
            if (i % 2 == 0)
            {
                queues[i] = copy.Queue;
                signals[i] = stream.Data;
            }
            else
            {
                signals[i] = copy.Data;
                queues[i] = stream.Queue;
            }
            stream.Record(Row(137 + i));
        });
        stream.CompleteRecording();
        using var pending = stream.Data;
        using var cancellation = stream.DataCancellationTokenSource;
        Assert.That(signals, Is.All.SameAs(pending));
        Assert.That(queues, Is.All.SameAs(stream.Queue));
        Assert.That(pending, Is.EqualTo(stream.Queue));
        Assert.That(stream.GetData().Select(row => row.Body).Order(), Is.EqualTo(Enumerable.Range(0, 153)));
    }

    [TestCase(1)]
    [TestCase(4)]
    public async Task Record_ConcurrentWritersAndReadersAgreeOnOneCompleteOrder(int writers)
    {
        var stream = new RunningCommunicationData<int>();
        const int size = 4096;
        // Each live read blocks until a writer publishes. Give readers dedicated
        // threads so the test also exercises concurrent readers on a one-core agent.
        const int readerCount = 3;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var readers = Enumerable.Range(0, readerCount)
            .Select(_ => Task.Factory.StartNew(() =>
            {
                if (Interlocked.Increment(ref started) == readerCount)
                    ready.TrySetResult();
                return stream.GetData().Select(row => row.Body).ToArray();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToArray();
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Parallel.For(0, writers, worker =>
            {
                for (var i = worker; i < size; i += writers)
                    stream.Record(Row(i));
            });
        }
        finally
        {
            stream.Data.CompleteAdding();
        }
        var values = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(10));
        var order = stream.Queue.Select(row => row!.Body).ToArray();
        Assert.That(order.Order(), Is.EqualTo(Enumerable.Range(0, size)));
        foreach (var output in values)
            Assert.That(output, Is.EqualTo(order));
    }
}
