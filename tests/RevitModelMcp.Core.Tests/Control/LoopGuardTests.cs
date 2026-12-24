using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Serialization.Json;
using System.Text;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class LoopGuardTests
{
    private static string[] References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(File.Exists)
        .Append(typeof(ScriptExecutionGuard).Assembly.Location).Distinct().ToArray();

    private static (MethodInfo Execute, AssemblyLoadContext Context) Load(string source)
    {
        var compiled = ScriptCompilerHost.Compile("#line 1 \"submitted.cs\"\n" + source, "McpScript_Guard", "none", References(),
            "System.Text.StringBuilder", out var assembly, out var symbols, out var diagnostics, out _);
        if (!compiled) throw new InvalidOperationException(string.Join("; ", diagnostics.Select(item => $"{item.Line}: {item.Message}")));
        var context = new AssemblyLoadContext("GuardTest", isCollectible: true);
        var loaded = context.LoadFromStream(new MemoryStream(assembly), new MemoryStream(symbols));
        return (loaded.GetType("Script")!.GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)!, context);
    }

    private static object? Run(string source, Action? check = null, bool profile = false, ScriptProfileData? profileOut = null,
        StringBuilder? script = null, Func<int>? clock = null)
    {
        var (execute, context) = Load(source);
        try
        {
            using var guard = ScriptExecutionGuard.Enter(check, profile, clock);
            try
            {
                return execute.Invoke(null, [script ?? new StringBuilder()]);
            }
            finally
            {
                if (profileOut is not null)
                {
                    var built = guard.BuildProfile(1, 2, 3);
                    profileOut.Loops = built.Loops;
                    profileOut.Stages = built.Stages;
                }
            }
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public async Task InfiniteLoopIsCancelledCooperatively()
    {
        Stopwatch? clock = null;
        long stoppedAt = -1;
        void Check()
        {
            clock ??= Stopwatch.StartNew();
            if (clock.ElapsedMilliseconds <= 50) return;
            stoppedAt = clock.ElapsedMilliseconds;
            throw new OperationCanceledException();
        }
        Exception? caught = null;
        try
        {
            Run("public static class Script { public static object Execute(System.Text.StringBuilder ctx) { while (true) { } } }", Check);
        }
        catch (TargetInvocationException exception)
        {
            caught = exception.InnerException;
        }
        await Assert.That(caught is OperationCanceledException).IsTrue();
        await Assert.That(stoppedAt).IsGreaterThan(50);
        await Assert.That(stoppedAt).IsLessThan(2000);
    }

    // Each body appends one character, so the script length counts finished iterations and drives the clock.
    private const string SheetLoop = """
public static class Script
{
    public static object Execute(System.Text.StringBuilder ctx)
    {
        for (var i = 0; i < 376; i++) ctx.Append('x');
        return null;
    }
}
""";

    private static OperationCanceledException? Cancelled(string source, Action check, StringBuilder? script = null, Func<int>? clock = null)
    {
        try
        {
            Run(source, check, script: script, clock: clock);
            return null;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is OperationCanceledException cancelled)
        {
            return cancelled;
        }
    }

    [Test]
    public async Task SlowLoopStopsAfterTheIterationThatEndsPastTheLimit()
    {
        const int bodyMs = 5000;
        var script = new StringBuilder();
        var cancelled = Cancelled(SheetLoop,
            () => CodeSource.ThrowIfCancellationRequested(false, TimeSpan.FromMilliseconds(script.Length * bodyMs), 12),
            script, () => script.Length * bodyMs);
        await Assert.That(cancelled?.Message).IsEqualTo("Script exceeded max_seconds=12 after 15.000 seconds.");
        await Assert.That(script.Length).IsEqualTo(3);
    }

    [Test]
    public async Task ExternalCancellationStopsTheNextSlowIteration()
    {
        const int bodyMs = 5000;
        var script = new StringBuilder();
        var cancelled = Cancelled(SheetLoop,
            () => CodeSource.ThrowIfCancellationRequested(script.Length >= 100, TimeSpan.FromMilliseconds(script.Length * bodyMs), null),
            script, () => script.Length * bodyMs);
        await Assert.That(cancelled?.Message).IsEqualTo("Script cancelled after 500.000 seconds.");
        await Assert.That(script.Length).IsEqualTo(100);
    }

    // The work loop runs until the check throws at 100 ms on a clock that moves 10 ms per tick. Cleanup appends one 'c' per iteration.
    private static (OperationCanceledException? Cancelled, int Cleaned) RunCleanup(string body, string members = "")
    {
        var script = new StringBuilder();
        var now = 0;
        var cancelled = Cancelled("public static class Script { " + members +
            " public static object Execute(System.Text.StringBuilder ctx) { " + body + " return null; } }",
            () => { if (now >= 100) throw new OperationCanceledException(); }, script, () => now += 10);
        return (cancelled, script.ToString().Count(character => character == 'c'));
    }

    private const string CleanLoop = "for (var i = 0; i < 20; i++) ctx.Append('c'); ";

    [Test]
    [Arguments("try { while (true) { } } finally { " + CleanLoop + "}", "")]
    [Arguments("try { while (true) { } } finally { Clean(ctx); }", "static void Clean(System.Text.StringBuilder ctx) { " + CleanLoop + "}")]
    [Arguments("try { while (true) { } } finally { try { } finally { } " + CleanLoop + "}", "")]
    [Arguments("try { while (true) { } } finally { System.Threading.Tasks.Task.Run(() => { " + CleanLoop + "}).Wait(); }", "")]
    [Arguments("using (new Owner { ctx = ctx }) { while (true) { } }",
        "class Owner : System.IDisposable { public System.Text.StringBuilder ctx; public void Dispose() { " + CleanLoop + "} }")]
    [Arguments("Work(ctx).GetAwaiter().GetResult();", "static async System.Threading.Tasks.Task Work(System.Text.StringBuilder ctx) { " +
        "try { while (true) { } } finally { await System.Threading.Tasks.Task.Yield(); " + CleanLoop + "} }")]
    public async Task FiniteCleanupCompletesAfterACancellation(string body, string members)
    {
        var (cancelled, cleaned) = RunCleanup(body, members);
        await Assert.That(cancelled).IsNotNull();
        await Assert.That(cleaned).IsEqualTo(20);
    }

    [Test]
    public async Task EndlessCleanupIsStoppedAfterTheGracePeriod()
    {
        var (cancelled, cleaned) = RunCleanup("try { while (true) { } } finally { while (true) ctx.Append('c'); }");
        await Assert.That(cancelled).IsNotNull();
        await Assert.That(cleaned).IsEqualTo(ScriptExecutionGuard.CleanupGraceMs / 10 - 1);
    }

    [Test]
    public async Task CancellationDuringCleanupStopsTheNextOrdinaryLoop()
    {
        var (cancelled, cleaned) = RunCleanup("try { } finally { " + CleanLoop + "} while (true) ctx.Append('c');");
        await Assert.That(cancelled).IsNotNull();
        await Assert.That(cleaned).IsEqualTo(20);
    }

    [Test]
    public async Task LoopInACatchBlockStaysStopped()
    {
        var (cancelled, cleaned) = RunCleanup("try { while (true) { } } catch (System.OperationCanceledException) { " + CleanLoop + "}");
        await Assert.That(cancelled).IsNotNull();
        await Assert.That(cleaned).IsEqualTo(0);
    }

    [Test]
    public async Task SwallowedCancellationStillStopsTheOuterLoop()
    {
        const string source = """
public static class Script
{
    public static object Execute(System.Text.StringBuilder ctx)
    {
        for (var i = 0; i < 376; i++)
        {
            try
            {
                for (var j = 0; j < 10; j++) ctx.Append('x');
            }
            catch (System.Exception) { }
        }
        return null;
    }
}
""";
        var script = new StringBuilder();
        var thrown = 0;
        var cancelled = Cancelled(source, () =>
        {
            // Only the first check past the limit throws, so the outer stop comes from the scope itself.
            if (script.Length < 25 || thrown > 0) return;
            thrown++;
            throw new OperationCanceledException("stopped");
        }, script, () => script.Length * 100);
        await Assert.That(cancelled?.Message).IsEqualTo("stopped");
        await Assert.That(thrown).IsEqualTo(1);
        await Assert.That(script.Length).IsEqualTo(25);
    }

    [Test]
    public async Task TightLoopStopsOnMaxSeconds()
    {
        const string source = """
public static class Script
{
    public static object Execute(System.Text.StringBuilder ctx)
    {
        for (var i = 0; i < int.MaxValue; i++) { }
        return null;
    }
}
""";
        // The first check starts 0.9 seconds in, so the real clock needs only 100 ms to reach the one-second limit.
        Stopwatch? elapsed = null;
        var checks = 0;
        var cancelled = Cancelled(source, () =>
        {
            elapsed ??= Stopwatch.StartNew();
            checks++;
            CodeSource.ThrowIfCancellationRequested(false, elapsed.Elapsed + TimeSpan.FromMilliseconds(900), 1);
        });
        await Assert.That(cancelled is not null).IsTrue();
        await Assert.That(checks).IsGreaterThan(1);
        await Assert.That(cancelled!.Message).StartsWith("Script exceeded max_seconds=1 after ");
    }

    [Test]
    public async Task FastLoopChecksOncePerIntervalAcrossClockWrap()
    {
        var script = new StringBuilder();
        var checkedAt = new List<int>();
        Run(SheetLoop, () => checkedAt.Add(script.Length), script: script, clock: () => unchecked(int.MaxValue - 75 + script.Length));
        await Assert.That(checkedAt.SequenceEqual([0, 50, 100, 150, 200, 250, 300, 350])).IsTrue();
        await Assert.That(script.Length).IsEqualTo(376);
    }

    [Test]
    public async Task AllLoopShapesComputeExactResults()
    {
        const string source = """
public static class Script
{
    public static object Execute(System.Text.StringBuilder ctx)
    {
        var total = 0;
        for (var i = 0; i < 4; i++)
            for (var j = 0; j < 3; j++) total++;
        foreach (var item in new[] { 1, 2, 3 }) total += item;
        var w = 0;
        while (w < 5) w++;
        total += w;
        var d = 0;
        do d++; while (d < 2);
        total += d;
        for (var k = 0; k < 6; k++)
        {
            switch (k % 3)
            {
                case 0: total += 100; break;
                default: total += 1; break;
            }
        }
        System.Func<int, int> sum = n => { var s = 0; for (var q = 0; q < n; q++) s += q; return s; };
        total += sum(5);
        return total;
    }
}
""";
        // 12 + 6 + 5 + 2 + (200 + 4) + 10
        await Assert.That(Run(source)).IsEqualTo(239);
    }

    [Test]
    public async Task CompileErrorsAndStackTracesKeepOriginalLines()
    {
        var compiled = ScriptCompilerHost.Compile(
            "#line 1 \"submitted.cs\"\npublic static class Script\n{\n    public static object Execute(System.Text.StringBuilder ctx)\n    {\n        for (var i = 0; i < 2; i++)\n            missing();\n        return 1;\n    }\n}",
            "McpScript_Lines", "none", References(), null, out _, out _, out var diagnostics, out _);
        await Assert.That(compiled).IsFalse();
        await Assert.That(diagnostics[0].Line).IsEqualTo(6);

        const string source = """
public static class Script
{
    public static object Execute(System.Text.StringBuilder ctx)
    {
        var x = 0;
        while (x < 3)
            x++;
        for (var i = 0; i < 2; i++)
        {
            if (i == 1) throw new System.InvalidOperationException("boom");
        }
        return x;
    }
}
""";
        string? trace = null;
        try
        {
            Run(source);
        }
        catch (TargetInvocationException exception)
        {
            trace = exception.InnerException!.StackTrace;
        }
        await Assert.That(trace!.Contains("submitted.cs:line 10", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task ProfileRecordsLoopIterationsAndStages()
    {
        const string source = """
public static class Script
{
    public static object Execute(System.Text.StringBuilder ctx)
    {
        var n = 0;
        using (RevitModelMcp.Core.Control.ScriptExecutionGuard.Stage("phase")) { }
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 4; j++) n++;
        return n;
    }
}
""";
        var profile = new ScriptProfileData();
        await Assert.That(Run(source, null, true, profile)).IsEqualTo(12);
        await Assert.That(profile.Loops!.Select(item => (item.Line, item.Iterations)).ToList())
            .IsEquivalentTo(new List<(int, long)> { (7, 3), (8, 12) });
        await Assert.That(profile.Stages!.Single().Name).IsEqualTo("phase");

        var plain = new ScriptProfileData();
        Run(source, null, false, plain);
        await Assert.That(plain.Loops).IsNull();
        await Assert.That(plain.Stages).IsNull();
    }

    [Test]
    [Timeout(20_000)]
    public async Task LoopInATaskIsCancelled(CancellationToken timeout)
    {
        // The 5 second bound only keeps an unguarded worker from running forever.
        const string source = """
public static class Script
{
    public static object Execute(System.Text.StringBuilder ctx)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        System.Threading.Tasks.Task.Run(() => { while (watch.ElapsedMilliseconds < 5000) { } }).Wait();
        return null;
    }
}
""";
        var elapsed = Stopwatch.StartNew();
        Exception? caught = null;
        try
        {
            Run(source, () => CodeSource.ThrowIfCancellationRequested(elapsed.ElapsedMilliseconds > 100, elapsed.Elapsed, null));
        }
        catch (TargetInvocationException exception)
        {
            caught = CodeSource.ScriptFailure(exception.InnerException!);
        }
        await Assert.That(caught is OperationCanceledException).IsTrue();
        await Assert.That(caught!.Message).StartsWith("Script cancelled after ");
    }

    [Test]
    public async Task OnlyTasksAreStoppedOffTheScriptThread()
    {
        static Exception? Loop()
        {
            try
            {
                for (var index = 0; index < 1000; index++) ScriptExecutionGuard.Tick(1);
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }
        Exception? script, thread = null, workItem = null, task;
        using (var done = new ManualResetEventSlim())
        using (ScriptExecutionGuard.Enter(() => throw new OperationCanceledException(), false))
        {
            script = Loop();
            var raw = new Thread(() => thread = Loop());
            raw.Start();
            raw.Join();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                workItem = Loop();
                done.Set();
            });
            done.Wait();
            var started = Task.Run(Loop);
            ((IAsyncResult)started).AsyncWaitHandle.WaitOne();
            task = started.Result;
        }
        await Assert.That(script is OperationCanceledException).IsTrue();
        await Assert.That(thread).IsNull();
        await Assert.That(workItem).IsNull();
        await Assert.That(task is OperationCanceledException).IsTrue();
    }

    [Test]
    public async Task CallbackAfterACancelledScriptIsNotStopped()
    {
        var stopped = false;
        Exception? late = null;
        // A raw thread, because the test itself runs inside a task.
        var thread = new Thread(() =>
        {
            ExecutionContext? captured;
            using (ScriptExecutionGuard.Enter(() => throw new OperationCanceledException(), false))
            {
                captured = ExecutionContext.Capture();
                try { ScriptExecutionGuard.Tick(1); }
                catch (OperationCanceledException) { stopped = true; }
            }
            // A UI message loop runs a posted callback on the same thread with the script's execution context.
            try { ExecutionContext.Run(captured!, _ => ScriptExecutionGuard.Tick(1), null); }
            catch (OperationCanceledException exception) { late = exception; }
        });
        thread.Start();
        thread.Join();
        await Assert.That(stopped).IsTrue();
        await Assert.That(late).IsNull();
    }

    [Test]
    public async Task TaskThatOutlivesItsScriptNeverUsesALaterScope()
    {
        using var release = new ManualResetEventSlim();
        var firstChecks = 0;
        var secondChecks = 0;
        Task leaked;
        using (ScriptExecutionGuard.Enter(() => firstChecks++, true))
            leaked = Task.Run(() =>
            {
                release.Wait();
                for (var index = 0; index < 1000; index++) ScriptExecutionGuard.Tick(1);
            });
        ScriptProfileData profile;
        using (var second = ScriptExecutionGuard.Enter(() => { secondChecks++; throw new OperationCanceledException(); }, true))
        {
            release.Set();
            ((IAsyncResult)leaked).AsyncWaitHandle.WaitOne();
            profile = second.BuildProfile(0, 0, 0);
        }
        await leaked;
        await Assert.That(firstChecks).IsEqualTo(0);
        await Assert.That(secondChecks).IsEqualTo(0);
        await Assert.That(profile.Loops).IsNull();
    }

    [Test]
    public async Task ProfileCountsOnlyTheScriptThread()
    {
        ScriptProfileData profile;
        using (var guard = ScriptExecutionGuard.Enter(null, true))
        {
            var worker = new Thread(() =>
            {
                for (var index = 0; index < 1000; index++) ScriptExecutionGuard.Tick(2);
            });
            worker.Start();
            for (var index = 0; index < 1000; index++) ScriptExecutionGuard.Tick(1);
            worker.Join();
            profile = guard.BuildProfile(0, 0, 0);
        }
        var loop = profile.Loops!.Single();
        await Assert.That((loop.Line, loop.Iterations)).IsEqualTo((1, 1000L));
    }

    [Test]
    public async Task ScriptFailureKeepsOtherTaskErrors()
    {
        var mixed = new AggregateException(new OperationCanceledException(), new InvalidOperationException("boom"));
        await Assert.That(ReferenceEquals(CodeSource.ScriptFailure(mixed), mixed)).IsTrue();
        var single = new InvalidOperationException("boom");
        await Assert.That(ReferenceEquals(CodeSource.ScriptFailure(single), single)).IsTrue();
    }

    [Test]
    public async Task CancelledTasksCountAsCancellation()
    {
        var cancelled = new TaskCanceledException();
        await Assert.That(CodeSource.IsCancellation(cancelled)).IsTrue();
        await Assert.That(CodeSource.IsCancellation(new AggregateException(cancelled))).IsTrue();
        await Assert.That(CodeSource.IsCancellation(new AggregateException(cancelled, new InvalidOperationException()))).IsFalse();
        await Assert.That(CodeSource.IsCancellation(new InvalidOperationException("cancelled"))).IsFalse();
    }

    [Test]
    public async Task FailedInitializerIsFoundInsideOtherErrors()
    {
        var failed = new TypeInitializationException("Script", new OperationCanceledException());
        await Assert.That(CodeSource.IsFailedInitializer(new System.Reflection.TargetInvocationException(failed))).IsTrue();
        await Assert.That(CodeSource.IsFailedInitializer(new AggregateException(new InvalidOperationException(), failed))).IsTrue();
        await Assert.That(CodeSource.IsFailedInitializer(new System.Reflection.TargetInvocationException(new OperationCanceledException()))).IsFalse();
    }

    [Test]
    public async Task ReadingALazyResultStopsOnCancellation()
    {
        var read = 0;
        string? stopped = null;
        using (ScriptExecutionGuard.Enter(() =>
        {
            if (read >= 100) throw new OperationCanceledException("stopped");
        }, false, () => read))
        {
            // LINQ has no guarded loop, so only the reader can stop it.
            var result = Enumerable.Range(0, 100_000).Select(item => read = item);
            try
            {
                CodeResultLimiter.Limit(result, value => value);
            }
            catch (OperationCanceledException exception)
            {
                stopped = exception.Message;
            }
        }
        await Assert.That(stopped).IsEqualTo("stopped");
        await Assert.That(read).IsBetween(100, 150);
    }

    [Test]
    public async Task StagesAreTotaledByNameAndBounded()
    {
        ScriptProfileData profile;
        using (var guard = ScriptExecutionGuard.Enter(null, true))
        {
            for (var index = 0; index < 500; index++)
                using (ScriptExecutionGuard.Stage("repeated")) { }
            using (ScriptExecutionGuard.Stage("slow")) Thread.Sleep(20);
            using (ScriptExecutionGuard.Stage(new string('n', 5000))) { }
            for (var index = 0; index < 150; index++)
                using (ScriptExecutionGuard.Stage("stage " + index)) { }
            profile = guard.BuildProfile(0, 0, 0);
        }
        await Assert.That(profile.Stages!.Count).IsEqualTo(ScriptExecutionGuard.MaxStageNames);
        await Assert.That((profile.Stages[0].Name, profile.Stages[0].Count)).IsEqualTo(("repeated", 500L));
        await Assert.That(profile.Stages[1].ElapsedMs).IsGreaterThanOrEqualTo(15);
        await Assert.That(profile.Stages[2].Name.Length).IsEqualTo(ScriptExecutionGuard.MaxStageNameLength);
        await Assert.That(profile.StagesOmitted).IsEqualTo(53L);
    }

    [Test]
    public async Task ProfileSurvivesJsonRoundTrip()
    {
        var data = new ActionResultData
        {
            Profile = new ScriptProfileData
            {
                CompileMs = 1,
                ExecuteMs = 2,
                FinalizeMs = 3,
                Loops = [new ScriptLoopProfile { Line = 4, Iterations = 5 }],
                Stages = [new ScriptStageProfile { Name = "s", ElapsedMs = 6 }]
            }
        };
        var serializer = new DataContractJsonSerializer(typeof(ActionResultData));
        using var stream = new MemoryStream();
        serializer.WriteObject(stream, data);
        stream.Position = 0;
        var copy = (ActionResultData)serializer.ReadObject(stream)!;
        await Assert.That(copy.Profile!.ExecuteMs).IsEqualTo(2);
        await Assert.That(copy.Profile.Loops![0].Iterations).IsEqualTo(5);
        await Assert.That(copy.Profile.Stages![0].Name).IsEqualTo("s");
    }
}
