using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class ConnectQueueTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    public async Task QueuedWorkDoesNotStartAfterCloseAndRunningWorkEnds()
    {
        var queue = new ConnectQueue();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var queuedRan = false;
        var running = queue.RunAsync(() =>
        {
            started.Set();
            return release.Wait(Limit);
        });
        await Assert.That(started.Wait(Limit)).IsTrue();
        var queued = queue.RunAsync(() => queuedRan = true);
        queue.Close();
        release.Set();
        await Assert.That(await running).IsTrue();
        await Assert.That(async () => await queued).Throws<OperationCanceledException>();
        await Assert.That(async () => await queue.RunAsync(() => queuedRan = true)).Throws<OperationCanceledException>();
        await Assert.That(queuedRan).IsFalse();
    }

    [Test]
    public async Task CloseDoesNotWaitForASlowCancellation()
    {
        var queue = new ConnectQueue();
        using var release = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The server probe stops its process inside the cancellation callback.
        using var registration = queue.Closed.Register(() => stopped.SetResult(release.Wait(Limit)));
        queue.Close();
        await Assert.That(stopped.Task.IsCompleted).IsFalse();
        release.Set();
        await Assert.That(await stopped.Task.WaitAsync(Limit)).IsTrue();
    }
}
