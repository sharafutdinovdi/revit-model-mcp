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

    internal static bool Compile(string source, string assemblyName, string transaction, string[] references,
        string? entryContextType, out byte[] assembly, out byte[] symbols,
        out (int Line, int Column, string Id, string Message)[] diagnostics, out bool entryValid)
    {
        var compilation = Create(source, assemblyName, transaction,
            references.Select(GetReference));
        using var assemblyStream = new MemoryStream();
        using var symbolsStream = new MemoryStream();
        var emitted = compilation.Emit(assemblyStream, symbolsStream,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (!emitted.Success)
        {
            assembly = [];
            symbols = [];
            entryValid = false;
            diagnostics = emitted.Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error)
                .Select(item =>
                {
                    var position = item.Location.GetMappedLineSpan().StartLinePosition;
                    return (position.Line + 1, position.Character + 1, item.Id, item.GetMessage());
                }).ToArray();
            return false;
        }
        diagnostics = [];
        assembly = assemblyStream.ToArray();
        symbols = symbolsStream.ToArray();
        entryValid = true;
        if (entryContextType is null) return true;
        var scripts = compilation.GetSymbolsWithName("Script", SymbolFilter.Type).OfType<INamedTypeSymbol>()
            .Where(type => type.DeclaredAccessibility == Accessibility.Public).ToList();
        var methods = scripts.SelectMany(type => type.GetMembers("Execute").OfType<IMethodSymbol>()).ToList();
        entryValid = scripts.Count == 1 && methods.Count == 1 && methods[0].DeclaredAccessibility == Accessibility.Public &&
            methods[0].IsStatic && methods[0].ReturnType.SpecialType == Microsoft.CodeAnalysis.SpecialType.System_Object &&
            methods[0].Parameters.Length == 1 && methods[0].Parameters[0].Type.ToDisplayString() == entryContextType;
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

    internal static CSharpCompilation Create(string source, string assemblyName, string transaction, IEnumerable<MetadataReference> references)
    {
        var tree = CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest));
        var compilation = CSharpCompilation.Create(assemblyName,
            [tree], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release));
        if (transaction is not ("auto" or "group")) return compilation;
        var rewritten = new ScopeTrackingRewriter(compilation.GetSemanticModel(tree)).Visit(tree.GetRoot())!;
        return compilation.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(rewritten, tree.Options));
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
