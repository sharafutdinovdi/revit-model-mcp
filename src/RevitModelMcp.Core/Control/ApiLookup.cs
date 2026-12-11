using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

public sealed record ApiLookupRequest(string Query, string Kind = "search", int Limit = 25,
    bool IncludeInherited = false, bool IncludeObsolete = true, int Offset = 0, int? RevitYear = null);

public static class ApiLookup
{
    private const int RelatedLimit = 5;
    private const int NearMatchLimit = 5;
    private static readonly ConcurrentDictionary<Assembly, Lazy<Dictionary<string, string>?>> Documentation = new();

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "all", "the", "a", "an", "of", "in", "on", "to", "for", "get", "find", "list", "show",
        "current", "active", "revit", "api", "model", "project"
    };

    private static readonly HashSet<string> InvariantWords = new(StringComparer.Ordinal)
    {
        "class", "status", "units", "analysis", "axis", "basis", "radius", "series", "species", "always", "process", "access"
    };

    private static readonly string[][] SynonymGroups =
    [
        ["create", "new", "add", "place"], ["parameter", "param", "prop"], ["element", "elem"], ["category", "cat"],
        ["document", "doc"], ["level", "lvl"], ["boundingbox", "bbox", "bb"], ["transaction", "tx", "txn"],
        ["family", "fam"], ["instance", "inst"], ["view", "views"]
    ];

    private static readonly Dictionary<string, string[]> Synonyms = SynonymGroups
        .Select(group => group.Select(Normalize).Distinct().ToArray())
        .SelectMany(group => group.Select(word => (Word: word, Group: group)))
        .GroupBy(item => item.Word, StringComparer.Ordinal)
        .ToDictionary(item => item.Key, item => item.SelectMany(pair => pair.Group).Where(word => word != item.Key).Distinct().ToArray(), StringComparer.Ordinal);

    private readonly record struct Hit(Type Type, MemberInfo? Member);
    private sealed record Term(string Word, string[] Synonyms);
    private sealed record NameIndex(HashSet<string> Tokens, string Lower);
    private sealed record Ranked(Hit Hit, int Missing, int Score, string Name);

    public static ApiLookupResult Lookup(IReadOnlyList<Assembly> assemblies, ApiLookupRequest request,
        Func<Assembly, string?> xmlDocPathResolver, IReadOnlyList<Type>? extraTypes = null)
    {
        if (assemblies is null) throw new ArgumentNullException(nameof(assemblies));
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (xmlDocPathResolver is null) throw new ArgumentNullException(nameof(xmlDocPathResolver));
        if (string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > 200)
            throw new ArgumentException("query must contain 1 to 200 characters.", nameof(request));
        if (request.Kind is not ("type" or "member" or "search"))
            throw new ArgumentException("kind must be type, member, or search.", nameof(request));
        if (request.Limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(request));
        if (request.Offset < 0) throw new ArgumentOutOfRangeException(nameof(request));
        var result = new ApiLookupResult { Offset = request.Offset, Limit = request.Limit };
        var types = new List<Type>();
        var summaries = new Dictionary<Assembly, Dictionary<string, string>?>();
        foreach (var assembly in assemblies.Distinct())
        {
            var identity = assembly.GetName();
            result.AssemblyVersions.Add(new ApiAssemblyVersion { Name = identity.Name ?? "", Version = identity.Version?.ToString() ?? "" });
            try { types.AddRange(assembly.GetTypes().Where(type => type.IsVisible)); }
            catch (ReflectionTypeLoadException exception)
            {
                types.AddRange(exception.Types.OfType<Type>().Where(type => type.IsVisible));
                foreach (var failed in exception.Types.Where(type => type is null))
                    result.Skipped.Add(new SkippedRead { What = identity.Name ?? "Assembly", Reason = "A type could not be loaded." });
            }
            try
            {
                summaries[assembly] = Documentation.GetOrAdd(assembly,
                    item => new Lazy<Dictionary<string, string>?>(() => ReadDocumentation(xmlDocPathResolver(item)))).Value;
                if (summaries[assembly] is null)
                    result.Skipped.Add(new SkippedRead { What = identity.Name ?? "Assembly", Reason = $"XML documentation not found next to {identity.Name}" });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                result.Skipped.Add(new SkippedRead { What = identity.Name ?? "Assembly", Reason = "XML documentation could not be read." });
            }
        }
        if (extraTypes is not null) types.AddRange(extraTypes.Where(type => type.IsVisible));
        types = types.Distinct().OrderBy(type => type.FullName, StringComparer.Ordinal).ToList();
        var query = request.Query.Trim();
        var qualified = query.IndexOf('.') >= 0;
        var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        flags |= request.IncludeInherited ? BindingFlags.FlattenHierarchy : BindingFlags.DeclaredOnly;
        var matched = Resolve(types, query, extraTypes);
        string? memberName = null;
        if (matched.Count == 0 && request.Kind != "type" && query.LastIndexOf('.') is var separator && separator > 0)
        {
            matched = Resolve(types, query[..separator], extraTypes);
            if (matched.Count > 0) memberName = query[(separator + 1)..];
        }
        if (matched.Count > 1)
        {
            result.Candidates.AddRange(matched.Take(20).Select(type => type.FullName!));
            result.Truncated = matched.Count > 20;
            result.SkippedCount = result.Skipped.Count;
            return result;
        }

        var terms = ParseTerms(query);
        var asksForFailures = new[] { "failure", "warning", "error" }.Any(word => query.Contains(word, StringComparison.OrdinalIgnoreCase));
        var names = new Dictionary<string, NameIndex>(StringComparer.Ordinal);
        var hits = new List<Hit>();
        List<Ranked>? rated = null;
        if (matched.Count == 1)
        {
            var type = matched[0];
            if (request.IncludeObsolete || !Obsolete(type).Present)
            {
                if (request.Kind != "member") hits.Add(new Hit(type, null));
                if (!qualified && memberName is null)
                {
                    rated = Rate(candidate => candidate != type);
                    hits.AddRange(Select(rated).Take(RelatedLimit));
                }
                if (request.Kind != "type")
                    hits.AddRange(Members(type).Where(member => memberName is null || Contains(member.Name, memberName)).Select(member => new Hit(type, member)));
            }
        }
        else if (qualified)
        {
            foreach (var type in types)
            {
                if (!request.IncludeObsolete && Obsolete(type).Present) continue;
                var typeMatches = Contains(type.FullName!, query);
                if (request.Kind != "member" && typeMatches) hits.Add(new Hit(type, null));
                if (request.Kind != "type")
                    hits.AddRange(Members(type).Where(member => typeMatches || Contains(member.Name, query)).Select(member => new Hit(type, member)));
            }
        }
        else
        {
            rated = Rate(_ => true);
            hits.AddRange(Select(rated));
        }

        result.Total = hits.Count;
        foreach (var hit in hits.Skip(request.Offset).Take(request.Limit))
        {
            if (hit.Member is null) result.Types.Add(TypeInfo(hit.Type));
            else result.Members.Add(MemberEntry(hit.Type, hit.Member));
        }
        var end = (long)request.Offset + request.Limit;
        result.Truncated = hits.Count > end;
        if (result.Truncated) result.NextOffset = (int)end;
        if (hits.Count == 0)
        {
            rated ??= Rate(_ => true);
            var near = rated.Take(NearMatchLimit).Select(item => item.Hit.Member is null
                ? new ApiNearMatch { Name = item.Hit.Type.FullName!, Kind = TypeKind(item.Hit.Type) }
                : new ApiNearMatch
                {
                    Name = item.Name,
                    Kind = MemberKind(item.Hit.Type, item.Hit.Member),
                    Signature = Signature(item.Hit.Type, item.Hit.Member, out _, out _, out _)
                }).ToList();
            if (near.Count > 0) result.NearMatches = near;
        }
        result.SkippedCount = result.Skipped.Count;
        return result;

        IEnumerable<MemberInfo> Members(Type type) => type.GetMembers(flags).Where(IsSupported)
            .Where(member => request.IncludeObsolete || !Obsolete(member).Present)
            .OrderBy(member => member.Name, StringComparer.Ordinal).ThenBy(member => member.ToString(), StringComparer.Ordinal);

        IEnumerable<Hit> Select(List<Ranked> ranked)
        {
            var full = ranked.Where(item => item.Missing == 0).ToList();
            if (full.Count > 0) return full.Select(item => item.Hit);
            return terms.Count >= 2 ? ranked.Where(item => item.Missing == 1).Select(item => item.Hit) : [];
        }

        List<Ranked> Rate(Func<Type, bool> include)
        {
            var ranked = new List<Ranked>();
            if (terms.Count == 0) return ranked;
            foreach (var type in types)
            {
                if (!include(type) || !request.IncludeObsolete && Obsolete(type).Present) continue;
                var typeName = Index(type.Name, names);
                if (request.Kind != "member")
                {
                    var namespaceText = (type.Namespace ?? string.Empty).ToLowerInvariant();
                    Add(new Hit(type, null), type.FullName!, term =>
                        Score(term, typeName, 10, 8, 6) is var score && score > 0 ? score
                        : term.Word.Length >= 4 && namespaceText.IndexOf(term.Word, StringComparison.Ordinal) >= 0 ? 2 : 0, typeName);
                }
                if (request.Kind == "type") continue;
                foreach (var member in Members(type))
                {
                    var memberIndex = Index(member is ConstructorInfo ? type.Name : member.Name, names);
                    NameIndex? parameterIndex = null;
                    Add(new Hit(type, member), type.Name + "." + member.Name, term =>
                        Score(term, memberIndex, 10, 8, 6) is var score && score > 0 ? score
                        : Score(term, typeName, 6, 5, 4) is var typeScore && typeScore > 0 ? typeScore
                        : Score(term, parameterIndex ??= Index(ParameterText(member), names), 3, 2, 1), memberIndex);
                }
            }
            return ranked.OrderBy(item => item.Missing).ThenByDescending(item => item.Score)
                .ThenBy(item => item.Hit.Member is null ? 0 : 1).ThenBy(item => item.Name.Length)
                .ThenBy(item => item.Name, StringComparer.Ordinal).ToList();

            void Add(Hit hit, string name, Func<Term, int> nameScore, NameIndex primary)
            {
                var total = 0;
                var missing = 0;
                HashSet<string>? summaryWords = null;
                var summaryChecked = false;
                foreach (var term in terms)
                {
                    var score = nameScore(term);
                    if (score == 0)
                    {
                        if (!summaryChecked)
                        {
                            summaryChecked = true;
                            var raw = Summary(hit.Member ?? hit.Type);
                            if (raw is not null && terms.Any(item => MayMention(raw, item))) summaryWords = Words(raw);
                        }
                        if (summaryWords is not null && (summaryWords.Contains(term.Word) || term.Synonyms.Any(summaryWords.Contains))) score = 1;
                    }
                    if (score == 0) missing++;
                    total += score;
                }
                if (missing == terms.Count) return;
                if (missing == 0 && primary.Tokens.Count == terms.Count && terms.All(term => primary.Tokens.Contains(term.Word))) total += 5;
                if (!asksForFailures && (hit.Type.FullName ?? string.Empty).Contains("BuiltInFailures", StringComparison.Ordinal)) total -= 20;
                ranked.Add(new Ranked(hit, missing, total, name));
            }
        }

        ApiTypeInfo TypeInfo(Type type)
        {
            var obsolete = Obsolete(type);
            return new ApiTypeInfo
            {
                FullName = type.FullName!,
                Kind = TypeKind(type),
                BaseType = type.BaseType?.FullName,
                IsObsolete = obsolete.Present,
                ObsoleteMessage = obsolete.Message,
                Summary = Summary(type)
            };
        }

        ApiMemberInfo MemberEntry(Type type, MemberInfo member)
        {
            var obsolete = Obsolete(member);
            var signature = Signature(type, member, out var parameters, out var returnType, out var isStatic);
            return new ApiMemberInfo
            {
                DeclaringType = member.DeclaringType!.FullName!,
                Name = member.Name,
                MemberKind = MemberKind(type, member),
                Signature = signature,
                Parameters = parameters.Select(parameter => new ApiParameterInfo { Name = parameter.Name ?? "", Type = FormatType(parameter.ParameterType), IsOptional = parameter.IsOptional }).ToList(),
                ReturnType = returnType,
                IsStatic = isStatic,
                IsObsolete = obsolete.Present,
                ObsoleteMessage = obsolete.Message,
                Summary = Summary(member),
                Gotchas = ApiGotchas.ForMember(type.Name, member.Name, request.RevitYear)
                    ?? (member.DeclaringType != type ? ApiGotchas.ForMember(member.DeclaringType!.Name, member.Name, request.RevitYear) : null)
            };
        }

        string? Summary(MemberInfo member)
        {
            return summaries.TryGetValue(member.Module.Assembly, out var map) && map is not null && map.TryGetValue(DocumentationId(member), out var summary) ? summary : null;
        }
    }

    private static string TypeKind(Type type) => type.IsEnum ? "enum" : type.IsInterface ? "interface" : type.IsValueType ? "struct" : "class";

    private static string MemberKind(Type type, MemberInfo member) => member switch
    {
        ConstructorInfo => "constructor",
        MethodInfo => "method",
        PropertyInfo => "property",
        EventInfo => "event",
        FieldInfo when type.IsEnum => "enumValue",
        _ => "field"
    };

    private static string Signature(Type type, MemberInfo member, out ParameterInfo[] parameters, out string? returnType, out bool isStatic)
    {
        parameters = member is MethodBase method ? method.GetParameters() : member is PropertyInfo property ? property.GetIndexParameters() : [];
        returnType = member switch { MethodInfo methodInfo => FormatType(methodInfo.ReturnType), PropertyInfo propertyInfo => FormatType(propertyInfo.PropertyType), FieldInfo field => FormatType(field.FieldType), EventInfo eventInfo => FormatType(eventInfo.EventHandlerType!), _ => null };
        isStatic = member switch { MethodBase methodBase => methodBase.IsStatic, PropertyInfo propertyInfo => (propertyInfo.GetMethod ?? propertyInfo.SetMethod)!.IsStatic, FieldInfo field => field.IsStatic, EventInfo eventInfo => eventInfo.AddMethod!.IsStatic, _ => false };
        var name = member is ConstructorInfo ? FormatType(type) : member.Name;
        if (member is MethodInfo { IsGenericMethod: true } generic) name += "<" + string.Join(", ", generic.GetGenericArguments().Select(FormatType)) + ">";
        var signature = "public " + (isStatic ? "static " : "") + (returnType is null ? "" : returnType + " ") + name;
        if (member is MethodBase) signature += "(" + string.Join(", ", parameters.Select(FormatParameter)) + ")";
        if (member is PropertyInfo propertyMember)
            signature += (parameters.Length > 0 ? "[" + string.Join(", ", parameters.Select(FormatParameter)) + "]" : "") + " { " + (propertyMember.GetMethod?.IsPublic == true ? "get; " : "") + (propertyMember.SetMethod?.IsPublic == true ? "set; " : "") + "}";
        return signature;
    }

    private static List<Term> ParseTerms(string query)
    {
        var words = Regex.Split(query.ToLowerInvariant(), "[^a-z0-9]+").Where(word => word.Length > 0).ToList();
        var meaningful = words.Where(word => !StopWords.Contains(word)).ToList();
        if (meaningful.Count > 0) words = meaningful;
        return words.Select(Normalize).Distinct().Select(word => new Term(word, Synonyms.TryGetValue(word, out var synonyms) ? synonyms : [])).ToList();
    }

    private static string Normalize(string word)
    {
        if (word.Length < 4 || InvariantWords.Contains(word)) return word;
        if (word.EndsWith("ies", StringComparison.Ordinal)) return word[..^3] + "y";
        if (word.EndsWith("sses", StringComparison.Ordinal) || word.EndsWith("xes", StringComparison.Ordinal) ||
            word.EndsWith("ches", StringComparison.Ordinal) || word.EndsWith("shes", StringComparison.Ordinal)) return word[..^2];
        if (word.EndsWith("ss", StringComparison.Ordinal) || word.EndsWith("us", StringComparison.Ordinal) || word.EndsWith("is", StringComparison.Ordinal)) return word;
        return word.EndsWith("s", StringComparison.Ordinal) ? word[..^1] : word;
    }

    private static bool MayMention(string text, Term term) => text.IndexOf(Stem(term.Word), StringComparison.OrdinalIgnoreCase) >= 0
        || term.Synonyms.Any(word => text.IndexOf(Stem(word), StringComparison.OrdinalIgnoreCase) >= 0);

    private static string Stem(string word) => word.Length >= 4 && word[^1] == 'y' ? word[..^1] : word;

    private static NameIndex Index(string name, Dictionary<string, NameIndex> cache)
    {
        if (cache.TryGetValue(name, out var index)) return index;
        var tokens = new HashSet<string>(Regex.Matches(name, "[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+").Cast<Match>()
            .Select(match => Normalize(match.Value.ToLowerInvariant())), StringComparer.Ordinal);
        cache[name] = index = new NameIndex(tokens, name.ToLowerInvariant());
        return index;
    }

    private static string ParameterText(MemberInfo member) => member is MethodBase method
        ? string.Join(" ", method.GetParameters().Select(parameter => FormatType(parameter.ParameterType) + " " + parameter.Name))
        : string.Empty;

    private static HashSet<string> Words(string? text) => text is null
        ? []
        : new HashSet<string>(Regex.Split(text.ToLowerInvariant(), "[^a-z0-9]+").Where(word => word.Length > 0).Select(Normalize), StringComparer.Ordinal);

    private static int Score(Term term, NameIndex name, int exact, int synonym, int partial)
    {
        if (name.Tokens.Contains(term.Word)) return exact;
        if (term.Synonyms.Any(name.Tokens.Contains)) return synonym;
        if (term.Word.Length >= 4 && name.Lower.IndexOf(term.Word, StringComparison.Ordinal) >= 0) return partial;
        return term.Synonyms.Any(word => word.Length >= 4 && name.Lower.IndexOf(word, StringComparison.Ordinal) >= 0) ? partial - 1 : 0;
    }

    private static List<Type> Resolve(List<Type> types, string query, IReadOnlyList<Type>? extraTypes)
    {
        var exact = types.Where(type => type.FullName == query).ToList();
        return exact.Count > 0 ? exact : types.Where(type =>
            (type.Namespace?.StartsWith("Autodesk.Revit.", StringComparison.Ordinal) == true || extraTypes?.Contains(type) == true) &&
            string.Equals(type.Name, query, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static bool Contains(string text, string query) => text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
    private static bool IsSupported(MemberInfo member) => member is ConstructorInfo or PropertyInfo or EventInfo || member is MethodInfo { IsSpecialName: false } || member is FieldInfo { IsSpecialName: false };
    private static (bool Present, string? Message) Obsolete(MemberInfo member)
    {
        var attribute = member.GetCustomAttributesData().FirstOrDefault(item => item.AttributeType == typeof(ObsoleteAttribute));
        return (attribute is not null, attribute?.ConstructorArguments.FirstOrDefault().Value as string);
    }

    private static string FormatParameter(ParameterInfo parameter) =>
        (parameter.IsOut ? "out " : parameter.ParameterType.IsByRef ? "ref " : "") + FormatType(parameter.ParameterType) + " " + parameter.Name + (parameter.IsOptional ? " = " + FormatDefault(parameter) : "");

    private static string FormatDefault(ParameterInfo parameter)
    {
        var value = parameter.RawDefaultValue;
        if (value is null) return "null";
        if (value is string text) return "\"" + EscapeLiteral(text) + "\"";
        if (value is char character) return "'" + EscapeLiteral(character.ToString()).Replace("'", "\\'") + "'";
        if (value is bool boolean) return boolean ? "true" : "false";
        if (value is Missing or DBNull) return "default";
        var literal = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "default";
        literal += value switch { float => "f", decimal => "m", uint => "U", long => "L", ulong => "UL", _ => "" };
        return parameter.ParameterType.IsEnum ? "(" + FormatType(parameter.ParameterType) + ")" + literal : literal;
    }

    private static string EscapeLiteral(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"")
        .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t").Replace("\0", "\\0");

    private static string FormatType(Type type)
    {
        if (type.IsByRef) return FormatType(type.GetElementType()!);
        if (type.IsArray) return FormatType(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        var alias = type.FullName switch { "System.Void" => "void", "System.String" => "string", "System.Boolean" => "bool", "System.Int32" => "int", "System.Int64" => "long", "System.Double" => "double", "System.Object" => "object", "System.Char" => "char", "System.Byte" => "byte", "System.SByte" => "sbyte", "System.Int16" => "short", "System.UInt16" => "ushort", "System.UInt32" => "uint", "System.UInt64" => "ulong", "System.Single" => "float", "System.Decimal" => "decimal", _ => null };
        if (alias is not null) return alias;
        return type.IsGenericType ? type.Name.Split('`')[0] + "<" + string.Join(", ", type.GetGenericArguments().Select(FormatType)) + ">" : type.Name;
    }

    private static string DocumentationId(MemberInfo member)
    {
        if (member is Type type) return "T:" + type.FullName!.Replace('+', '.');
        var prefix = member switch { MethodBase => "M:", PropertyInfo => "P:", FieldInfo => "F:", _ => "E:" };
        var name = member is ConstructorInfo ? "#ctor" : member.Name;
        if (member is MethodInfo { IsGenericMethod: true } generic) name += "``" + generic.GetGenericArguments().Length;
        var parameters = member is MethodBase method ? method.GetParameters() : member is PropertyInfo property ? property.GetIndexParameters() : [];
        return prefix + member.DeclaringType!.FullName!.Replace('+', '.') + "." + name +
            (parameters.Length == 0 ? "" : "(" + string.Join(",", parameters.Select(parameter => DocumentationType(parameter.ParameterType))) + ")") +
            (member is MethodInfo { Name: "op_Implicit" or "op_Explicit" } conversion ? "~" + DocumentationType(conversion.ReturnType) : "");
    }

    private static string DocumentationType(Type type)
    {
        if (type.IsByRef) return DocumentationType(type.GetElementType()!) + "@";
        if (type.IsArray) return DocumentationType(type.GetElementType()!) + (type.GetArrayRank() == 1 ? "[]" : "[" + string.Join(",", Enumerable.Repeat("0:", type.GetArrayRank())) + "]");
        if (type.IsGenericParameter) return (type.DeclaringMethod is null ? "`" : "``") + type.GenericParameterPosition;
        if (type.IsGenericType) return type.GetGenericTypeDefinition().FullName!.Split('`')[0].Replace('+', '.') + "{" + string.Join(",", type.GetGenericArguments().Select(DocumentationType)) + "}";
        return type.FullName!.Replace('+', '.');
    }

    private static string? ReferenceText(XElement element)
    {
        var reference = (string?)element.Attribute("cref");
        return reference?.Length > 2 && reference[1] == ':' ? reference[2..] : reference;
    }

    private static Dictionary<string, string>? ReadDocumentation(string? path)
    {
        if (path is null || !File.Exists(path)) return null;
        var result = new Dictionary<string, string>();
        foreach (var member in XDocument.Load(path).Descendants("member"))
        {
            var name = (string?)member.Attribute("name");
            var summary = member.Element("summary");
            if (name is null || summary is null) continue;
            var text = Regex.Replace(string.Concat(summary.DescendantNodes().Select(node => node is XText plain ? plain.Value : node is XElement element && element.Name.LocalName == "see" ? ReferenceText(element) : "")), @"\s+", " ").Trim();
            var sentence = Regex.Match(text, @"^.*?[.!?](?=\s|$)");
            if (sentence.Success) text = sentence.Value;
            result[name] = text.Length > 300 ? text[..300] : text;
        }
        return result;
    }
}
