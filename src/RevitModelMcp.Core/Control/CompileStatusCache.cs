namespace RevitModelMcp.Core.Control;

/// <summary>Thread safe cache of tool compile results keyed by revision, transaction mode and Revit year.
/// A failure counts only while <paramref name="referenceVersion"/> stays the same, because a newly loaded assembly can fix it.</summary>
public sealed class CompileStatusCache(int capacity, Func<int>? referenceVersion = null)
{
    private const int MaxChecks = 3;
    private readonly BoundedCache<(string Revision, string TransactionMode, int RevitYear), (string? Error, int ReferenceVersion)> _results = new(capacity);
    private readonly Dictionary<(string Revision, string TransactionMode, int RevitYear), Task<string?>> _running = [];

    /// <summary>Returns false on a miss. On a hit, <paramref name="error"/> is null when the compile succeeded.</summary>
    public bool TryGet((string Revision, string TransactionMode, int RevitYear) key, out string? error)
    {
        var found = _results.TryGet(key, out var result) && (result.Error is null || result.ReferenceVersion == CurrentVersion());
        error = found ? result.Error : null;
        return found;
    }

    /// <summary>The last known failure, also one that an assembly load made stale, or null. It stays until a new check completes.</summary>
    public string? LastError((string Revision, string TransactionMode, int RevitYear) key) =>
        _results.TryGet(key, out var result) ? result.Error : null;

    public void Set((string Revision, string TransactionMode, int RevitYear) key, string? error) => _results.Set(key, (error, CurrentVersion()));

    private int CurrentVersion() => referenceVersion?.Invoke() ?? 0;

    /// <summary>Compiles on the thread pool and stores the result. Overlapping calls for one key share one compile.
    /// A failure that an assembly load made stale is checked again, at most <see cref="MaxChecks"/> times in all.</summary>
    public async Task<string?> GetOrCompileAsync((string Revision, string TransactionMode, int RevitYear) key, Func<string?> compile)
    {
        for (var check = 1; ; check++)
        {
            var error = await CompileOnceAsync(key, compile);
            if (error is null) return null;
            // Another caller may already have stored a newer result.
            if (TryGet(key, out var current)) return current;
            if (check == MaxChecks) return error;
        }
    }

    private Task<string?> CompileOnceAsync((string Revision, string TransactionMode, int RevitYear) key, Func<string?> compile)
    {
        lock (_running)
        {
            if (TryGet(key, out var error)) return Task.FromResult(error);
            if (_running.TryGetValue(key, out var running)) return running;
            var task = Task.Run(() =>
            {
                try
                {
                    // Taken before the compile, so an assembly that loads meanwhile makes a failure stale.
                    var version = CurrentVersion();
                    var result = compile();
                    _results.Set(key, (result, version));
                    return result;
                }
                finally { lock (_running) _running.Remove(key); }
            });
            _running.Add(key, task);
            return task;
        }
    }
}
