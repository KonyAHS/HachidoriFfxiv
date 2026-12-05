namespace HachidoriFfxiv;

public readonly record struct CacheMetric(int Count, int Limit, long Hits, long Misses, long Evictions, long Clears);

/// <summary>Bounded thread-safe LRU cache with optional per-item validity and hit/miss telemetry.</summary>
internal sealed class LruCache<TKey, TValue>(Func<int> capacity, IEqualityComparer<TKey>? comparer = null, Func<TValue, bool>? isValid = null) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> map = new(comparer ?? EqualityComparer<TKey>.Default);
    private readonly LinkedList<(TKey Key, TValue Value)> order = new();
    private readonly object gate = new();
    private long hits, misses, evictions, clears;

    public int Count { get { lock (gate) return map.Count; } }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (gate)
        {
            if (capacity() <= 0 || !map.TryGetValue(key, out var node)) { misses++; value = default!; return false; }
            if (isValid is not null && !isValid(node.Value.Value)) { order.Remove(node); map.Remove(key); misses++; value = default!; return false; }
            order.Remove(node); order.AddFirst(node);
            hits++; value = node.Value.Value;
            return true;
        }
    }

    public void Set(TKey key, TValue value)
    {
        lock (gate)
        {
            var max = Math.Max(0, capacity());
            if (max == 0) { ClearLocked(); return; }
            if (map.TryGetValue(key, out var existing)) { existing.Value = (key, value); order.Remove(existing); order.AddFirst(existing); }
            else map[key] = order.AddFirst((key, value));
            TrimLocked(max);
        }
    }

    public void Trim() { lock (gate) TrimLocked(Math.Max(0, capacity())); }
    public void Clear() { lock (gate) ClearLocked(); }
    public CacheMetric Metrics() { lock (gate) return new(map.Count, Math.Max(0, capacity()), hits, misses, evictions, clears); }

    private void ClearLocked() { if (map.Count > 0) clears++; map.Clear(); order.Clear(); }

    private void TrimLocked(int max)
    {
        while (order.Count > max && order.Last is { } tail) { order.RemoveLast(); map.Remove(tail.Value.Key); evictions++; }
    }
}
