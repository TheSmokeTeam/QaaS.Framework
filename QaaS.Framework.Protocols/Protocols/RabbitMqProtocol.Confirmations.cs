using QaaS.Framework.SDK.Session.DataObjects;
using RabbitMQ.Client;

namespace QaaS.Framework.Protocols.Protocols;

public partial class RabbitMqProtocol
{
    // ChunkSize bounds the caller's work unit. Independently bound outstanding confirms
    // per channel, including when the caller supplies an unusually large chunk.
    private const int MaxPendingConfirmations = 128;

    /// <summary>
    /// Issues publishes in input order on one exclusive channel and drains their confirmations
    /// before returning any receipts. A failure does not roll back or replay earlier writes.
    /// </summary>
    public IEnumerable<DetailedData<object>> SendChunk(IEnumerable<Data<object>> chunkDataToSend)
    {
        if (!_publisherConfirms)
            throw new InvalidOperationException("RabbitMQ chunk publishing requires PublisherConfirms.");

        var items = chunkDataToSend.ToArray();
        if (items.Length == 0)
            return [];

        if (_publishers is { } publishers)
        {
            var channel = publishers.Rent();
            try
            {
                return SendConfirmed(channel, items);
            }
            finally
            {
                publishers.Return(channel);
            }
        }

        lock (_sendLock)
            return SendConfirmed(_channel, items);
    }

    private DetailedData<object>[] SendConfirmed(IChannel channel, Data<object>[] items)
    {
        var receipts = new DetailedData<object>[items.Length];
        // Do not overlap a passive exchange declaration with an outstanding publish.
        if (items.Length == 1 || (_validateEveryOperation && !string.IsNullOrEmpty(ExchangeName)))
        {
            for (var i = 0; i < items.Length; i++)
                receipts[i] = SendOnChannel(channel, items[i], isolateHeaders: true);
            return receipts;
        }

        var pending = new Task[Math.Min(items.Length, MaxPendingConfirmations)];
        var next = 0;
        while (next < items.Length)
        {
            var count = 0;
            while (count < pending.Length && next < items.Length)
            {
                var confirm = PublishConfirmedAsync(channel, items[next], receipts, next);
                pending[count++] = confirm;
                next++;
                if (confirm.IsFaulted || confirm.IsCanceled)
                    break;
            }

            // IChunkSender is synchronous. Observe even the outstanding writes preceding
            // a synchronous validation error before the channel becomes available again.
            Task.WhenAll(pending.AsSpan(0, count)).GetAwaiter().GetResult();
        }
        return receipts;
    }

    private async Task PublishConfirmedAsync(
        IChannel channel,
        Data<object> item,
        DetailedData<object>[] receipts,
        int index
    )
    {
        await Publish(channel, item, isolateHeaders: true).ConfigureAwait(false);
        receipts[index] = Sent(item);
    }
}
