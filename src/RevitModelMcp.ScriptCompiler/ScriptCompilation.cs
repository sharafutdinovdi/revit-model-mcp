using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

namespace RevitModelMcp.Control;

internal static class ScriptCompilation
{
    private const string SubmittedPath = "submitted.cs";

    internal static bool Compile(string source, string assemblyName, string transaction, string[] references,
        string? entryContextType, out byte[] assembly, out byte[] symbols,
        out (int Line, int Column, string Id, string Message)[] diagnostics, out bool entryValid)
    {
        var submitted = Create(source, assemblyName, references.Select(path => MetadataReference.CreateFromFile(path)));
        using var assemblyStream = new MemoryStream();
        using var symbolsStream = new MemoryStream();
        var emitted = Rewrite(submitted, transaction).Emit(assemblyStream, symbolsStream,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (!emitted.Success)
        {
            assembly = [];
            symbols = [];
            entryValid = false;
            diagnostics = Errors(submitted, emitted).Select(item =>
            {
                var (line, column) = Position(item);
                return (line, column, item.Id, item.GetMessage());
            }).ToArray();
            return false;
        }
        diagnostics = [];
        assembly = assemblyStream.ToArray();
        symbols = symbolsStream.ToArray();
        entryValid = entryContextType is null || HasValidEntry(submitted, entryContextType);
        return true;
    }

    /// <summary>Compiles in memory without emitting or loading an assembly. True means no errors and a valid entry point.</summary>
    internal static bool Check(string source, string assemblyName, string[] references, string entryContextType,
        out (int Line, int Column, string Id, string Message, string? Symbol, string? Receiver, (string Name, string Kind, string? Signature)[] NearMatches)[] errors,
        out (int Line, int Column, string Id, string Message)[] warnings, out bool entryValid)
    {
        var compilation = Create(source, assemblyName, references.Select(path => MetadataReference.CreateFromFile(path)));
        var all = compilation.GetDiagnostics();
        var finder = new NearMatchFinder(compilation);
        errors = all.Where(item => item.Severity == DiagnosticSeverity.Error).Select(item =>
        {
            var (line, column) = Position(item);
            var symbol = item.Location.SourceTree?.GetText().ToString(item.Location.SourceSpan);
            var (receiver, matches) = finder.Find(item);
            return (line, column, item.Id, item.GetMessage(), symbol, receiver, matches);
        }).ToArray();
        warnings = all.Where(item => item.Severity == DiagnosticSeverity.Warning).Select(item =>
        {
            var (line, column) = Position(item);
            return (line, column, item.Id, item.GetMessage());
        }).ToArray();
        entryValid = HasValidEntry(compilation, entryContextType);
        return errors.Length == 0 && entryValid;
    }

    /// <summary>Errors of a failed build, taken from the submitted source so that rewriting never shifts a position.</summary>
    internal static IReadOnlyList<Diagnostic> Errors(CSharpCompilation submitted, EmitResult emitted)
    {
        var errors = submitted.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error).ToList();
        return errors.Count > 0 ? errors : emitted.Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error).ToList();
    }

    /// <summary>One-based position in the submitted text. Anything in the generated wrapper maps to the last submitted line.</summary>
    private static (int Line, int Column) Position(Diagnostic diagnostic)
    {
        var mapped = diagnostic.Location.GetMappedLineSpan();
        if (mapped.Path != SubmittedPath && diagnostic.Location.SourceTree is { } tree)
        {
            var region = tree.GetLineMappings().LastOrDefault(item => item.MappedSpan.Path == SubmittedPath);
            if (region.MappedSpan.Path == SubmittedPath)
            {
                var lines = tree.GetText().Lines;
                var last = region.Span.End.Line;
                while (last > region.Span.Start.Line && string.IsNullOrWhiteSpace(lines[last].ToString())) last--;
                return (region.MappedSpan.StartLinePosition.Line + last - region.Span.Start.Line + 1, 1);
            }
        }
        return (mapped.StartLinePosition.Line + 1, mapped.StartLinePosition.Character + 1);
    }

    private static bool HasValidEntry(CSharpCompilation compilation, string entryContextType)
    {
        var scripts = compilation.GetSymbolsWithName("Script", SymbolFilter.Type).OfType<INamedTypeSymbol>()
            .Where(type => type.DeclaredAccessibility == Accessibility.Public).ToList();
        var methods = scripts.SelectMany(type => type.GetMembers("Execute").OfType<IMethodSymbol>()).ToList();
        return scripts.Count == 1 && methods.Count == 1 && methods[0].DeclaredAccessibility == Accessibility.Public &&
            methods[0].IsStatic && methods[0].ReturnType.SpecialType == Microsoft.CodeAnalysis.SpecialType.System_Object &&
            methods[0].Parameters.Length == 1 && methods[0].Parameters[0].Type.ToDisplayString() == entryContextType;
    }

    /// <summary>Builds a semantic model for the source and reports API gotchas. Nothing is emitted or loaded.</summary>
    internal static (int Line, string RuleId, string Member, string Severity, string Category, string Confidence, string Message, string SuggestedFix)[]
        AnalyzeGotchas(string source, string transaction, int revitYear, string[] references)
    {
        var compilation = Create(source, "McpScriptAnalysis", references.Select(path => MetadataReference.CreateFromFile(path)));
        var tree = compilation.SyntaxTrees[0];
        return GotchaAnalyzer.Analyze(tree, compilation.GetSemanticModel(tree), transaction, revitYear);
    }

    /// <summary>Lists each public Revit API symbol the submitted code uses, once, as a documentation ID with its first line.</summary>
    internal static (int Line, string Key)[] FindRevitSymbols(string source, string[] references)
    {
        var compilation = Create(source, "McpScriptSymbols", references.Select(path => MetadataReference.CreateFromFile(path)));
        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<(int Line, string Key)>();
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            // A type inferred by var is not written in the script, so another year may infer another one.
            if (node is not (ExpressionSyntax or ConstructorInitializerSyntax) || node is IdentifierNameSyntax { IsVar: true }) continue;
            var symbol = model.GetSymbolInfo(node).Symbol;
            if (symbol is IMethodSymbol { AssociatedSymbol: { } owner }) symbol = owner;
            if (symbol is not (INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol) ||
                symbol.DeclaredAccessibility != Accessibility.Public ||
                (symbol as INamedTypeSymbol ?? symbol.ContainingType) is not { } type || !GotchaAnalyzer.IsRevitType(type) ||
                symbol.OriginalDefinition.GetDocumentationCommentId() is not { } key || seen.Contains(key)) continue;
            var position = tree.GetMappedLineSpan(node.Span);
            if (position.Path != SubmittedPath) continue;
            seen.Add(key);
            found.Add((position.StartLinePosition.Line + 1, key));
        }
        return found.ToArray();
    }

    /// <summary>The submitted source as written. Every diagnostic comes from this compilation.</summary>
    internal static CSharpCompilation Create(string source, string assemblyName, IEnumerable<MetadataReference> references) =>
        CSharpCompilation.Create(assemblyName,
            [CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest))],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));

    /// <summary>
    /// The instrumented source, used only for emit. A change here that alters emitted code needs a new CodeSource.CompilerVersion.
    /// </summary>
    internal static CSharpCompilation Rewrite(CSharpCompilation submitted, string transaction)
    {
        var tree = submitted.SyntaxTrees[0];
        var root = tree.GetRoot();
        if (transaction is "auto" or "group") root = new ScopeTrackingRewriter(submitted.GetSemanticModel(tree)).Visit(root)!;
        root = new LoopGuardRewriter().Visit(root)!;
        return submitted.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(root, tree.Options));
    }

    private sealed class ScopeTrackingRewriter(SemanticModel model) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if (node.Expression is not MemberAccessExpressionSyntax member || member.Name.Identifier.ValueText != "Start")
                return visited;
            if (!IsScope(model.GetTypeInfo(member.Expression).Type)) return visited;
            var visitedMember = (MemberAccessExpressionSyntax)visited.Expression;
            return visited.WithExpression(visitedMember.WithExpression(Track(visitedMember.Expression)));
        }

        public override SyntaxNode? VisitConditionalAccessExpression(ConditionalAccessExpressionSyntax node)
        {
            var visited = (ConditionalAccessExpressionSyntax)base.VisitConditionalAccessExpression(node)!;
            if (node.WhenNotNull is InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax member }
                && member.Name.Identifier.ValueText == "Start" && IsScope(model.GetTypeInfo(node.Expression).Type))
                return visited.WithExpression(Track(visited.Expression));
            return visited;
        }

        private static bool IsScope(ITypeSymbol? type)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (current.ToDisplayString() is "Autodesk.Revit.DB.Transaction" or "Autodesk.Revit.DB.SubTransaction"
                    or "Autodesk.Revit.DB.TransactionGroup" or "Autodesk.Revit.DB.EditScope") return true;
            }
            return false;
        }

        private static ExpressionSyntax Track(ExpressionSyntax scope) => SyntaxFactory.InvocationExpression(
            SyntaxFactory.ParseExpression("global::RevitModelMcp.Control.ScriptContext.TrackScope"),
            SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(scope))));
    }
}
