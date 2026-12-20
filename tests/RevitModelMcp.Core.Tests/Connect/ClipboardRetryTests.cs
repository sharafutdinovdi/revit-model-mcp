using System.Runtime.InteropServices;
using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class ClipboardRetryTests
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(7);

    [Test]
    public async Task SucceedsOnFirstAttemptWithoutSleeping()
    {
        var sleeps = new List<TimeSpan>();
        string? written = null;
        var ok = ClipboardRetry.TrySet(text => written = text, "cmd", 4, Delay, sleeps.Add);
        await Assert.That(ok).IsTrue();
        await Assert.That(written).IsEqualTo("cmd");
        await Assert.That(sleeps.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SucceedsOnThirdAttemptAfterTwoClipboardFailures()
    {
        var sleeps = new List<TimeSpan>();
        var calls = 0;
        var ok = ClipboardRetry.TrySet(_ => { if (++calls < 3) throw new ExternalException("busy"); }, "cmd", 4, Delay, sleeps.Add);
        await Assert.That(ok).IsTrue();
        await Assert.That(calls).IsEqualTo(3);
        await Assert.That(sleeps.Count).IsEqualTo(2);
        await Assert.That(sleeps.All(sleep => sleep == Delay)).IsTrue();
    }

    [Test]
    public async Task ReturnsFalseAfterExhaustingAttempts()
    {
        var sleeps = new List<TimeSpan>();
        var calls = 0;
        var ok = ClipboardRetry.TrySet(_ => { calls++; throw new ExternalException("busy"); }, "cmd", 3, Delay, sleeps.Add);
        await Assert.That(ok).IsFalse();
        await Assert.That(calls).IsEqualTo(3);
        await Assert.That(sleeps.Count).IsEqualTo(2);
    }

    [Test]
    public async Task DoesNotSwallowOtherExceptions()
    {
        var calls = 0;
        await Assert.That(() => ClipboardRetry.TrySet(_ => { calls++; throw new InvalidOperationException(); }, "cmd", 4, Delay, _ => { }))
            .Throws<InvalidOperationException>();
        await Assert.That(calls).IsEqualTo(1);
    }
}
