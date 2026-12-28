using Autodesk.Revit.UI;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Consent;

internal static class CodeReviews
{
    internal static ConsentReview Prepare(UIApplication application, ControlJobParseResult job)
    {
        if (application.Application.IsJournalPlaying()) throw new InvalidOperationException(Loc.Source("Approval is unavailable during journal playback."));
        var action = job.Action ?? throw new InvalidOperationException(Loc.Source("Missing code arguments."));
        if (job.Command == "save-tool")
        {
            var (definition, _, binding, review) = MyTools.DescribeSave(action, job.ClientName);
            action.Code = definition.Code;
            action.ToolRevision = definition.Revision;
            var result = CodeExecution.Execute(application, null, null, action, new ActionCommandExecutor.ActionFailures(), "import", null, compileOnly: true);
            if (result.CodeError is not null)
                throw new InvalidOperationException(string.Join("\n", result.Diagnostics?.Select(item => $"{item.Line}:{item.Column} {item.Id} {item.Message}") ?? [result.CodeError]));
            var text = string.Join(" ", review.Select(sentence => Loc.Message(sentence))) + "\n" + ClientLine(job.ClientName) +
                ApiGotchas.ReviewText(result.ScriptWarnings) + "\n" + Loc.T("Schema:") + "\n" + definition.Parameters;
            if (definition.Tests is not null) text += "\n" + Loc.T("Test cases:") + "\n" + definition.Tests;
            return new ConsentReview(Loc.F("Save tool {0}", definition.Name), text, definition.Code, Loc.T("Save tool"), binding);
        }
        if (job.Command == "run-tool") MyTools.PrepareRun(action);
        return RunReview(job.Command, job.ClientName, action, ConsentSession.ResolveTarget(application, job.TargetDocument));
    }

    internal static ConsentReview RunReview(string command, string clientName, ActionJobContract action,
        Autodesk.Revit.DB.Document? document, string? inputDigests = null, string? managedBinding = null, string? elementIds = null)
    {
        var source = action.Code ?? throw new InvalidOperationException(Loc.Source("Missing source code."));
        CodeSource.ValidateDisplayText(source);
        var heading = (action.ToolName, action.DryRun) switch
        {
            (null, false) => Loc.T("Run C# code"),
            (null, true) => Loc.T("Run C# code as a dry run"),
            (var name, false) => Loc.F("Run {0}", name),
            (var name, true) => Loc.F("Run {0} as a dry run", name)
        };
        var details = new List<string>
        {
            ClientLine(clientName),
            Loc.F("Target model: {0}", document?.Title ?? Loc.T("No model")),
            Loc.F("Transaction: {0}", action.TransactionMode)
        };
        if (action.ToolRevision is not null) details.Add(Loc.F("Revision: {0}", action.ToolRevision));
        if (action.MaxSeconds is int maxSeconds) details.Add(Loc.N("Time limit: {0} seconds", "Time limit: {0} seconds", maxSeconds));
        if (action.Profile) details.Add(Loc.T("Profile: on"));
        if (action.DryRun || action.ToolMode == "read")
            details.Add(Loc.T("Revit rolls back model changes. File, process, network, and explicit save effects are not rolled back."));
        if (inputDigests is not null) details.Add(Loc.T("Input SHA-256 digests:") + "\n" + inputDigests);
        if (elementIds is not null) details.Add(Loc.T("Element inputs:") + "\n" + elementIds);
        details.Add(Loc.T("Arguments:") + "\n" + action.ToolArgs);
        return new(heading, string.Join("\n", details), source, Loc.T("Run"),
            ConsentSession.Binding(command, action, document, managedBinding ?? inputDigests).Fingerprint());
    }

    private static string ClientLine(string clientName) => Loc.F("Client: {0} (reported by the AI app, not verified)", clientName);
}
