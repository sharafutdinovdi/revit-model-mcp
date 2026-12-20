namespace RevitModelMcp.Core.Control;

/// <summary>Thread safe least recently used cache with a fixed capacity.</summary>
public sealed class BoundedCache<TKey, TValue> where TKey : notnull
{
    private readonly BoundedLruCache<TKey, TValue> _inner;

    public BoundedCache(int capacity) => _inner = new BoundedLruCache<TKey, TValue>(capacity);

    public int Count
    {
        get { lock (_inner) return _inner.Count; }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_inner) return _inner.TryGet(key, out value);
    }

    public void Set(TKey key, TValue value)
    {
        lock (_inner) _inner.Set(key, value);
    }
}
