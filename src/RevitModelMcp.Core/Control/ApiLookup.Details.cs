using System.Reflection;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

/// <summary>Metadata that only full lookups return.</summary>
public static partial class ApiLookup
{
    /// <summary>Groups the ways to obtain an instance. Methods qualify by return type first, then by their leading verb.</summary>
    private static ApiCreationInfo? Creation(Type type, List<ApiAssemblyIndex> indexes, bool includeObsolete, List<string> truncated)
    {
        if (type.IsEnum) return null;
        var constructors = type.IsAbstract ? [] : type.GetConstructors()
            .Where(constructor => includeObsolete || !Obsolete(constructor).Present)
            .OrderBy(constructor => constructor.GetParameters().Length)
            .Select(constructor => "new " + FormatType(type) + ParameterList(constructor)).ToList();
        var creation = new ApiCreationInfo
        {
            Constructors = Bound(constructors, CreationLimit, "constructors", truncated),
            StaticFactories = Methods(relations => relations.StaticFactories, "staticFactories"),
            InstanceFactories = Methods(relations => relations.InstanceFactories, "instanceFactories"),
            RetrievalMethods = Methods(relations => relations.RetrievalMethods, "retrievalMethods")
        };
        return creation == new ApiCreationInfo() ? null : creation;

        List<string>? Methods(Func<ApiAssemblyIndex.TypeRelations, Dictionary<Type, List<MethodInfo>>> select, string list) =>
            Bound(indexes.SelectMany(index => select(index.Relations).TryGetValue(type, out var methods) ? methods : [])
                .Where(method => includeObsolete || !Obsolete(method).Present)
                .OrderBy(method => method.ReturnType == type ? 0 : 1)
                .ThenBy(method => method.DeclaringType == type ? 0 : 1)
                .ThenBy(method => method.DeclaringType!.FullName, StringComparer.Ordinal)
                .ThenBy(method => method.Name, StringComparer.Ordinal)
                .ThenBy(method => method.GetParameters().Length)
                .Select(method => CompactSignature(method, indexes)).ToList(), CreationLimit, list, truncated);
    }

    /// <summary>Writes "Return Type.Method(parameters)", with the last namespace part when two types share the simple name.</summary>
    private static string CompactSignature(MethodInfo method, List<ApiAssemblyIndex> indexes)
    {
        var owner = method.DeclaringType!;
        var name = FormatType(owner);
        if (owner.Namespace is { } space && indexes.Any(index => index.Relations.SharedNames.Contains(owner.Name)))
            name = space[(space.LastIndexOf('.') + 1)..] + "." + name;
        return FormatType(method.ReturnType) + " " + name + "." + method.Name + ParameterList(method);
    }

    private static string ParameterList(MethodBase method) => "(" + string.Join(", ", method.GetParameters().Select(FormatParameter)) + ")";

    private static List<ApiRelatedType> RelatedTypes(Type type, List<ApiAssemblyIndex> indexes, HashSet<Type> known)
    {
        var related = new List<ApiRelatedType>();
        if (type.BaseType is { } parent && known.Contains(parent)) related.Add(Related(parent, "base"));
        related.AddRange(indexes.SelectMany(index => index.Relations.DerivedTypes.TryGetValue(type, out var derived) ? derived : [])
            .OrderBy(derived => derived.FullName, StringComparer.Ordinal).Select(derived => Related(derived, "derived")));
        return related;
    }

    private static List<ApiRelatedType> RelatedTypes(Type type, MemberInfo member, HashSet<Type> known)
    {
        var related = new List<ApiRelatedType>();
        var seen = new HashSet<Type> { type, member.DeclaringType! };
        var returned = member switch
        {
            MethodInfo method => method.ReturnType,
            PropertyInfo property => property.PropertyType,
            FieldInfo field => field.FieldType,
            EventInfo handler => handler.EventHandlerType,
            _ => null
        };
        if (returned is not null) Add(returned, "return");
        foreach (var parameter in member is MethodBase call ? call.GetParameters() : member is PropertyInfo indexer ? indexer.GetIndexParameters() : [])
            Add(parameter.ParameterType, "parameter");
        return related;

        void Add(Type referenced, string relation)
        {
            while (referenced.HasElementType) referenced = referenced.GetElementType()!;
            if (referenced.IsGenericType)
                foreach (var argument in referenced.GetGenericArguments()) Add(argument, relation);
            else if (known.Contains(referenced) && seen.Add(referenced)) related.Add(Related(referenced, relation));
        }
    }

    private static ApiRelatedType Related(Type type, string relation) => new() { Name = type.FullName!, Relation = relation };

    /// <summary>Lists overloads first, then siblings that share a third of their name words. Members already in the response are left out.</summary>
    private static List<string>? SimilarMembers(Type type, MemberInfo member, List<MemberInfo> candidates, HashSet<MemberInfo> shown,
        Dictionary<string, NameIndex> names, List<string> truncated)
    {
        if (type.IsEnum || member is ConstructorInfo) return null;
        var words = Index(member.Name, names).Tokens;
        var similar = new List<(double Score, MemberInfo Member)>();
        foreach (var candidate in candidates)
        {
            if (candidate is ConstructorInfo || shown.Contains(candidate)) continue;
            if (candidate.Name == member.Name)
            {
                similar.Add((2, candidate));
                continue;
            }
            var other = Index(candidate.Name, names).Tokens;
            var shared = other.Count(words.Contains);
            if (!other.Any(word => words.Contains(word) && !StopWords.Contains(word))) continue;
            var score = shared / (double)(words.Count + other.Count - shared);
            if (score >= 1 / 3d) similar.Add((score, candidate));
        }
        return Bound(similar.OrderByDescending(item => item.Score).ThenBy(item => item.Member.Name, StringComparer.Ordinal)
            .Select(item => Signature(type, item.Member, out _, out _, out _)).ToList(), RelatedLimit, "similarMembers", truncated);
    }

    /// <summary>Returns null for an empty list, and records the list name when entries are dropped.</summary>
    private static List<T>? Bound<T>(List<T> items, int limit, string name, List<string> truncated)
    {
        if (items.Count == 0) return null;
        if (items.Count <= limit) return items;
        truncated.Add(name);
        return items.Take(limit).ToList();
    }
}
