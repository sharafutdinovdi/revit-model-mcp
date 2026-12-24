using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class BackgroundStoreReadTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Fixture : IDisposable
    {
        private readonly SemaphoreSlim _release = new(0);
        private int _active;
        internal StoreRefreshGate Gate { get; } = new();
        internal BackgroundStoreRead<int> Reader { get; }
        internal int Reads;
        internal bool Overlapped;
        internal Func<int, int> Result = read => read;

        internal Fixture()
        {
            Gate.WatcherStarted();
            Reader = new BackgroundStoreRead<int>(Gate, () =>
            {
                var read = Interlocked.Increment(ref Reads);
                if (Interlocked.Increment(ref _active) > 1) Overlapped = true;
                _release.Wait(TimeSpan.FromSeconds(30));
                Interlocked.Decrement(ref _active);
                return Result(read);
            });
        }

        internal Task<int>? Poll() => Reader.Poll(Now, () => { });

        /// <summary>Lets the running read end and polls until its result or the next read appears.</summary>
        internal async Task<Task<int>?> Complete()
        {
            var before = Volatile.Read(ref Reads);
            _release.Release();
            for (var attempt = 0; attempt < 3000; attempt++)
            {
                if (Poll() is { } finished) return finished;
                if (Volatile.Read(ref Reads) > before) return null;
                await Task.Delay(10);
            }
            throw new TimeoutException();
        }

        internal async Task Started(int count)
        {
            for (var attempt = 0; attempt < 3000 && Volatile.Read(ref Reads) < count; attempt++) await Task.Delay(10);
        }

        internal void Release() => _release.Release();
        public void Dispose() => _release.Release(100);
    }

    [Test]
    public async Task PollNeverWaitsAndAChangeDuringTheReadStartsOneMoreRead()
    {
        using var fixture = new Fixture();
        await Assert.That(fixture.Poll() is null).IsTrue();
        await fixture.Started(1);
        for (var change = 0; change < 5; change++)
        {
            fixture.Gate.PathChanged("demo_tool/active");
            await Assert.That(fixture.Poll() is null).IsTrue();
        }
        await Assert.That(await (await fixture.Complete())!).IsEqualTo(1);
        await Assert.That(fixture.Poll() is null).IsTrue();
        await fixture.Started(2);
        await Assert.That(await (await fixture.Complete())!).IsEqualTo(2);
        await Assert.That(fixture.Poll() is null).IsTrue();
        await Assert.That(fixture.Reads).IsEqualTo(2);
        await Assert.That(fixture.Overlapped).IsFalse();
    }

    [Test]
    public async Task OutdatedReadIsReplacedInsteadOfShown()
    {
        using var fixture = new Fixture();
        _ = fixture.Poll();
        await fixture.Started(1);
        fixture.Reader.Outdate();
        fixture.Gate.Request();
        await Assert.That(await fixture.Complete() is null).IsTrue();
        await Assert.That(await (await fixture.Complete())!).IsEqualTo(2);
        await Assert.That(fixture.Overlapped).IsFalse();
    }

    [Test]
    public async Task FinishWaitsAndDropsAFailedRead()
    {
        using var fixture = new Fixture { Result = _ => throw new InvalidOperationException() };
        _ = fixture.Poll();
        fixture.Release();
        fixture.Reader.Finish();
        await Assert.That(fixture.Reads).IsEqualTo(1);
        await Assert.That(fixture.Poll() is null).IsTrue();
        await Assert.That(fixture.Reads).IsEqualTo(1);
    }

    [Test]
    public async Task FailedReadIsReturnedToTheCaller()
    {
        using var fixture = new Fixture { Result = _ => throw new InvalidOperationException("denied") };
        _ = fixture.Poll();
        await fixture.Started(1);
        var finished = await fixture.Complete();
        await Assert.That(async () => await finished!).Throws<InvalidOperationException>();
    }
}
