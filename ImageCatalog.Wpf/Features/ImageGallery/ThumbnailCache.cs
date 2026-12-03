namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Retains recently used thumbnails within a fixed decoded byte budget.</summary>
public sealed class ThumbnailCache<TKey, TValue>(long capacity) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value, long Size)>> entries = [];
    private readonly LinkedList<(TKey Key, TValue Value, long Size)> order = [];
    private long size;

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

    /// <summary>Removes an entry while holding the cache lock.</summary>
    private void Remove(LinkedListNode<(TKey Key, TValue Value, long Size)> item)
    {
        order.Remove(item);
        entries.Remove(item.Value.Key);
        size -= item.Value.Size;
    }
}
