using System.Collections.Concurrent;
using System.IO;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

namespace RevitModelMcp.Control;

internal static class ScriptCompilation
{
    private static readonly ConcurrentDictionary<string, (DateTime Modified, long Length, MetadataReference Reference)> References =
        new(StringComparer.Ordinal);
    private const string AsyncVoidMessage = "async void is not allowed in scripts: nothing can catch an error or a cancellation " +
        "inside it, so it could end Revit. Return Task (for a lambda, use Func<Task>) and wait for it.";

    internal static bool Compile(string source, string assemblyName, string transaction, string[] references,
        string? entryContextType, out byte[] assembly, out byte[] symbols,
        out (int Line, int Column, string Id, string Message)[] diagnostics, out bool entryValid)
    {
        var submitted = Create(source, assemblyName, references.Select(GetReference));
        using var assemblyStream = new MemoryStream();
        using var symbolsStream = new MemoryStream();
        var refused = Refusals(submitted);
        var emitted = refused.Count > 0 ? null : Rewrite(submitted, transaction).Emit(assemblyStream, symbolsStream,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (emitted is not { Success: true })
        {
            assembly = [];
            symbols = [];
            entryValid = false;
            diagnostics = (emitted is null ? CompilerErrors(submitted).Concat(refused) : Errors(submitted, emitted)).Select(item =>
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

    private static MetadataReference GetReference(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return MetadataReference.CreateFromFile(path);
        if (References.TryGetValue(path, out var cached) && cached.Modified == file.LastWriteTimeUtc && cached.Length == file.Length)
            return cached.Reference;
        var reference = LoadReference(path);
        // A replaced reference is not disposed because another compilation may still use it.
        References[path] = (file.LastWriteTimeUtc, file.Length, reference);
        return reference;
    }

    /// <summary>Keeps only the metadata in memory. The file is closed on return, so it can be updated.</summary>
    private static MetadataReference LoadReference(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var module = ModuleMetadata.CreateFromStream(stream, PEStreamOptions.PrefetchMetadata);
            if (module.GetModuleNames().IsEmpty) return AssemblyMetadata.Create(module).GetReference(filePath: path);
            module.Dispose();
        }
        catch (BadImageFormatException) { }
        // Roslyn resolves the other files of a multi-file assembly and reports damaged images as diagnostics.
        return MetadataReference.CreateFromFile(path);
    }

    /// <summary>Compiles in memory without emitting or loading an assembly. True means no errors and a valid entry point.</summary>
    internal static bool Check(string source, string assemblyName, string[] references, string entryContextType,
        out (int Line, int Column, string Id, string Message, string? Symbol, string? Receiver, (string Name, string Kind, string? Signature)[] NearMatches)[] errors,
        out (int Line, int Column, string Id, string Message)[] warnings, out bool entryValid)
    {
        var compilation = Create(source, assemblyName, references.Select(GetReference));
        var all = compilation.GetDiagnostics();
        var finder = new NearMatchFinder(compilation);
        errors = all.Where(item => item.Severity == DiagnosticSeverity.Error).Concat(Refusals(compilation)).Select(item =>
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
        var errors = CompilerErrors(submitted).ToList();
        return errors.Count > 0 ? errors : emitted.Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error).ToList();
    }

    private static IEnumerable<Diagnostic> CompilerErrors(CSharpCompilation submitted) =>
        submitted.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error);

    /// <summary>
    /// Finds every async void method, local function and lambda. An exception there goes to the thread pool or the UI message loop
    /// instead of the script, even when it is thrown by a helper or a loop guard, so no loop check can be made safe inside one.
    /// </summary>
    internal static IReadOnlyList<Diagnostic> Refusals(CSharpCompilation submitted)
    {
        var tree = submitted.SyntaxTrees[0];
        var model = submitted.GetSemanticModel(tree);
        return tree.GetRoot().DescendantNodes().Select(node => node switch
        {
            MethodDeclarationSyntax method when method.Modifiers.Any(SyntaxKind.AsyncKeyword) =>
                (Symbol: model.GetDeclaredSymbol(method), Token: method.Identifier),
            LocalFunctionStatementSyntax local when local.Modifiers.Any(SyntaxKind.AsyncKeyword) =>
                (Symbol: model.GetDeclaredSymbol(local) as IMethodSymbol, Token: local.Identifier),
            AnonymousFunctionExpressionSyntax lambda when lambda.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword) =>
                (Symbol: model.GetSymbolInfo(lambda).Symbol as IMethodSymbol, Token: lambda.AsyncKeyword),
            _ => default
        }).Where(item => item.Symbol is { ReturnsVoid: true })
            .Select(item => Diagnostic.Create("MCP0001", "Script", AsyncVoidMessage, DiagnosticSeverity.Error, DiagnosticSeverity.Error,
                isEnabledByDefault: true, warningLevel: 0, location: item.Token.GetLocation())).ToList();
    }

    /// <summary>One-based position in the submitted text. Anything in the generated wrapper maps to the last submitted line.</summary>
    private static (int Line, int Column) Position(Diagnostic diagnostic)
    {
        const string submittedPath = "submitted.cs";
        var mapped = diagnostic.Location.GetMappedLineSpan();
        if (mapped.Path != submittedPath && diagnostic.Location.SourceTree is { } tree)
        {
            var region = tree.GetLineMappings().LastOrDefault(item => item.MappedSpan.Path == submittedPath);
            if (region.MappedSpan.Path == submittedPath)
            {
                var lines = tree.GetText().Lines;
                var last = region.Span.End.Line;
                while (last > region.Span.Start.Line && string.IsNullOrWhiteSpace(lines[last].ToString())) last--;
                return (region.MappedSpan.StartLinePosition.Line + last - region.Span.Start.Line + 1, 1);
            }
        }
        return (mapped.StartLinePosition.Line + 1, mapped.StartLinePosition.Character + 1);
    }

    /// <summary>
    /// Mirrors the reflection checks of the script runner: one public top-level non-generic Script type with one public static
    /// Execute, called with the context by value.
    /// </summary>
    private static bool HasValidEntry(CSharpCompilation compilation, string entryContextType)
    {
        var scripts = compilation.GetSymbolsWithName("Script", SymbolFilter.Type).OfType<INamedTypeSymbol>()
            .Where(type => type is { DeclaredAccessibility: Accessibility.Public, ContainingType: null, Arity: 0 }).ToList();
        if (scripts.Count != 1) return false;
        var methods = scripts[0].GetMembers("Execute").OfType<IMethodSymbol>()
            .Where(method => method is { DeclaredAccessibility: Accessibility.Public, IsStatic: true }).ToList();
        // A dynamic return value is object at run time.
        return methods is [{ Arity: 0, RefKind: RefKind.None, Parameters: [{ RefKind: RefKind.None } context] } entry] &&
            (entry.ReturnType.SpecialType == Microsoft.CodeAnalysis.SpecialType.System_Object || entry.ReturnType.TypeKind == TypeKind.Dynamic) &&
            context.Type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString() == entryContextType;
    }

    /// <summary>Builds a semantic model for the source and reports API gotchas. Nothing is emitted or loaded.</summary>
    internal static (int Line, string RuleId, string Member, string Severity, string Category, string Confidence, string Message, string SuggestedFix)[]
        AnalyzeGotchas(string source, string transaction, int revitYear, string[] references)
    {
        var compilation = Create(source, "McpScriptAnalysis", references.Select(GetReference));
        var tree = compilation.SyntaxTrees[0];
        return GotchaAnalyzer.Analyze(tree, compilation.GetSemanticModel(tree), transaction, revitYear);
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
