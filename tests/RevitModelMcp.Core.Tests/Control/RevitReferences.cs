using System.Reflection;

namespace RevitModelMcp.Core.Tests.Control;

/// <summary>Reads Revit reference assemblies from the package cache as metadata only.</summary>
internal static class RevitReferences
{
    private static readonly string[] Platform =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(File.Exists).ToArray();

    /// <summary>The oldest and newest supported years; their packages are downloaded with the test project.</summary>
    public static readonly (int Year, string Version, string Framework)[] Years =
        [(2022, "2022.1.1", "net48"), (2027, "2027.0.0", "net10.0-windows7.0")];

    private static readonly Dictionary<int, Lazy<Assembly[]>> Loaded = Years.ToDictionary(item => item.Year, item => new Lazy<Assembly[]>(() =>
    {
        var paths = Paths(item.Year);
        var context = new MetadataLoadContext(new PathAssemblyResolver(Platform.Concat(paths)));
        return paths.Select(context.LoadFromAssemblyPath).ToArray();
    }));

    public static string[] Paths(int year)
    {
        var root = typeof(RevitReferences).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(item => item.Key == "NuGetPackageRoot").Value!;
        var (_, version, framework) = Years.Single(item => item.Year == year);
        return new[] { "RevitAPI", "RevitAPIUI" }
            .Select(name => Path.Combine(root, "nice3point.revit.api." + name.ToLowerInvariant(), version, "ref", framework, name + ".dll")).ToArray();
    }

    public static string[] CompileReferences(int year) => [.. Platform, .. Paths(year)];

    public static Assembly[] Load(int year) => Loaded[year].Value;
}
