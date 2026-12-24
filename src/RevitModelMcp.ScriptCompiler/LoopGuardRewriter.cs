using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RevitModelMcp.Control;

/// <summary>
/// Injects a single-line cancellation and profiling tick at the start of every loop body, and marks finally blocks and Dispose
/// methods as cleanup, without moving any line.
/// </summary>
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

    public override SyntaxNode? VisitFinallyClause(FinallyClauseSyntax node)
    {
        var visited = (FinallyClauseSyntax)base.VisitFinallyClause(node)!;
        return visited.WithBlock(Cleanup(visited.Block));
    }

    // A using statement calls Dispose from a finally block that has no syntax of its own.
    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
        return node.Identifier.ValueText is "Dispose" or "DisposeAsync" && visited.Body is { } body
            ? visited.WithBody(Cleanup(body)) : visited;
    }

    private static BlockSyntax Cleanup(BlockSyntax body) => SyntaxFactory.Block(
        SyntaxFactory.ParseStatement("global::RevitModelMcp.Core.Control.ScriptExecutionGuard.EnterCleanup(); "),
        SyntaxFactory.TryStatement(body, default, SyntaxFactory.FinallyClause(SyntaxFactory.Block(
            SyntaxFactory.ParseStatement("global::RevitModelMcp.Core.Control.ScriptExecutionGuard.LeaveCleanup(); ")))));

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
