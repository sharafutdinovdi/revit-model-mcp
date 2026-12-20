using System.Reflection;
#if !NETFRAMEWORK
using System.IO;
using System.Runtime.Loader;
#endif

namespace RevitModelMcp.Control;

internal delegate bool CompileScript(string source, string assemblyName, string transaction, string[] references,
    string? entryContextType, out byte[] assembly, out byte[] symbols,
    out (int Line, int Column, string Id, string Message)[] diagnostics, out bool entryValid);

internal delegate bool CheckScript(string source, string assemblyName, string transaction, string[] references,
    string entryContextType,
    out (int Line, int Column, string Id, string Message, string? Symbol)[] errors,
    out (int Line, int Column, string Id, string Message, string? Symbol)[] warnings, out bool entryValid);

/// <summary>Reaches the Roslyn-based script compiler; on .NET 8+ it lives in its own load context.</summary>
internal static class ScriptCompilerHost
{
#if NETFRAMEWORK
    internal static CompileScript Compile { get; } = ScriptCompilation.Compile;

    internal static CheckScript Check { get; } = ScriptCompilation.Check;

    internal static bool IsCompilerAssembly(Assembly assembly) => false;
#else
    private static readonly Lazy<CompileScript> Loaded = new(() =>
    {
        var assembly = RoslynLoadContext.Instance.LoadFromAssemblyName(new AssemblyName("RevitModelMcp.ScriptCompiler"));
        var type = assembly.GetType("RevitModelMcp.Control.ScriptCompilation", throwOnError: true)!;
        var method = type.GetMethod("Compile", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(type.FullName, "Compile");
        return method.CreateDelegate<CompileScript>();
    });

    private static readonly Lazy<CheckScript> LoadedCheck = new(() =>
    {
        var assembly = RoslynLoadContext.Instance.LoadFromAssemblyName(new AssemblyName("RevitModelMcp.ScriptCompiler"));
        var type = assembly.GetType("RevitModelMcp.Control.ScriptCompilation", throwOnError: true)!;
        var method = type.GetMethod("Check", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(type.FullName, "Check");
        return method.CreateDelegate<CheckScript>();
    });

    internal static CompileScript Compile => Loaded.Value;

    internal static CheckScript Check => LoadedCheck.Value;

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
