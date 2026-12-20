namespace RevitModelMcp.Core.Control;

/// <summary>Thread safe cache of tool compile results keyed by revision, transaction mode and Revit year.</summary>
public sealed class CompileStatusCache
{
    private readonly BoundedCache<(string Revision, string TransactionMode, int RevitYear), string?> _results;

    public CompileStatusCache(int capacity) => _results = new(capacity);

    /// <summary>Returns false on a miss. On a hit, <paramref name="error"/> is null when the compile succeeded.</summary>
    public bool TryGet((string Revision, string TransactionMode, int RevitYear) key, out string? error) =>
        _results.TryGet(key, out error);

    public void Set((string Revision, string TransactionMode, int RevitYear) key, string? error) => _results.Set(key, error);
}
