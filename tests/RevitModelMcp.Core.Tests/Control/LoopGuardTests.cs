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

    private static object? Run(string source, Action? check = null, bool profile = false, ScriptProfileData? profileOut = null)
    {
        var (execute, context) = Load(source);
        try
        {
            using var guard = ScriptExecutionGuard.Enter(check, profile);
            try
            {
                return execute.Invoke(null, [new StringBuilder()]);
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
    public async Task ProfileSurvivesJsonRoundTrip()
    {
        var data = new ActionResultData
        {
            Profile = new ScriptProfileData
            {
                CompileMs = 1, ExecuteMs = 2, FinalizeMs = 3,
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
