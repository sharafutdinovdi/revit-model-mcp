using System.Reflection;
#if !NETFRAMEWORK
using System.IO;
using System.Runtime.Loader;
#endif

namespace RevitModelMcp.Control;

internal delegate bool CompileScript(string source, string assemblyName, string transaction, string[] references,
    string? entryContextType, out byte[] assembly, out byte[] symbols,
    out (int Line, int Column, string Id, string Message)[] diagnostics, out bool entryValid);

internal delegate bool CheckScript(string source, string assemblyName, string[] references, string entryContextType,
    out (int Line, int Column, string Id, string Message, string? Symbol, string? Receiver, (string Name, string Kind, string? Signature)[] NearMatches)[] errors,
    out (int Line, int Column, string Id, string Message)[] warnings, out bool entryValid);

internal delegate (int Line, string RuleId, string Member, string Severity, string Category, string Confidence, string Message, string SuggestedFix)[]
    AnalyzeGotchasScript(string source, string transaction, int revitYear, string[] references);

internal delegate ((int Line, string Key)[] Symbols, (int Line, string Name, bool HasReceiver, string? Owner, string? OwnerName)[] Unbound)
    FindRevitSymbolsScript(string source, string[] references);

/// <summary>Reaches the Roslyn-based script compiler; on .NET 8+ it lives in its own load context.</summary>
internal static class ScriptCompilerHost
{
#if NETFRAMEWORK
    internal static CompileScript Compile { get; } = ScriptCompilation.Compile;

    internal static CheckScript Check { get; } = ScriptCompilation.Check;

    internal static AnalyzeGotchasScript AnalyzeGotchas { get; } = ScriptCompilation.AnalyzeGotchas;

    internal static FindRevitSymbolsScript FindRevitSymbols { get; } = ScriptCompilation.FindRevitSymbols;

    internal static bool IsCompilerAssembly(Assembly assembly) => false;
#else
    private static readonly Lazy<Type> CompilationType = new(() =>
        RoslynLoadContext.Instance.LoadFromAssemblyName(new AssemblyName("RevitModelMcp.ScriptCompiler"))
            .GetType("RevitModelMcp.Control.ScriptCompilation", throwOnError: true)!);

    private static readonly Lazy<CompileScript> LoadedCompile = new(() => Bind<CompileScript>("Compile"));
    private static readonly Lazy<AnalyzeGotchasScript> LoadedAnalyze = new(() => Bind<AnalyzeGotchasScript>("AnalyzeGotchas"));
    private static readonly Lazy<CheckScript> LoadedCheck = new(() => Bind<CheckScript>("Check"));
    private static readonly Lazy<FindRevitSymbolsScript> LoadedSymbols = new(() => Bind<FindRevitSymbolsScript>("FindRevitSymbols"));

    private static T Bind<T>(string name) where T : Delegate
    {
        var type = CompilationType.Value;
        var method = type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(type.FullName, name);
        return method.CreateDelegate<T>();
    }

    internal static CompileScript Compile => LoadedCompile.Value;

    internal static AnalyzeGotchasScript AnalyzeGotchas => LoadedAnalyze.Value;

    internal static CheckScript Check => LoadedCheck.Value;

    internal static FindRevitSymbolsScript FindRevitSymbols => LoadedSymbols.Value;

    internal static bool IsCompilerAssembly(Assembly assembly) =>
        AssemblyLoadContext.GetLoadContext(assembly) is RoslynLoadContext;
#endif
}

#if !NETFRAMEWORK
/// <summary>Keeps Roslyn and its dependencies away from the assemblies other Revit add-ins load.</summary>
internal sealed class RoslynLoadContext : AssemblyLoadContext
{
    internal static RoslynLoadContext Instance { get; } = new();

    internal string Directory { get; } =
        Path.Combine(Path.GetDirectoryName(typeof(RoslynLoadContext).Assembly.Location)!, "roslyn");

    private RoslynLoadContext() : base("ModelMcp.Roslyn")
    {
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is null) return null;
        var path = string.IsNullOrEmpty(assemblyName.CultureName)
            ? Path.Combine(Directory, assemblyName.Name + ".dll")
            : Path.Combine(Directory, assemblyName.CultureName, assemblyName.Name + ".dll");
        return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
    }
}
#endif
