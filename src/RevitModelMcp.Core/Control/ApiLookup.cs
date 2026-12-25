using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

public sealed record ApiLookupRequest(string Query, string Kind = "search", int Limit = 25,
    bool IncludeInherited = false, bool IncludeObsolete = true, int Offset = 0, int? RevitYear = null,
    string? Detail = null)
{
    /// <summary>An omitted detail means compact search results and full exact lookups.</summary>
    internal bool Full => (Detail ?? (Kind == "search" ? "summary" : "full")) == "full";
}

public static partial class ApiLookup
{
    private const int RelatedLimit = 5;
    private const int NearMatchLimit = 5;
    private const int RelatedTypeLimit = 10;
    private const int CreationLimit = 10;
    private const int ExceptionLimit = 10;
    private const int SummaryLength = 300;
    private const int RemarksLength = 1000;
    private const int ExceptionLength = 300;
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex FirstSentence = new(@"^.*?[.!?](?=\s|$)", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<Assembly, Lazy<Dictionary<string, DocumentationEntry>?>> Documentation = new();

    /// <summary>Block elements of the documentation format; their text must not run into the text around them.</summary>
    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "para", "p", "list", "listheader", "item", "term", "description", "ul", "ol", "li", "br", "h4", "code", "table", "tr", "td", "th"
    };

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
    private sealed record DocumentationEntry(string? Summary, string? Remarks, bool RemarksTruncated,
        List<ApiExceptionInfo>? Exceptions, bool ExceptionsTruncated);
    private sealed record Ranked(Hit Hit, int Missing, int Score, string Name);

    public static ApiLookupResult Lookup(IReadOnlyList<Assembly> assemblies, ApiLookupRequest request,
        Func<Assembly, string?> xmlDocPathResolver, IReadOnlyList<Type>? extraTypes = null) =>
        Lookup(assemblies, request, xmlDocPathResolver, extraTypes, ApiVersionIndex.Find);

    internal static ApiLookupResult Lookup(IReadOnlyList<Assembly> assemblies, ApiLookupRequest request,
        Func<Assembly, string?> xmlDocPathResolver, IReadOnlyList<Type>? extraTypes, Func<string, ApiAvailability?> findAvailability)
    {
        if (assemblies is null) throw new ArgumentNullException(nameof(assemblies));
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (xmlDocPathResolver is null) throw new ArgumentNullException(nameof(xmlDocPathResolver));
        if (string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > 200)
            throw new ArgumentException("query must contain 1 to 200 characters.", nameof(request));
        if (request.Kind is not ("type" or "member" or "search"))
            throw new ArgumentException("kind must be type, member, or search.", nameof(request));
        if (request.Limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(request));
        if (request.Detail is not (null or "summary" or "full"))
            throw new ArgumentException("detail must be summary or full.", nameof(request));
        if (request.Offset < 0) throw new ArgumentOutOfRangeException(nameof(request));
        var result = new ApiLookupResult { Offset = request.Offset, Limit = request.Limit };
        var types = new List<Type>();
        var indexes = new List<ApiAssemblyIndex>();
        var documentation = new Dictionary<Assembly, Dictionary<string, DocumentationEntry>?>();
        foreach (var assembly in assemblies.Distinct())
        {
            var identity = assembly.GetName();
            result.AssemblyVersions.Add(AssemblyVersion(identity));
            var index = ApiAssemblyIndex.For(assembly);
            indexes.Add(index);
            types.AddRange(index.Types);
            for (var failed = 0; failed < index.MissingTypes; failed++)
                result.Skipped.Add(new SkippedRead { What = identity.Name ?? "Assembly", Reason = "A type could not be loaded." });
            try
            {
                documentation[assembly] = Documentation.GetOrAdd(assembly,
                    item => new Lazy<Dictionary<string, DocumentationEntry>?>(() => ReadDocumentation(xmlDocPathResolver(item)))).Value;
                if (documentation[assembly] is null)
                    result.Skipped.Add(new SkippedRead { What = identity.Name ?? "Assembly", Reason = $"XML documentation not found next to {identity.Name}" });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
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
        var page = hits.Skip(request.Offset).Take(request.Limit).ToList();
        var shown = new HashSet<MemberInfo>(page.Select(hit => hit.Member).OfType<MemberInfo>());
        var siblings = new Dictionary<Type, List<MemberInfo>>();
        var exemplified = new HashSet<ApiUsageRule>();
        var indexReadable = true;
        HashSet<Type>? known = null;
        if (request.Full && page.Any(hit => hit.Member is null))
            foreach (var index in indexes.Where(index => index.Relations.UnreadableTypes > 0))
                result.Skipped.Add(new SkippedRead
                {
                    What = index.Name,
                    Reason = $"{index.Relations.UnreadableTypes} types could not be read, so creation and relatedTypes may be incomplete."
                });
        foreach (var hit in page)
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
            var info = new ApiTypeInfo
            {
                FullName = type.FullName!,
                Kind = TypeKind(type),
                BaseType = type.BaseType?.FullName,
                IsObsolete = obsolete.Present,
                ObsoleteMessage = obsolete.Message,
                Summary = Summary(type)
            };
            if (!request.Full) return info;
            var truncated = new List<string>();
            return Describe(info with { Creation = Creation(type, indexes, request.IncludeObsolete, truncated) },
                type, RelatedTypes(type, indexes, KnownTypes()), ApiUsage.ForType(type.Name, request.RevitYear), truncated);
        }

        ApiMemberInfo MemberEntry(Type type, MemberInfo member)
        {
            var obsolete = Obsolete(member);
            var signature = Signature(type, member, out var parameters, out var returnType, out var isStatic);
            var info = new ApiMemberInfo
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
            if (!request.Full) return info;
            var truncated = new List<string>();
            if (!siblings.TryGetValue(type, out var candidates)) siblings[type] = candidates = Members(type).ToList();
            return Describe(info with { SimilarMembers = SimilarMembers(type, member, candidates, shown, names, truncated) },
                member, RelatedTypes(type, member, KnownTypes()), ApiUsage.ForMember(type, member, request.RevitYear), truncated);
        }

        HashSet<Type> KnownTypes() => known ??= [.. types];

        T Describe<T>(T info, MemberInfo member, List<ApiRelatedType> related, ApiUsageRule? usage, List<string> truncated) where T : ApiEntryInfo
        {
            ApiEntryInfo entry = info;
            var documented = Documented(member);
            if (documented?.ExceptionsTruncated == true) truncated.Add("exceptions");
            return (T)(entry with
            {
                Assembly = AssemblyVersion(member.Module.Assembly.GetName()),
                Availability = Availability(member),
                Remarks = documented?.Remarks,
                RemarksTruncated = documented?.RemarksTruncated ?? false,
                Exceptions = documented?.Exceptions,
                RelatedTypes = Bound(related, RelatedTypeLimit, "relatedTypes", truncated),
                TransactionRequirements = usage?.TransactionRequirements,
                TransactionNote = usage?.TransactionNote,
                // Overloads share a rule; its examples appear once per response.
                UsageExamples = usage is not null && exemplified.Add(usage) ? usage.UsageExamples : null,
                TruncatedLists = truncated.Count > 0 ? truncated : null
            });
        }

        // An inherited member is described by its declaring type, like the other fields. A name the index lacks gets no field.
        ApiAvailabilityInfo? Availability(MemberInfo member)
        {
            ApiAvailability? found = null;
            try
            {
                if (indexReadable) found = findAvailability(DocumentationId(member));
            }
            catch (InvalidDataException)
            {
                indexReadable = false;
                result.Skipped.Add(new SkippedRead { What = "availability", Reason = "The Revit API version index could not be read." });
            }
            if (found is not { MinYear: int first, MaxYear: int last } item) return null;
            var gaps = ApiVersionIndex.Years.Where(year => year > first && year < last && item.In(year) == ApiYearStatus.Missing).ToList();
            return new ApiAvailabilityInfo
            {
                MinYear = first,
                MaxYear = last,
                ObsoleteSince = item.ObsoleteSince,
                MissingYears = gaps.Count > 0 ? gaps : null,
                ReplacementHint = item.ReplacementHint
            };
        }

        DocumentationEntry? Documented(MemberInfo member) =>
            documentation.TryGetValue(member.Module.Assembly, out var map) && map is not null && map.TryGetValue(DocumentationId(member), out var entry) ? entry : null;

        string? Summary(MemberInfo member) => Documented(member)?.Summary;
    }

    private static ApiAssemblyVersion AssemblyVersion(AssemblyName identity) => new() { Name = identity.Name ?? "", Version = identity.Version?.ToString() ?? "" };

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

    private static Dictionary<string, DocumentationEntry>? ReadDocumentation(string? path)
    {
        if (path is null || !File.Exists(path)) return null;
        var result = new Dictionary<string, DocumentationEntry>();
        using var reader = XmlReader.Create(path, new XmlReaderSettings { IgnoreWhitespace = true, IgnoreComments = true });
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "member")
            {
                reader.Read();
                continue;
            }
            var member = (XElement)XNode.ReadFrom(reader);
            var name = (string?)member.Attribute("name");
            if (name is null) continue;
            string? summary = null;
            if (member.Element("summary") is XElement summaryElement)
            {
                summary = PlainText(summaryElement);
                var sentence = FirstSentence.Match(summary);
                if (sentence.Success) summary = sentence.Value;
                if (summary.Length > SummaryLength) summary = summary[..SummaryLength];
            }
            var remarks = member.Element("remarks") is XElement remarksElement ? PlainText(remarksElement) : "";
            var exceptions = ReadExceptions(member, out var exceptionsTruncated);
            if (summary is null && remarks.Length == 0 && exceptions is null) continue;
            result[name] = new DocumentationEntry(summary, remarks.Length == 0 ? null : Shorten(remarks, RemarksLength),
                remarks.Length > RemarksLength, exceptions, exceptionsTruncated);
        }
        return result;
    }

    private static List<ApiExceptionInfo>? ReadExceptions(XElement member, out bool truncated)
    {
        truncated = false;
        List<ApiExceptionInfo>? exceptions = null;
        foreach (var element in member.Elements("exception"))
        {
            if (ReferenceText(element) is not { Length: > 0 } type) continue;
            var description = PlainText(element);
            if (exceptions?.Count == ExceptionLimit)
            {
                truncated = true;
                break;
            }
            truncated |= description.Length > ExceptionLength;
            var exception = new ApiExceptionInfo { Type = type, Description = description.Length == 0 ? null : Shorten(description, ExceptionLength) };
            if (exceptions?.Contains(exception) != true) (exceptions ??= []).Add(exception);
        }
        return exceptions;
    }

    /// <summary>Cuts at a word boundary so the text stays readable.</summary>
    private static string Shorten(string text, int length)
    {
        if (text.Length <= length) return text;
        var space = text.LastIndexOf(' ', length);
        return text[..(space > 0 ? space : length)];
    }

    private static string PlainText(XElement element)
    {
        var text = new StringBuilder();
        Append(element);
        return Whitespace.Replace(text.ToString(), " ").Trim();

        void Append(XElement parent)
        {
            foreach (var node in parent.Nodes())
            {
                if (node is XText plain) text.Append(plain.Value);
                if (node is not XElement child) continue;
                var block = BlockElements.Contains(child.Name.LocalName);
                if (block) text.Append(' ');
                if (child.Name.LocalName is "see" or "seealso") text.Append(ReferenceText(child) ?? (string?)child.Attribute("langword"));
                else if (child.Name.LocalName is "paramref" or "typeparamref") text.Append((string?)child.Attribute("name"));
                Append(child);
                if (block) text.Append(' ');
            }
        }
    }
}
