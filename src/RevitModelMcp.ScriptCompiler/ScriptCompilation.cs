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
    private const string SubmittedPath = "submitted.cs";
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

    /// <summary>
    /// Lists each public Revit API symbol the submitted code uses, once, as a documentation ID with its first line, and each name
    /// that did not bind. The compiler reports no error for a name on an erroneous expression, so diagnostics alone miss some.
    /// </summary>
    /// <returns>
    /// For an unbound name: Owner is the full receiver type, and OwnerName is the written name of a receiver type that did not bind either.
    /// HasReceiver is false for a name that stands alone.
    /// </returns>
    internal static ((int Line, string Key)[] Symbols, (int Line, string Name, bool HasReceiver, string? Owner, string? OwnerName)[] Unbound)
        FindRevitSymbols(string source, string[] references)
    {
        var compilation = Create(source, "McpScriptSymbols", references.Select(path => MetadataReference.CreateFromFile(path)));
        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);
        var hasErrors = model.GetDiagnostics().Any(item => item.Severity == DiagnosticSeverity.Error);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<(int Line, string Key)>();
        var unbound = new List<(int Line, string Name, bool HasReceiver, string? Owner, string? OwnerName)>();
        // Submitted code starts after the first marker, which the wrapper writes. A #line directive in the code moves mapped
        // positions only, so it cannot hide a symbol here. Only closing brackets follow the code.
        const string marker = "\n#line 1 \"" + SubmittedPath + "\"\n";
        var start = source.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var firstLine = tree.GetText().Lines.GetLinePosition(start).Line;
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            // A type inferred by var is not written in the script, so another year may infer another one.
            if (node is not (ExpressionSyntax or ConstructorInitializerSyntax) || node is IdentifierNameSyntax { IsVar: true }) continue;
            if (node.SpanStart < start) continue;
            var line = tree.GetLineSpan(node.Span).StartLinePosition.Line - firstLine + 1;
            var info = model.GetSymbolInfo(node);
            var symbol = info.Symbol;
            // A method group in nameof compiles without choosing an overload.
            if (symbol is null && (hasErrors || info.CandidateReason is CandidateReason.LateBound or CandidateReason.MemberGroup) &&
                Unbound(node, info, model) is { } name)
                unbound.Add((line, name.Name, name.HasReceiver, name.Owner, name.OwnerName));
            if (symbol is IMethodSymbol { AssociatedSymbol: { } owner }) symbol = owner;
            if (symbol is not (INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol) ||
                symbol.DeclaredAccessibility != Accessibility.Public ||
                (symbol as INamedTypeSymbol ?? symbol.ContainingType) is not { } type || !GotchaAnalyzer.IsRevitType(type) ||
                symbol.OriginalDefinition.GetDocumentationCommentId() is not { } key || !seen.Add(key)) continue;
            found.Add((line, key));
        }
        return (found.ToArray(), unbound.Distinct().ToArray());
    }

    private static (string Name, bool HasReceiver, string? Owner, string? OwnerName)? Unbound(SyntaxNode node, SymbolInfo info, SemanticModel model)
    {
        ITypeSymbol? type;
        ExpressionSyntax? receiver = null;
        string name;
        switch (node)
        {
            case BaseObjectCreationExpressionSyntax creation:
                name = "#ctor";
                type = model.GetTypeInfo(creation).Type;
                break;
            case SimpleNameSyntax simple when simple.Identifier.ValueText is not ("_" or "nameof") &&
                simple.Parent is not (NameEqualsSyntax or NameColonSyntax { Parent: ArgumentSyntax }):
                name = simple.Identifier.ValueText;
                if (simple.Parent is MemberAccessExpressionSyntax access && access.Name == simple) receiver = access.Expression;
                else if (simple.Parent is QualifiedNameSyntax qualified && qualified.Right == simple) receiver = qualified.Left;
                else if (simple.Parent is MemberBindingExpressionSyntax)
                    receiver = simple.Ancestors().OfType<ConditionalAccessExpressionSyntax>().First(item => item.WhenNotNull.Span.Contains(simple.Span)).Expression;
                else if (simple.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax created } } assignment &&
                         assignment.Left == simple) receiver = created;
                else if (simple.Parent is NameColonSyntax) return (name, true, null, null);
                if (receiver is not null && model.GetSymbolInfo(receiver).Symbol is INamespaceSymbol) receiver = null;
                type = receiver is null ? null : model.GetTypeInfo(receiver).Type;
                break;
            default:
                return null;
        }
        // Erroneous arguments leave the call unbound, but the candidates still name the type.
        if (info.CandidateSymbols.FirstOrDefault()?.ContainingType is { } declaring) return (name, true, FullName(declaring), null);
        var hasReceiver = receiver is not null || name == "#ctor";
        if (type is not (null or IErrorTypeSymbol or IDynamicTypeSymbol)) return (name, hasReceiver, FullName(type), null);
        var written = type is IErrorTypeSymbol { Name.Length: > 0 } ? type.Name : receiver switch
        {
            SimpleNameSyntax plain when model.GetSymbolInfo(plain).Symbol is null => plain.Identifier.ValueText,
            MemberAccessExpressionSyntax { Name: var last } member when model.GetSymbolInfo(member.Expression).Symbol is INamespaceSymbol => last.Identifier.ValueText,
            _ => null
        };
        return (name, hasReceiver, null, written);
    }

    private static string FullName(ITypeSymbol type) =>
        type.OriginalDefinition.GetDocumentationCommentId() is { } key && key.StartsWith("T:", StringComparison.Ordinal) ? key.Substring(2) : type.ToDisplayString();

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
