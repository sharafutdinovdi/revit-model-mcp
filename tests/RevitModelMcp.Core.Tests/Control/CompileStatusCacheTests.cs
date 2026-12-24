using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class CompileStatusCacheTests
{
    [Test]
    public async Task OverlappingChecksCompileOneToolOnce()
    {
        var cache = new CompileStatusCache(4);
        var key = ("rev", "auto", 2026);
        var compiles = 0;
        using var release = new ManualResetEventSlim();
        string? Compile()
        {
            Interlocked.Increment(ref compiles);
            release.Wait(TimeSpan.FromSeconds(30));
            return "error";
        }

        var first = cache.GetOrCompileAsync(key, Compile);
        var second = cache.GetOrCompileAsync(key, Compile);
        release.Set();

        await Assert.That(await first).IsEqualTo("error");
        await Assert.That(await second).IsEqualTo("error");
        await Assert.That(await cache.GetOrCompileAsync(key, Compile)).IsEqualTo("error");
        await Assert.That(compiles).IsEqualTo(1);
    }

    [Test]
    public async Task FailedCheckIsNotCachedAndCanRunAgain()
    {
        var cache = new CompileStatusCache(4);
        var key = ("rev", "auto", 2026);
        await Assert.That(async () => await cache.GetOrCompileAsync(key, () => throw new InvalidOperationException())).Throws<InvalidOperationException>();
        await Assert.That(cache.TryGet(key, out _)).IsFalse();
        await Assert.That(await cache.GetOrCompileAsync(key, () => null)).IsNull();
        await Assert.That(cache.TryGet(key, out _)).IsTrue();
    }

    [Test]
    public async Task FailureIsForgottenAfterAnAssemblyLoadsAndSuccessIsKept()
    {
        var version = 0;
        var cache = new CompileStatusCache(4, () => version);
        var broken = ("broken", "auto", 2026);
        var working = ("working", "auto", 2026);
        await cache.GetOrCompileAsync(broken, () => "missing type");
        await cache.GetOrCompileAsync(working, () => null);
        await Assert.That(cache.TryGet(broken, out _)).IsTrue();

        version++;
        await Assert.That(cache.TryGet(broken, out _)).IsFalse();
        await Assert.That(cache.TryGet(working, out _)).IsTrue();
        await Assert.That(await cache.GetOrCompileAsync(broken, () => null)).IsNull();
    }

    [Test]
    public async Task StaleFailureStaysKnownUntilANewCheckCompletes()
    {
        var version = 0;
        var cache = new CompileStatusCache(4, () => version);
        var key = ("rev", "auto", 2026);
        await Assert.That(cache.LastError(key)).IsNull();
        await cache.GetOrCompileAsync(key, () => "missing type");

        version++;
        await Assert.That(cache.TryGet(key, out _)).IsFalse();
        await Assert.That(cache.LastError(key)).IsEqualTo("missing type");
        string? duringCheck = null;
        await cache.GetOrCompileAsync(key, () => { duringCheck = cache.LastError(key); return null; });
        await Assert.That(duringCheck).IsEqualTo("missing type");
        await Assert.That(cache.LastError(key)).IsNull();
    }

    [Test]
    public async Task CallerThatJoinsACompileFromBeforeAnAssemblyLoadGetsAFreshResult()
    {
        var version = 0;
        var cache = new CompileStatusCache(4, () => Volatile.Read(ref version));
        var key = ("rev", "auto", 2026);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        string? Compile()
        {
            var loaded = Volatile.Read(ref version) > 0;
            started.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return loaded ? null : "missing type";
        }

        var closedWindow = cache.GetOrCompileAsync(key, Compile);
        started.Wait(TimeSpan.FromSeconds(30));
        Interlocked.Increment(ref version);
        var reopenedWindow = cache.GetOrCompileAsync(key, Compile);
        release.Set();

        await Assert.That(await reopenedWindow).IsNull();
        await Assert.That(cache.TryGet(key, out var error)).IsTrue();
        await Assert.That(error).IsNull();
        await Assert.That(await closedWindow).IsNull();
    }

    [Test]
    public async Task ChecksStopWhenEveryCompileLoadsAnAssembly()
    {
        var version = 0;
        var compiles = 0;
        var cache = new CompileStatusCache(4, () => version);
        await Assert.That(await cache.GetOrCompileAsync(("rev", "auto", 2026), () => { version++; compiles++; return "missing type"; })).IsEqualTo("missing type");
        await Assert.That(compiles).IsEqualTo(3);
    }

    [Test]
    public async Task FailureIsStaleWhenAnAssemblyLoadsDuringTheCompile()
    {
        var version = 0;
        var cache = new CompileStatusCache(4, () => version);
        var key = ("rev", "auto", 2026);
        await Assert.That(await cache.GetOrCompileAsync(key, () => { version++; return "missing type"; })).IsEqualTo("missing type");
        await Assert.That(cache.TryGet(key, out _)).IsFalse();
    }

    [Test]
    public async Task GetOrAdd_ConcurrentCallersShareTheFirstEntry()
    {
        var cache = new BoundedCache<string, object>(4);
        var results = new object[64];
        Parallel.For(0, results.Length, index => results[index] = cache.GetOrAdd("script", new object()));
        await Assert.That(results.Distinct().Count()).IsEqualTo(1);
        await Assert.That(cache.TryGet("script", out var stored) && ReferenceEquals(stored, results[0])).IsTrue();
    }

    [Test]
    public async Task TryGet_Miss_ReturnsFalse()
    {
        var cache = new CompileStatusCache(4);

        await Assert.That(cache.TryGet(("r1", "auto", 2026), out _)).IsFalse();
    }

    [Test]
    public async Task Set_Error_IsReturned()
    {
        var cache = new CompileStatusCache(4);
        cache.Set(("r1", "auto", 2026), "Line 1: CS1002: ; expected");

        await Assert.That(cache.TryGet(("r1", "auto", 2026), out var error)).IsTrue();
        await Assert.That(error).IsEqualTo("Line 1: CS1002: ; expected");
    }

    [Test]
    public async Task Set_Success_IsHitWithNullError()
    {
        var cache = new CompileStatusCache(4);
        cache.Set(("r1", "auto", 2026), null);

        await Assert.That(cache.TryGet(("r1", "auto", 2026), out var error)).IsTrue();
        await Assert.That(error).IsNull();
    }

    [Test]
    public async Task Keys_AreDistinctByRevisionTransactionModeAndYear()
    {
        var cache = new CompileStatusCache(8);
        cache.Set(("r1", "auto", 2026), "e1");

        await Assert.That(cache.TryGet(("r2", "auto", 2026), out _)).IsFalse();
        await Assert.That(cache.TryGet(("r1", "none", 2026), out _)).IsFalse();
        await Assert.That(cache.TryGet(("r1", "auto", 2025), out _)).IsFalse();
        await Assert.That(cache.TryGet(("R1", "auto", 2026), out _)).IsFalse();
    }

    [Test]
    public async Task Set_OverCapacity_EvictsLeastRecentlyUsed()
    {
        var cache = new CompileStatusCache(2);
        cache.Set(("a", "auto", 1), null);
        cache.Set(("b", "auto", 1), null);
        cache.TryGet(("a", "auto", 1), out _);
        cache.Set(("c", "auto", 1), null);

        await Assert.That(cache.TryGet(("a", "auto", 1), out _)).IsTrue();
        await Assert.That(cache.TryGet(("b", "auto", 1), out _)).IsFalse();
        await Assert.That(cache.TryGet(("c", "auto", 1), out _)).IsTrue();
    }

    [Test]
    public async Task ParallelReadsAndWrites_StayConsistentAndBounded()
    {
        var cache = new BoundedCache<int, int>(64);
        var failures = 0;
        Parallel.For(0, 8, worker =>
        {
            for (var index = 0; index < 5000; index++)
            {
                var key = (worker * 31 + index) % 200;
                cache.Set(key, key * 2);
                if (cache.TryGet(key, out var value) && value != key * 2) Interlocked.Increment(ref failures);
            }
        });

        await Assert.That(failures).IsEqualTo(0);
        await Assert.That(cache.Count).IsLessThanOrEqualTo(64);
    }

    [Test]
    public async Task IconStyleKeys_AreIsolatedByKeySizeAndTheme()
    {
        var cache = new BoundedCache<(string Key, int Size, bool IsDark), string>(8);
        cache.Set(("door", 16, false), "light16");
        cache.Set(("door", 32, false), "light32");
        cache.Set(("door", 16, true), "dark16");

        await Assert.That(cache.TryGet(("door", 16, false), out var a)).IsTrue();
        await Assert.That(a).IsEqualTo("light16");
        await Assert.That(cache.TryGet(("door", 32, false), out var b)).IsTrue();
        await Assert.That(b).IsEqualTo("light32");
        await Assert.That(cache.TryGet(("door", 16, true), out var c)).IsTrue();
        await Assert.That(c).IsEqualTo("dark16");
        await Assert.That(cache.TryGet(("wall", 16, false), out _)).IsFalse();
    }

    [Test]
    public async Task IconStyleKeys_EvictOldestOverCapacity()
    {
        var cache = new BoundedCache<(string Key, int Size, bool IsDark), int>(2);
        cache.Set(("a", 16, false), 1);
        cache.Set(("b", 16, false), 2);
        cache.Set(("c", 16, false), 3);

        await Assert.That(cache.TryGet(("a", 16, false), out _)).IsFalse();
        await Assert.That(cache.Count).IsEqualTo(2);
    }
}
