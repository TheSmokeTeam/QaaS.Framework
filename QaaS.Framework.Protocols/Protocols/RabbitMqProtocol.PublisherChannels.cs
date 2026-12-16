using RabbitMQ.Client;

namespace QaaS.Framework.Protocols.Protocols;

public partial class RabbitMqProtocol
{
    /// <summary>
    /// A publisher owns its first channel. Only concurrent calls open additional channels,
    /// which this pool closes when the action finishes. The most recently returned channel
    /// is reused so sequential sends need only one.
    /// </summary>
    private sealed class PublisherChannels : IDisposable
    {
        private readonly Stack<IChannel> _available = new();
        private readonly List<IChannel> _additional = [];
        private readonly int _limit;
        private readonly Func<IChannel> _open;
        private bool _closed;
        private bool _opening;

        public PublisherChannels(IChannel first, int limit, Func<IChannel> open)
        {
            _available.Push(first);
            _limit = limit;
            _open = open;
        }

        public IChannel Rent()
        {
            lock (_available)
            {
                while (!_closed && _available.Count == 0 && (_opening || _additional.Count + 1 >= _limit))
                    Monitor.Wait(_available);

                ObjectDisposedException.ThrowIf(_closed, this);
                if (_available.TryPop(out var channel))
                    return channel;
                _opening = true;
            }

            // Negotiate only one new channel at a time. Never hold the pool lock
            // across a broker round trip. Other writers can return and reuse a
            // channel even while the next channel is still opening.
            try
            {
                var channel = _open();
                lock (_available)
                {
                    _additional.Add(channel);
                    ObjectDisposedException.ThrowIf(_closed, this);
                    return channel;
                }
            }
            finally
            {
                lock (_available)
                {
                    _opening = false;
                    Monitor.PulseAll(_available);
                }
            }
        }

        public void Return(IChannel channel)
        {
            lock (_available)
            {
                if (_closed)
                    return;
                _available.Push(channel);
                Monitor.Pulse(_available);
            }
        }

        public void Dispose()
        {
            lock (_available)
            {
                if (_closed)
                    return;
                _closed = true;
                Monitor.PulseAll(_available);
                while (_opening)
                    Monitor.Wait(_available);
            }

            List<Exception>? failures = null;
            foreach (var channel in _additional)
            {
                try
                {
                    // Disconnect must surface close failures, even when several channels fail.
                    using (channel)
                        channel.CloseAsync().GetAwaiter().GetResult();
                }
                catch (Exception error)
                {
                    (failures ??= []).Add(error);
                }
            }

            if (failures != null)
                throw new AggregateException("Failed to close RabbitMQ publisher channels.", failures);
        }
    }
}
