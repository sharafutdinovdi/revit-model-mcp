namespace RevitModelMcp.Core.Control;

/// <summary>Decides when the pack ribbon must read the tool store again. Requests may arrive on any thread.</summary>
internal sealed class StoreRefreshGate
{
    internal static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan BusyRetryInterval = TimeSpan.FromSeconds(1);
    private int _requested = 1;
    private volatile bool _watching;
    private bool _failed;
    private DateTime _nextFallback;
    private DateTime _nextBusyRetry;

    /// <summary>False until a watcher starts, and again after it reports an error.</summary>
    internal bool Watching => _watching;

    /// <summary>True while a read that found the store locked waits to be repeated.</summary>
    internal bool Busy { get; private set; }

    internal void WatcherStarted() => _watching = true;

    internal void WatcherLost() => _watching = false;

    internal void Request() => Interlocked.Exchange(ref _requested, 1);

    /// <summary>Requests a read unless the event concerns only the store lock or a temporary file.</summary>
    internal void PathChanged(string? path)
    {
        if (IsStoreChange(path)) Request();
    }

    /// <summary>An atomic write renames a temporary file, so either name can be the stored one.</summary>
    internal void PathRenamed(string? oldPath, string? path)
    {
        if (IsStoreChange(oldPath) || IsStoreChange(path)) Request();
    }

    /// <summary>Returns true when the store must be read now. Reads repeat on a timer only without a watcher or after a failed read.</summary>
    internal bool TryBegin(DateTime now)
    {
        if (Busy && now < _nextBusyRetry) return false;
        Busy = false;
        var requested = Interlocked.Exchange(ref _requested, 0) != 0;
        if (!requested && (_watching && !_failed || now < _nextFallback)) return false;
        _nextFallback = now + FallbackInterval;
        _failed = false;
        return true;
    }

    internal void ReadFailed() => _failed = true;

    /// <summary>Keeps the request pending when another process holds the store lock.</summary>
    internal void StoreBusy(DateTime now)
    {
        Busy = true;
        _nextBusyRetry = now + BusyRetryInterval;
        Request();
    }

    /// <summary>Takes a path relative to the store. An unknown path counts as a change.</summary>
    internal static bool IsStoreChange(string? path) =>
        path is null || path != ".lock" && !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
}
