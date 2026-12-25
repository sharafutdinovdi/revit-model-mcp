using System.Collections.Concurrent;
using System.Reflection;

namespace RevitModelMcp.Core.Control;

/// <summary>Public types of one assembly and the relations between them. Built once per assembly and reused by every lookup.</summary>
internal sealed class ApiAssemblyIndex
{
    private static readonly ConcurrentDictionary<Assembly, Lazy<ApiAssemblyIndex>> Cache = new();

    // An Add method on the type itself is arithmetic (XYZ.Add), not a factory.
    private static readonly string[] SelfFactoryVerbs = ["Create", "New", "Clone", "Duplicate", "Copy", "Finish"];
    private static readonly string[] FactoryVerbs = [.. SelfFactoryVerbs, "Add", "Insert", "Append", "Place"];
    private static readonly string[] RetrievalVerbs = ["Get", "Find", "Lookup", "Open", "Pick"];

    private readonly Lazy<TypeRelations> _relations;

    private ApiAssemblyIndex(Assembly assembly)
    {
        Name = assembly.GetName().Name ?? "Assembly";
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException exception) { types = exception.Types; }
        Types = types.OfType<Type>().Where(type => type.IsVisible).ToArray();
        MissingTypes = types.Count(type => type is null);
        _relations = new Lazy<TypeRelations>(ReadRelations);
    }

    public string Name { get; }
    public Type[] Types { get; }
    public int MissingTypes { get; }

    /// <summary>Read on the first full type lookup, so searches never pay for it.</summary>
    public TypeRelations Relations => _relations.Value;

    public static ApiAssemblyIndex For(Assembly assembly) =>
        Cache.GetOrAdd(assembly, item => new Lazy<ApiAssemblyIndex>(() => new ApiAssemblyIndex(item))).Value;

    internal sealed class TypeRelations
    {
        public Dictionary<Type, List<MethodInfo>> StaticFactories { get; } = [];
        public Dictionary<Type, List<MethodInfo>> InstanceFactories { get; } = [];
        public Dictionary<Type, List<MethodInfo>> RetrievalMethods { get; } = [];
        public Dictionary<Type, List<Type>> DerivedTypes { get; } = [];
        public HashSet<string> SharedNames { get; } = new(StringComparer.Ordinal);
        public int UnreadableTypes { get; set; }
    }

    private TypeRelations ReadRelations()
    {
        var relations = new TypeRelations();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in Types)
        {
            if (!names.Add(type.Name)) relations.SharedNames.Add(type.Name);
            try
            {
                if (type.BaseType is { } parent) Add(relations.DerivedTypes, parent, type);
                if (type.IsEnum) continue;
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (method.IsSpecialName) continue;
                    var returned = method.ReturnType;
                    if (StartsWithVerb(method.Name, returned == type ? SelfFactoryVerbs : FactoryVerbs))
                        Add(method.IsStatic ? relations.StaticFactories : relations.InstanceFactories, returned, method);
                    else if (StartsWithVerb(method.Name, RetrievalVerbs))
                        Add(relations.RetrievalMethods, ItemType(returned), method);
                }
            }
            catch (Exception exception) when (exception is IOException or TypeLoadException or BadImageFormatException)
            {
                // A signature can name an assembly that is not installed, for example a WPF one. The rest stays usable.
                relations.UnreadableTypes++;
            }
        }
        return relations;
    }

    /// <summary>Returns the item type of an array or a generic collection, or the type itself.</summary>
    private static Type ItemType(Type type) => type.IsArray ? type.GetElementType()!
        : type.IsGenericType && type.Namespace == "System.Collections.Generic" && type.GetGenericArguments() is [var item] ? item : type;

    /// <summary>Matches a whole leading word: "Add" matches AddLeader but not Address.</summary>
    private static bool StartsWithVerb(string name, string[] verbs) => verbs.Any(verb =>
        name.StartsWith(verb, StringComparison.OrdinalIgnoreCase) && (name.Length == verb.Length || !char.IsLower(name[verb.Length])));

    private static void Add<T>(Dictionary<Type, List<T>> index, Type key, T value)
    {
        if (!index.TryGetValue(key, out var values)) index[key] = values = [];
        values.Add(value);
    }
}
