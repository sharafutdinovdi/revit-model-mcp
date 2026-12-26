namespace RevitModelMcp.Core.Connect;

/// <summary>
///     Runs the work of the Connect AI app window off the calling thread, one piece at a time and in the order it was asked for.
///     After <see cref="Close" /> nothing new starts; work that is already running ends normally.
/// </summary>
public sealed class ConnectQueue
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private readonly CancellationTokenSource _closed = new();

    /// <summary>Whether the window was closed.</summary>
    public bool IsClosed => _closing.IsCancellationRequested;

    /// <summary>Cancelled in the background after <see cref="Close" />, because stopping a process can take a moment.</summary>
    public CancellationToken Closed => _closed.Token;

    /// <summary>Waits for its turn and runs the work.</summary>
    /// <exception cref="OperationCanceledException">The window was closed before the work started.</exception>
    public async Task<T> RunAsync<T>(Func<T> work)
    {
        await _turn.WaitAsync(_closing.Token);
        try { return await Task.Run(work, _closing.Token); }
        finally { _turn.Release(); }
    }

    /// <summary>Drops the work that has not started. Never waits.</summary>
    public void Close()
    {
        _closing.Cancel();
        _ = Task.Run(() => _closed.Cancel());
    }
}
