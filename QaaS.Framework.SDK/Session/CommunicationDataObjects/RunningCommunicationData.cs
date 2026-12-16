using System.Collections.Concurrent;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.SDK.Session.CommunicationDataObjects;

/// <summary>
/// Represents an action that is currently running
/// </summary>
public record RunningCommunicationData<TData> : BaseCommunicationData
{
    /// <summary>
    /// The live notifications for this action. Until a caller accesses either
    /// collection or opens a live stream, notifications share the replay history.
    /// </summary>
    public BlockingCollection<DetailedData<TData>?> Data => _history.Open().Signals;

    /// <summary>
    /// The mutable replay queue. Accessing it makes queue snapshots authoritative
    /// for subsequent live reads because callers can add or remove rows directly.
    /// </summary>
    public ConcurrentQueue<DetailedData<TData>?> Queue
    {
        get
        {
            // Once the mutable queue escapes, callers can add, replace or remove rows
            // independently of Data. Only the queue can be authoritative in that case.
            if (!_history.Exposed)
            {
                lock (_history.Gate)
                {
                    _history.Exposed = true;
                    _history.Tail = null;
                }
            }
            return _history.Open().Rows;
        }
    }

    // Record copies share the same queue and live readers. Keep only the last
    // page here. Earlier pages can be collected as soon as all readers advance.
    private readonly History _history = new();

    private sealed class History
    {
        public volatile HistoryQueues? Buffers;
        public bool Completed;
        public List<DetailedData<TData>?>? Pending;
        public readonly Lock Gate = new();
        public Page? Tail;
        public volatile bool Exposed;
        public int Readers;
        private int _consumedSignals;

        // The list becomes immutable on completion. A reader takes the
        // first non-null notification and sees a snapshot of the entire list.
        // Disposing that reader early must leave all remaining signals intact.
        public List<DetailedData<TData>?>? BeginReplay(CancellationToken token, out bool notified)
        {
            notified = false;
            lock (Gate)
            {
                if (Buffers != null || !Completed || Pending == null || token.IsCancellationRequested)
                    return null;
                while (_consumedSignals < Pending.Count)
                {
                    if (Pending[_consumedSignals++] == null)
                        continue;
                    notified = true;
                    break;
                }
                return Pending;
            }
        }

        // A concurrent caller may have opened the mutable collections since
        // the first read. In that case, continue with their current contents.
        public bool FinishReplay(int count, CancellationToken token)
        {
            lock (Gate)
            {
                if (Buffers != null || token.IsCancellationRequested)
                    return false;
                _consumedSignals = count;
                return true;
            }
        }

        // Before either public collection escapes, the unread notifications
        // are exactly the unconsumed suffix of the recorded rows.
        public HistoryQueues Open()
        {
            if (Buffers is { } existing)
                return existing;
            lock (Gate)
            {
                if (Buffers != null)
                    return Buffers;

                var buffers = new HistoryQueues(Pending, _consumedSignals);
                if (Completed)
                    buffers.Signals.CompleteAdding();
                Pending = null;
                Buffers = buffers;
                return buffers;
            }
        }

        public int Snapshot(ref Page? cursor, int consumed)
        {
            lock (Gate)
            {
                if (Tail == null)
                {
                    cursor = null;
                    return Open().Rows.Count;
                }

                // A late reader takes one snapshot of the backlog, then follows
                // the current tail and its successors for incremental updates.
                if (cursor != null && consumed < cursor.Start)
                    cursor = Tail;
                return Tail.Start + Tail.Count;
            }
        }
    }

    private sealed class HistoryQueues(List<DetailedData<TData>?>? pending, int consumed)
    {
        public readonly ConcurrentQueue<DetailedData<TData>?> Rows = pending == null ? new() : new(pending);
        public readonly BlockingCollection<DetailedData<TData>?> Signals =
            pending == null || consumed == pending.Count
                ? new()
                : new(new ConcurrentQueue<DetailedData<TData>?>(consumed == 0 ? pending : pending.Skip(consumed)));
    }

    private sealed class Page(int start)
    {
        public readonly int Start = start;
        public readonly DetailedData<TData>?[] Items = new DetailedData<TData>?[128];
        public int Count;
        public Page? Next;
    }

    /// <summary>
    /// Signals live readers and appends a row to the replay queue, in that order.
    /// Finish with CompleteRecording or Data.CompleteAdding after the last record.
    /// </summary>
    public void Record(DetailedData<TData>? item)
    {
        var history = _history;
        lock (history.Gate)
        {
            var buffers = history.Buffers;
            if (buffers == null)
            {
                if (!history.Completed)
                {
                    (history.Pending ??= []).Add(item);
                    return;
                }
                buffers = history.Open();
            }

            // Signal first so a completed or disposed collection still rejects
            // the write before the replay queue is changed.
            buffers.Signals.Add(item);
            buffers.Rows.Enqueue(item);
            if (history.Tail is not { } page)
                return;
            if (page.Count == page.Items.Length)
            {
                page.Next = new Page(page.Start + page.Count);
                page = page.Next;
                history.Tail = page;
            }
            page.Items[page.Count++] = item;
        }
    }

    /// <summary>
    /// Ends the notification stream, leaving all recorded items available for replay.
    /// This is equivalent to calling Data.CompleteAdding without opening an unused stream.
    /// </summary>
    public void CompleteRecording()
    {
        lock (_history.Gate)
        {
            _history.Buffers?.Signals.CompleteAdding();
            _history.Completed = true;
        }
    }

    /// <summary>
    /// A cancellation token for the real time data, if cancelled the running action will crash
    /// </summary>
    public CancellationTokenSource DataCancellationTokenSource { get; set; } = new();

    /// <summary>
    /// Enumerates the full history from the beginning, waiting for new rows until
    /// completion or cancellation. Each reader can replay rows seen by earlier readers.
    /// </summary>
    public virtual IEnumerable<DetailedData<TData>> GetData()
    {
        var history = _history;
        var token = DataCancellationTokenSource.Token;
        var consumed = 0;
        if (history.Buffers == null && history.BeginReplay(token, out var notified) is { } snapshot)
        {
            foreach (var item in snapshot)
                if (item != null)
                    yield return item;
            consumed = snapshot.Count;
            if (!notified || history.FinishReplay(consumed, token))
                yield break;
            // A reader already draining notifications observes cancellation
            // even after the last signal. Starting an empty enumeration would
            // otherwise return immediately without checking the token.
            if (token.IsCancellationRequested && history.Open().Signals.IsCompleted)
                token.ThrowIfCancellationRequested();
        }

        var buffers = history.Open();
        var rows = buffers.Rows;
        Page? cursor = null;
        var completedCount = -1;
        lock (history.Gate)
        {
            if (!history.Exposed)
            {
                if (buffers.Signals.IsAddingCompleted)
                    completedCount = rows.Count;
                else
                    cursor = history.Tail ??= new Page(rows.Count);
            }
            history.Readers++;
        }

        try
        {
            foreach (var signal in buffers.Signals.GetConsumingEnumerable(token))
            {
                // For a completed action the first notification replays the entire queue.
                // Keep draining signals for other readers and cancellation, but avoid counting
                // the same queue again until a caller takes ownership of it.
                if (signal == null || (consumed == completedCount && !history.Exposed))
                    continue;

                var count = history.Snapshot(ref cursor, consumed);
                if (count == consumed)
                    continue;

                // The initial backlog and caller-controlled queues are read by snapshot.
                if (cursor == null || consumed < cursor.Start)
                {
                    foreach (var item in rows.Skip(consumed).Take(count - consumed))
                        if (item != null)
                            yield return item;
                }
                else
                {
                    // Slots in this range were published before releasing the lock.
                    // They are never changed, even as the writer adds more pages.
                    for (var i = consumed; i < count; i++)
                    {
                        while (i - cursor.Start >= cursor.Items.Length)
                            cursor = cursor.Next!;
                        if (cursor.Items[i - cursor.Start] is { } item)
                            yield return item;
                    }
                }
                consumed = count;
            }

            // Another reader may have consumed the final notifications.
            if (history.Snapshot(ref cursor, consumed) != consumed)
                foreach (var item in rows.Skip(consumed))
                    if (item != null)
                        yield return item;
        }
        finally
        {
            lock (history.Gate)
                if (--history.Readers == 0)
                    history.Tail = null;
        }
    }
}
