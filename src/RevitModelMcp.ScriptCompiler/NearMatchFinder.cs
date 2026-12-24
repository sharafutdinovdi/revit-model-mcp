using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RevitModelMcp.Control;

/// <summary>Suggests similarly spelled members or types for unresolved names, ranked by edit distance.</summary>
internal sealed class NearMatchFinder(CSharpCompilation compilation)
{
    private const int MaxLookups = 5;
    private const int MaxMatches = 5;

    /// <summary>Longer than any Revit API name.</summary>
    private const int MaxNameLength = 128;

    /// <summary>Edit distance steps for the whole compile check, about 0.1 seconds on the Revit thread.</summary>
    private const long MaxSteps = 30_000_000;

    /// <summary>Longest signature or receiver name reported.</summary>
    private const int MaxTextLength = 500;

    /// <summary>Characters of suggestions for the whole compile check. Repeated errors count each time.</summary>
    private const int MaxSuggestionText = 100_000;

    private static readonly SymbolDisplayFormat SignatureFormat = new(
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers |
            SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName |
            SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private readonly SyntaxTree _tree = compilation.SyntaxTrees[0];
    private readonly SemanticModel _model = compilation.GetSemanticModel(compilation.SyntaxTrees[0]);
    private readonly Dictionary<(string? Receiver, bool IsStatic, string Name, int Scope), (string Name, string Kind, string? Signature)[]> _lookups = [];
    private List<INamedTypeSymbol>? _types;
    private long _stepsLeft = MaxSteps;
    private int _textLeft = MaxSuggestionText;

    /// <summary>Returns the receiver type of an unresolved member and the closest names. Both are empty for other diagnostics.</summary>
    internal (string? Receiver, (string Name, string Kind, string? Signature)[] Matches) Find(Diagnostic diagnostic)
    {
        if (diagnostic.Id is not ("CS1061" or "CS0117" or "CS0246")) return (null, []);
        var found = _tree.GetRoot().FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
        // For "x?.Name" the compiler marks ".Name" with its dot.
        if ((found is MemberBindingExpressionSyntax marked ? marked.Name : found) is not SimpleNameSyntax node) return (null, []);
        var name = node.Identifier.ValueText;
        if (name.Length > MaxNameLength) return (null, []);
        ITypeSymbol? receiver = null;
        var isStatic = false;
        if (diagnostic.Id != "CS0246")
        {
            receiver = Receiver(node, out isStatic);
            if (receiver is null or IErrorTypeSymbol) return (null, []);
        }
        var receiverName = receiver?.ToDisplayString();
        // Which members are accessible depends on the type that holds the code.
        var scope = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.SpanStart ?? -1;
        if (_lookups.TryGetValue((receiverName, isStatic, name, scope), out var known)) return Bounded(receiverName, known);
        if (_lookups.Count >= MaxLookups) return Bounded(receiverName, []);
        var matches = receiver is null
            ? Rank(name, Types(), type => (type.ToDisplayString(), type.TypeKind.ToString().ToLowerInvariant(), null))
            : Rank(name, Members(receiver, isStatic, node.SpanStart), member =>
                (member.ContainingType.ToDisplayString() + "." + member.Name, MemberKind(member), Shorten(member.ToDisplayString(SignatureFormat))));
        _lookups.Add((receiverName, isStatic, name, scope), matches);
        return Bounded(receiverName, matches);
    }

    /// <summary>Drops the matches once the text budget is used up, and a receiver name too long to repeat for every error.</summary>
    private (string? Receiver, (string Name, string Kind, string? Signature)[] Matches) Bounded(string? receiver,
        (string Name, string Kind, string? Signature)[] matches)
    {
        if (receiver?.Length > MaxTextLength) receiver = null;
        var length = matches.Sum(match => (long)match.Name.Length + match.Kind.Length + (match.Signature?.Length ?? 0));
        if (length > _textLeft) return (receiver, []);
        _textLeft -= (int)length;
        return (receiver, matches);
    }

    private static string Shorten(string text) => text.Length <= MaxTextLength ? text : text.Substring(0, MaxTextLength - 3) + "...";

    private ITypeSymbol? Receiver(SimpleNameSyntax node, out bool isStatic)
    {
        isStatic = false;
        switch (node.Parent)
        {
            case MemberAccessExpressionSyntax access when access.Name == node:
                if (_model.GetSymbolInfo(access.Expression).Symbol is not INamedTypeSymbol type)
                    return _model.GetTypeInfo(access.Expression).Type;
                isStatic = true;
                return type;
            case MemberBindingExpressionSyntax binding:
                return binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>()
                    .FirstOrDefault(access => access.WhenNotNull.Span.Contains(binding.Span)) is { } conditional
                    ? Unwrap(_model.GetTypeInfo(conditional.Expression).Type) : null;
            case AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax creation } }:
                return _model.GetTypeInfo(creation).Type;
            default:
                return null;
        }
    }

    private static ITypeSymbol? Unwrap(ITypeSymbol? type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: Microsoft.CodeAnalysis.SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0] : type;

    /// <summary>Accessible members of the receiver, including inherited members and extension methods in scope.</summary>
    private IEnumerable<ISymbol> Members(ITypeSymbol receiver, bool isStatic, int position) =>
        _model.LookupSymbols(position, receiver, includeReducedExtensionMethods: !isStatic)
            .Where(member => member is not INamedTypeSymbol && member.IsStatic == isStatic);

    /// <summary>Public types of the Revit API and of every namespace the script imports.</summary>
    private List<INamedTypeSymbol> Types()
    {
        if (_types is not null) return _types;
        var namespaces = new HashSet<INamespaceSymbol>(SymbolEqualityComparer.Default);
        foreach (var import in _tree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>())
            if (import.Name is { } imported && _model.GetSymbolInfo(imported).Symbol is INamespaceSymbol space) namespaces.Add(space);
        var revit = compilation.GlobalNamespace.GetNamespaceMembers().FirstOrDefault(item => item.Name == "Autodesk")?
            .GetNamespaceMembers().FirstOrDefault(item => item.Name == "Revit");
        if (revit is not null) AddTree(revit);
        return _types = namespaces.SelectMany(item => item.GetTypeMembers())
            .Where(type => type.DeclaredAccessibility == Accessibility.Public).ToList();

        void AddTree(INamespaceSymbol space)
        {
            namespaces.Add(space);
            foreach (var child in space.GetNamespaceMembers()) AddTree(child);
        }
    }

    private static string MemberKind(ISymbol member) => member switch
    {
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IEventSymbol => "event",
        IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => "enumValue",
        _ => "field"
    };

    private (string Name, string Kind, string? Signature)[] Rank<T>(string name, IEnumerable<T> candidates,
        Func<T, (string Name, string Kind, string? Signature)> describe) where T : ISymbol
    {
        // About one typo per three characters; more would turn short names into noise.
        var limit = Math.Max(1, name.Length / 3);
        var lower = name.ToLowerInvariant();
        var similar = candidates.Where(item => item.CanBeReferencedByName && Math.Abs(item.Name.Length - name.Length) <= limit).ToList();
        var steps = similar.Sum(item => (long)item.Name.Length * name.Length);
        if (steps > _stepsLeft) return [];
        _stepsLeft -= steps;
        return similar.Select(item => (Item: item, Distance: Distance(lower, item.Name.ToLowerInvariant())))
            .Where(item => item.Distance <= limit)
            .OrderBy(item => item.Distance).ThenBy(item => item.Item.Name, StringComparer.Ordinal)
            .Select(item => describe(item.Item))
            .GroupBy(item => item.Name, StringComparer.Ordinal).Select(group => group.First())
            .Take(MaxMatches).ToArray();
    }

    /// <summary>Edit distance that counts a swap of two neighbouring characters as one edit.</summary>
    private static int Distance(string first, string second)
    {
        var beforePrevious = new int[second.Length + 1];
        var previous = Enumerable.Range(0, second.Length + 1).ToArray();
        var current = new int[second.Length + 1];
        for (var row = 1; row <= first.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= second.Length; column++)
            {
                var cost = first[row - 1] == second[column - 1] ? 0 : 1;
                current[column] = Math.Min(Math.Min(current[column - 1], previous[column]) + 1, previous[column - 1] + cost);
                if (row > 1 && column > 1 && first[row - 1] == second[column - 2] && first[row - 2] == second[column - 1])
                    current[column] = Math.Min(current[column], beforePrevious[column - 2] + 1);
            }
            (beforePrevious, previous, current) = (previous, current, beforePrevious);
        }
        return previous[second.Length];
    }
}
