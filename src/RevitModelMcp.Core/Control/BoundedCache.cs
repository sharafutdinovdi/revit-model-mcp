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

    /// <summary>Returns the entry that is already stored for the key, or stores <paramref name="value"/>.</summary>
    public TValue GetOrAdd(TKey key, TValue value)
    {
        lock (_inner)
        {
            if (_inner.TryGet(key, out var existing)) return existing;
            _inner.Set(key, value);
            return value;
        }
    }

    public void Set(TKey key, TValue value)
    {
        lock (_inner) _inner.Set(key, value);
    }
}
