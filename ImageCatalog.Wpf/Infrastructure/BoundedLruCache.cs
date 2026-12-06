namespace ImageCatalog.Wpf.Infrastructure;

/// <summary>Retains recently used entries within a caller-defined byte budget.</summary>
public sealed class BoundedLruCache<TKey, TValue>(long capacity) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value, long Size)>> entries = [];
    private readonly LinkedList<(TKey Key, TValue Value, long Size)> order = [];
    private long size;

    /// <summary>Returns the estimated size of currently retained entries.</summary>
    internal long EstimatedBytes
    {
        get { lock (entries) return size; }
    }

    /// <summary>Returns a cached entry and promotes it to the most recently used position.</summary>
    public bool TryGet(TKey key, out TValue? value)
    {
        lock (entries)
        {
            if (entries.TryGetValue(key, out var item))
            {
                order.Remove(item);
                order.AddFirst(item);
                value = item.Value.Value;
                return true;
            }
            value = default;
            return false;
        }
    }

    /// <summary>Inserts an entry and evicts old entries as needed.</summary>
    public void Add(TKey key, TValue value, long bytes)
    {
        if (bytes <= 0 || bytes > capacity) return;
        lock (entries)
        {
            if (entries.TryGetValue(key, out var existing)) Remove(existing);
            while (size > capacity - bytes) Remove(order.Last!);
            entries.Add(key, order.AddFirst((key, value, bytes)));
            size += bytes;
        }
    }

    /// <summary>Evicts all matching keys without changing the order of the remaining entries.</summary>
    public void RemoveWhere(Predicate<TKey> predicate) => RemoveWhere((key, _) => predicate(key));

    /// <summary>Evicts entries matching a key and value predicate without promoting them.</summary>
    public void RemoveWhere(Func<TKey, TValue, bool> predicate)
    {
        lock (entries)
        {
            for (var node = order.First; node is not null;)
            {
                var next = node.Next;
                if (predicate(node.Value.Key, node.Value.Value)) Remove(node);
                node = next;
            }
        }
    }

    /// <summary>Removes an entry while holding the cache lock.</summary>
    private void Remove(LinkedListNode<(TKey Key, TValue Value, long Size)> item)
    {
        order.Remove(item);
        entries.Remove(item.Value.Key);
        size -= item.Value.Size;
    }
}
