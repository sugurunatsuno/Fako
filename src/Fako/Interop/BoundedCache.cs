namespace Fako.Interop;

/// <summary>Thread-safe LRU with separate entry and weight limits. It owns references, not values.</summary>
internal sealed class BoundedCache<TKey, TValue> where TKey : notnull
{
    private sealed record Entry(TKey Key, TValue Value, long Weight);
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _entries;
    private readonly LinkedList<Entry> _lru = new();
    private readonly object _gate = new();
    private readonly int _maxCount;
    private readonly long _maxWeight;
    private long _weight;
    private long _generation;

    public BoundedCache(int maxCount, long maxWeight, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWeight);
        _maxCount = maxCount;
        _maxWeight = maxWeight;
        _entries = new(comparer);
    }

    // Capture before slow work (including a batch enumeration), without holding the cache lock.
    public long Generation { get { lock (_gate) return _generation; } }

    public bool TryGetValue(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
            value = default!;
            return false;
        }
    }

    public void SetIfCurrent(long generation, TKey key, TValue value, long weight = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(weight);
        lock (_gate)
        {
            if (generation != _generation) return;
            if (_entries.TryGetValue(key, out var existing)) Remove(existing);
            if (weight > _maxWeight) return;
            while (_entries.Count >= _maxCount || _weight > _maxWeight - weight)
                Remove(_lru.Last!);
            _entries.Add(key, _lru.AddFirst(new Entry(key, value, weight)));
            _weight += weight;
        }
    }

    public void InvalidateWhere(Predicate<TKey> matches)
    {
        lock (_gate)
        {
            // Advance even when nothing matched: a miss for that key may still be in flight.
            // A global stamp avoids retaining an unbounded table of per-key tombstones.
            ++_generation;
            for (var node = _lru.First; node != null;)
            {
                var next = node.Next;
                if (matches(node.Value.Key)) Remove(node);
                node = next;
            }
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _entries.Remove(node.Value.Key);
        _lru.Remove(node);
        _weight -= node.Value.Weight;
    }
}
