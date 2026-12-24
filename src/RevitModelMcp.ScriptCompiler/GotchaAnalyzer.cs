using System.Globalization;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RevitModelMcp.Control;

/// <summary>
/// Reports Revit API pitfalls from resolved Roslyn symbols, using the rules in the embedded gotchas.json.
/// Findings never block compilation. Reflection and dynamic calls have no resolved symbol, so they are not reported.
/// </summary>
internal static class GotchaAnalyzer
{
    private const string ResourceName = "RevitModelMcp.Control.gotchas.json";
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private static readonly Lazy<Dictionary<string, List<Rule>>> RulesByMember = new(LoadRules);

    [DataContract]
    private sealed class Rule
    {
        [DataMember(Name = "ruleId")] public string RuleId { get; set; } = string.Empty;
        [DataMember(Name = "members")] public string[] Members { get; set; } = [];
        [DataMember(Name = "severity")] public string Severity { get; set; } = string.Empty;
        [DataMember(Name = "category")] public string Category { get; set; } = string.Empty;
        [DataMember(Name = "confidence")] public string Confidence { get; set; } = string.Empty;
        [DataMember(Name = "message")] public string Message { get; set; } = string.Empty;
        [DataMember(Name = "suggestedFix")] public string SuggestedFix { get; set; } = string.Empty;
        [DataMember(Name = "minRevitYear")] public int? MinRevitYear { get; set; }
        [DataMember(Name = "maxRevitYear")] public int? MaxRevitYear { get; set; }
        [DataMember(Name = "unless")] public string? Unless { get; set; }
        [DataMember(Name = "transactionMode")] public string? TransactionMode { get; set; }

        /// <summary>A year of zero or less means the Revit version is unknown, so every rule applies.</summary>
        public bool AppliesTo(int revitYear) => revitYear <= 0 ||
            (MinRevitYear is null || revitYear >= MinRevitYear) && (MaxRevitYear is null || revitYear <= MaxRevitYear);
    }

    private static Dictionary<string, List<Rule>> LoadRules()
    {
        using var stream = typeof(GotchaAnalyzer).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The API gotcha rule resource is missing.");
        var rules = (Rule[])new DataContractJsonSerializer(typeof(Rule[])).ReadObject(stream)!;
        var index = new Dictionary<string, List<Rule>>(StringComparer.Ordinal);
        foreach (var rule in rules)
            foreach (var member in rule.Members)
            {
                if (!index.TryGetValue(member, out var list)) index[member] = list = [];
                list.Add(rule);
            }
        return index;
    }

    internal static (int Line, string RuleId, string Member, string Severity, string Category, string Confidence, string Message, string SuggestedFix)[]
        Analyze(SyntaxTree tree, SemanticModel model, string transaction, int revitYear)
    {
        var root = tree.GetRoot();
        string? codeText = null;
        var seen = new HashSet<(string, int)>();
        var findings = new List<(int, string, string, string, string, string, string, string)>();
        foreach (var node in root.DescendantNodes())
        {
            var symbol = node switch
            {
                InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax => model.GetSymbolInfo(node).Symbol,
                MemberAccessExpressionSyntax => model.GetSymbolInfo(node).Symbol is var member && member is IPropertySymbol or IFieldSymbol or IMethodSymbol ? member : null,
                _ => null
            };
            if (symbol?.ContainingType is not { } type || !IsRevitType(type)) continue;
            var key = type.Name + "." + symbol.Name;
            if (!RulesByMember.Value.TryGetValue(key, out var rules)) continue;
            foreach (var rule in rules)
            {
                if (!rule.AppliesTo(revitYear) || rule.TransactionMode is { } mode && mode != transaction) continue;
                if (!Matches(rule.RuleId, node, symbol, model)) continue;
                if (rule.Unless is { Length: > 0 } unless && UnlessMatches(unless, codeText ??= CodeText(root))) continue;
                var line = tree.GetMappedLineSpan(node.Span).StartLinePosition.Line + 1;
                if (seen.Add((rule.RuleId, line)))
                    findings.Add((line, rule.RuleId, key, rule.Severity, rule.Category, rule.Confidence, rule.Message, rule.SuggestedFix));
            }
        }
        return findings.OrderBy(item => item.Item1).ToArray();
    }

    internal static bool IsRevitType(INamedTypeSymbol type)
    {
        var name = type.ContainingNamespace?.ToDisplayString();
        return name is not null && (name == "Autodesk.Revit" || name.StartsWith("Autodesk.Revit.", StringComparison.Ordinal));
    }

    private static bool Matches(string ruleId, SyntaxNode node, ISymbol symbol, SemanticModel model) => ruleId switch
    {
        "parameter-internal-units" => SetsLiteralDouble(node, symbol, model),
        "collector-in-loop" => node is BaseObjectCreationExpressionSyntax && InsideLoop(node, model),
        "regenerate-in-loop" => node is InvocationExpressionSyntax && InsideLoop(node, model),
        _ => true
    };

    /// <summary>True for Set(double) with a non-zero constant. Computed values may already be in internal units.</summary>
    private static bool SetsLiteralDouble(SyntaxNode node, ISymbol symbol, SemanticModel model) =>
        node is InvocationExpressionSyntax { ArgumentList.Arguments: { Count: 1 } arguments } &&
        symbol is IMethodSymbol { Parameters: { Length: 1 } parameters } &&
        // Qualified because the Revit API also declares a SpecialType before 2025.
        parameters[0].Type.SpecialType == Microsoft.CodeAnalysis.SpecialType.System_Double &&
        model.GetConstantValue(arguments[0].Expression) is { HasValue: true, Value: IConvertible value } &&
        value is not (string or char or bool) && value.ToDouble(CultureInfo.InvariantCulture) != 0;

    /// <summary>True when the node runs once per iteration of an enclosing loop, ForEach lambda or Select lambda.</summary>
    private static bool InsideLoop(SyntaxNode node, SemanticModel model)
    {
        for (SyntaxNode child = node, parent = node.Parent!; parent is not null; child = parent, parent = parent.Parent!)
        {
            switch (parent)
            {
                case AnonymousFunctionExpressionSyntax lambda:
                    return RunsPerItem(lambda, model);
                case LocalFunctionStatementSyntax or MemberDeclarationSyntax:
                    return false;
                case CommonForEachStatementSyntax forEach when child == forEach.Statement:
                case ForStatementSyntax forLoop when child != forLoop.Declaration && !(child is ExpressionSyntax expression && forLoop.Initializers.Contains(expression)):
                case WhileStatementSyntax or DoStatementSyntax:
                    return true;
            }
        }
        return false;
    }

    /// <summary>True when the lambda is passed to ForEach or Select over a sequence.</summary>
    private static bool RunsPerItem(AnonymousFunctionExpressionSyntax lambda, SemanticModel model)
    {
        if (lambda.Parent is not ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }) return false;
        var info = model.GetSymbolInfo(call);
        // An error inside the lambda leaves the call unresolved, but the candidate still names the method.
        if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol { Name: "ForEach" or "Select" } method) return false;
        method = method.ReducedFrom ?? method;
        return IsSequence(method.IsStatic ? method.Parameters.FirstOrDefault()?.Type : method.ContainingType);
    }

    private static bool IsSequence(ITypeSymbol? type) => type is not null &&
        (type.SpecialType == Microsoft.CodeAnalysis.SpecialType.System_Collections_IEnumerable ||
         type.AllInterfaces.Any(item => item.SpecialType == Microsoft.CodeAnalysis.SpecialType.System_Collections_IEnumerable));

    private static bool UnlessMatches(string pattern, string codeText)
    {
        try
        {
            return Regex.IsMatch(codeText, pattern, RegexOptions.CultureInvariant, MatchTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>Source tokens without comments and literals, so "unless" conditions ignore text inside strings.</summary>
    private static string CodeText(SyntaxNode root)
    {
        var builder = new StringBuilder();
        foreach (var token in root.DescendantTokens())
        {
            if (token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or SyntaxKind.InterpolatedStringTextToken
                or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8StringLiteralToken
                or SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken) continue;
            builder.Append(token.Text).Append(' ');
        }
        return builder.ToString();
    }
}
