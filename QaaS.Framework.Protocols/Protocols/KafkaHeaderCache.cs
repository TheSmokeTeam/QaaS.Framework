using System.Text;
using Confluent.Kafka;

namespace QaaS.Framework.Protocols.Protocols;

/// <summary>
/// A producer can reuse one encoded copy of its default headers. Only a successful
/// call to Produce can return the entry. A failed call can expose the mutable
/// headers and their byte arrays through ProduceException.DeliveryResult.
/// </summary>
internal sealed class KafkaHeaderCache
{
    private Snapshot? _idle;

    internal Snapshot Take(Dictionary<string, object?> defaults)
    {
        var candidate = Interlocked.Exchange(ref _idle, null);
        return candidate != null && candidate.TryRefresh(defaults)
            ? candidate
            : new Snapshot(defaults);
    }

    internal void Return(Snapshot used) => Volatile.Write(ref _idle, used);

    internal static Headers Encode(IDictionary<string, object?> values, KeyValuePair<string, object?>[]? snapshot = null)
    {
        var headers = new Headers();
        var index = 0;
        foreach (var header in values)
        {
            headers.Add(header.Key, Encoding.UTF8.GetBytes((string)header.Value!));
            if (snapshot != null)
                snapshot[index++] = header;
        }
        return headers;
    }

    internal sealed class Snapshot
    {
        private readonly KeyValuePair<string, object?>[] _items;
        internal Headers Encoded { get; private set; }

        internal Snapshot(Dictionary<string, object?> values)
        {
            _items = new KeyValuePair<string, object?>[values.Count];
            Encoded = Encode(values, _items);
        }

        internal bool TryRefresh(Dictionary<string, object?> values)
        {
            // Values must be strings. Comparing references detects replacements,
            // removals and changes in enumeration order without encoding again.
            if (values.Count != _items.Length)
                return false;

            var index = 0;
            foreach (var pair in values)
            {
                var previous = _items[index++];
                if (!ReferenceEquals(previous.Key, pair.Key) || !ReferenceEquals(previous.Value, pair.Value))
                {
                    Encoded = Encode(values, _items);
                    return true;
                }
            }
            return index == _items.Length;
        }
    }
}
