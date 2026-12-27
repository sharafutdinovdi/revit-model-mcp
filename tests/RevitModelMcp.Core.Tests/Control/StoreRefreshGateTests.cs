using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class StoreRefreshGateTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MuchLater = Start.AddHours(8);

    private static StoreRefreshGate WatchedAfterFirstRead()
    {
        var gate = new StoreRefreshGate();
        gate.WatcherStarted();
        gate.TryBegin(Start);
        return gate;
    }

    [Test]
    [Arguments(".lock", false)]
    [Arguments("demo_tool/active.0123456789abcdef.tmp", false)]
    [Arguments(".presentation/demo_tool.json~RF12ab.TMP", false)]
    [Arguments("demo_tool/active", true)]
    [Arguments("demo_tool", true)]
    [Arguments(".pack-registry", true)]
    [Arguments(".pack-acme.lock", true)]
    [Arguments(".presentation/demo_tool.json", true)]
    [Arguments(".ribbon-layout.json", true)]
    [Arguments(null, true)]
    public async Task OnlyLockAndTemporaryFilesAreIgnored(string? path, bool expected)
    {
        await Assert.That(StoreRefreshGate.IsStoreChange(path)).IsEqualTo(expected);
        var gate = WatchedAfterFirstRead();
        gate.PathChanged(path);
        await Assert.That(gate.TryBegin(MuchLater)).IsEqualTo(expected);
    }

    [Test]
    public async Task WatchedUnchangedStoreIsReadOnce()
    {
        var gate = new StoreRefreshGate();
        gate.WatcherStarted();
        await Assert.That(gate.TryBegin(Start)).IsTrue();
        for (var minute = 0; minute < 480; minute++)
            await Assert.That(gate.TryBegin(Start.AddMinutes(minute))).IsFalse();
    }

    [Test]
    public async Task AtomicWriteByAnotherProcessRequestsOneRead()
    {
        var gate = WatchedAfterFirstRead();
        gate.PathChanged("demo_tool/active.01.tmp");
        await Assert.That(gate.TryBegin(Start)).IsFalse();
        gate.PathRenamed("demo_tool/active.01.tmp", "demo_tool/active");
        await Assert.That(gate.TryBegin(Start)).IsTrue();
        await Assert.That(gate.TryBegin(MuchLater)).IsFalse();
        gate.PathRenamed("demo_tool/active", "demo_tool/active~RF1.TMP");
        await Assert.That(gate.TryBegin(Start)).IsTrue();
        gate.PathRenamed("a.tmp", "b.tmp");
        await Assert.That(gate.TryBegin(MuchLater)).IsFalse();
    }

    [Test]
    public async Task TimerRunsOnlyWithoutAWatcher()
    {
        var gate = new StoreRefreshGate();
        await Assert.That(gate.TryBegin(Start)).IsTrue();
        await Assert.That(gate.TryBegin(Start.AddSeconds(44))).IsFalse();
        await Assert.That(gate.TryBegin(Start.AddSeconds(45))).IsTrue();
        gate.WatcherStarted();
        await Assert.That(gate.TryBegin(MuchLater)).IsFalse();
        gate.WatcherLost();
        await Assert.That(gate.Watching).IsFalse();
        await Assert.That(gate.TryBegin(MuchLater)).IsTrue();
        await Assert.That(gate.TryBegin(MuchLater.AddSeconds(1))).IsFalse();
    }

    [Test]
    public async Task BusyStoreKeepsTheRequestAndIsRetriedOncePerInterval()
    {
        var gate = WatchedAfterFirstRead();
        gate.PathChanged("demo_tool/active");
        await Assert.That(gate.TryBegin(Start)).IsTrue();
        gate.StoreBusy(Start);
        await Assert.That(gate.Busy).IsTrue();
        gate.PathChanged("demo_tool/active");
        await Assert.That(gate.TryBegin(Start.AddMilliseconds(999))).IsFalse();
        await Assert.That(gate.TryBegin(Start.AddSeconds(1))).IsTrue();
        await Assert.That(gate.Busy).IsFalse();
        await Assert.That(gate.TryBegin(MuchLater)).IsFalse();
    }

    [Test]
    public async Task FailedReadIsRetriedOnTheTimerUntilItSucceeds()
    {
        var gate = WatchedAfterFirstRead();
        gate.ReadFailed();
        await Assert.That(gate.TryBegin(Start.AddSeconds(44))).IsFalse();
        await Assert.That(gate.TryBegin(Start.AddSeconds(45))).IsTrue();
        await Assert.That(gate.TryBegin(MuchLater)).IsFalse();
    }
}
