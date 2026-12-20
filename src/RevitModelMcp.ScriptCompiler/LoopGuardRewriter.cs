using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RevitModelMcp.Control;

/// <summary>Injects a single-line cancellation and profiling tick at the start of every loop body without moving any line.</summary>
internal sealed class LoopGuardRewriter : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        var line = Line(node);
        var visited = (ForStatementSyntax)base.VisitForStatement(node)!;
        return visited.WithStatement(Guard(visited.Statement, line));
    }

    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
    {
        var line = Line(node);
        var visited = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
        return visited.WithStatement(Guard(visited.Statement, line));
    }

    public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node)
    {
        var line = Line(node);
        var visited = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(node)!;
        return visited.WithStatement(Guard(visited.Statement, line));
    }

    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        var line = Line(node);
        var visited = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
        return visited.WithStatement(Guard(visited.Statement, line));
    }

    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        var line = Line(node);
        var visited = (DoStatementSyntax)base.VisitDoStatement(node)!;
        return visited.WithStatement(Guard(visited.Statement, line));
    }

    private static int Line(SyntaxNode node) => node.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;

    private static StatementSyntax Guard(StatementSyntax body, int line)
    {
        var guard = SyntaxFactory.ParseStatement(
            "global::RevitModelMcp.Core.Control.ScriptExecutionGuard.Tick(" + line + "); ");
        return body is BlockSyntax block
            ? block.WithStatements(block.Statements.Insert(0, guard))
            : SyntaxFactory.Block(guard, body);
    }
}
