using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using RevitModelMcp.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class RoslynIsolationTests
{
    private const string ValidScript = "public static class Script { public static object Execute(System.Text.StringBuilder ctx) => ctx.Length; }";

    private static string[] References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(File.Exists).ToArray();

    private static bool Compile(string source, out byte[] assembly, out (int Line, int Column, string Id, string Message)[] diagnostics,
        out bool entryValid) =>
        ScriptCompilerHost.Compile(source, "McpScript_Test", "none", References(), "System.Text.StringBuilder",
            out assembly, out _, out diagnostics, out entryValid);

    [Test]
    public async Task ValidSourceCompilesAndKeepsRoslynOutOfDefaultContext()
    {
        var compiled = Compile(ValidScript, out var assembly, out var diagnostics, out var entryValid);
        var defaultNames = AssemblyLoadContext.Default.Assemblies.Select(item => item.GetName().Name).ToList();
        var roslynNames = RoslynLoadContext.Instance.Assemblies.Select(item => item.GetName().Name).ToList();
        await Assert.That(compiled).IsTrue();
        await Assert.That(assembly.Length).IsGreaterThan(0);
        await Assert.That(diagnostics.Length).IsEqualTo(0);
        await Assert.That(entryValid).IsTrue();
        await Assert.That(defaultNames.Contains("Microsoft.CodeAnalysis")).IsFalse();
        await Assert.That(defaultNames.Contains("Microsoft.CodeAnalysis.CSharp")).IsFalse();
        await Assert.That(roslynNames.Contains("Microsoft.CodeAnalysis")).IsTrue();
        await Assert.That(roslynNames.Contains("Microsoft.CodeAnalysis.CSharp")).IsTrue();
    }

    [Test]
    public async Task BrokenSourceReturnsErrorDiagnostics()
    {
        var compiled = Compile("public static class Script { public static object Execute(System.Text.StringBuilder ctx) => missing; }",
            out var assembly, out var diagnostics, out var entryValid);
        await Assert.That(compiled).IsFalse();
        await Assert.That(assembly.Length).IsEqualTo(0);
        await Assert.That(entryValid).IsFalse();
        await Assert.That(diagnostics.Length).IsGreaterThan(0);
        await Assert.That(diagnostics[0].Id.StartsWith("CS", StringComparison.Ordinal)).IsTrue();
        await Assert.That(diagnostics[0].Line).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    [Arguments("public class Script { public object Execute(System.Text.StringBuilder ctx) => 1; }")]
    [Arguments("public static class Script { public static int Execute(System.Text.StringBuilder ctx) => 1; }")]
    public async Task WrongEntrySignatureCompilesButIsInvalid(string source)
    {
        var compiled = Compile(source, out _, out _, out var entryValid);
        await Assert.That(compiled).IsTrue();
        await Assert.That(entryValid).IsFalse();
    }

    [Test]
    public async Task EmittedAssemblyRunsAndUnloadsFromCollectibleContext()
    {
        Compile(ValidScript, out var assembly, out _, out _);
        var (result, reference) = RunAndRelease(assembly);
        await Assert.That(result).IsEqualTo(5);
        for (var attempt = 0; attempt < 10 && reference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        await Assert.That(reference.IsAlive).IsFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (object? Result, WeakReference Reference) RunAndRelease(byte[] assembly)
    {
        var context = new AssemblyLoadContext("McpScriptTest", isCollectible: true);
        var loaded = context.LoadFromStream(new MemoryStream(assembly));
        var execute = loaded.GetType("Script")!.GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)!;
        var result = execute.Invoke(null, [new System.Text.StringBuilder("hello")]);
        var reference = new WeakReference(context);
        context.Unload();
        return (result, reference);
    }
}
