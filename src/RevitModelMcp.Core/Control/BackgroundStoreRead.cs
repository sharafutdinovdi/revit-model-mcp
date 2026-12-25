namespace RevitModelMcp.Core.Control;

/// <summary>Runs one store read at a time off the UI thread. All members except <paramref name="read"/> belong to the UI thread.</summary>
internal sealed class BackgroundStoreRead<T>(StoreRefreshGate gate, Func<T> read)
{
    private Task<T>? _running;
    private bool _outdated;

    /// <summary>Returns a finished read once, or null. Starts the next read when the gate asks for one.
    /// A change that arrives during a read stays in the gate, so another read follows.</summary>
    /// <param name="beforeRead">Runs on the calling thread just before a read starts.</param>
    internal Task<T>? Poll(DateTime now, Action beforeRead)
    {
        if (_running is { IsCompleted: false }) return null;
        var finished = _running;
        _running = null;
        if (finished is not null && !_outdated) return finished;
        if (!gate.TryBegin(now)) return null;
        beforeRead();
        _outdated = false;
        _running = Task.Run(read);
        return null;
    }

    /// <summary>Drops the read in progress, because this process already shows a newer state.</summary>
    internal void Outdate() => _outdated = true;

    /// <summary>Waits for the read in progress and drops its result.</summary>
    internal void Finish()
    {
        if (_running is { } running) Task.WaitAny(running);
        _running = null;
    }
}
