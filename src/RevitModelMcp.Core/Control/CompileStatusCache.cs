namespace RevitModelMcp.Core.Control;

/// <summary>Thread safe cache of tool compile results keyed by revision, transaction mode and Revit year.</summary>
public sealed class CompileStatusCache
{
    private readonly BoundedCache<(string Revision, string TransactionMode, int RevitYear), string?> _results;
    private readonly Dictionary<(string Revision, string TransactionMode, int RevitYear), Task<string?>> _running = [];

    public CompileStatusCache(int capacity) => _results = new(capacity);

    /// <summary>Returns false on a miss. On a hit, <paramref name="error"/> is null when the compile succeeded.</summary>
    public bool TryGet((string Revision, string TransactionMode, int RevitYear) key, out string? error) =>
        _results.TryGet(key, out error);

    public void Set((string Revision, string TransactionMode, int RevitYear) key, string? error) => _results.Set(key, error);

    /// <summary>Compiles on the thread pool and stores the result. Overlapping calls for one key share one compile.</summary>
    public Task<string?> GetOrCompileAsync((string Revision, string TransactionMode, int RevitYear) key, Func<string?> compile)
    {
        lock (_running)
        {
            if (_results.TryGet(key, out var error)) return Task.FromResult(error);
            if (_running.TryGetValue(key, out var running)) return running;
            var task = Task.Run(() =>
            {
                try
                {
                    var result = compile();
                    _results.Set(key, result);
                    return result;
                }
                finally { lock (_running) _running.Remove(key); }
            });
            _running.Add(key, task);
            return task;
        }
    }
}
