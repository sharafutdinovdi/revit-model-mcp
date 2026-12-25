using Autodesk.Revit.UI;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Consent;

internal static class CodeReviews
{
    internal static ConsentReview Prepare(UIApplication application, ControlJobParseResult job)
    {
        if (application.Application.IsJournalPlaying()) throw new InvalidOperationException("Approval is unavailable during journal playback.");
        var action = job.Action ?? throw new InvalidOperationException("Missing code arguments.");
        if (job.Command == "save-tool")
        {
            var (definition, _, binding, text) = MyTools.DescribeSave(action, job.ClientName);
            action.Code = definition.Code;
            action.ToolRevision = definition.Revision;
            var result = CodeExecution.Execute(application, null, null, action, new ActionCommandExecutor.ActionFailures(), "import", null, compileOnly: true);
            if (result.CodeError is not null)
                throw new InvalidOperationException(string.Join("\n", result.Diagnostics?.Select(item => $"{item.Line}:{item.Column} {item.Id} {item.Message}") ?? [result.CodeError]));
            return new ConsentReview($"Save tool {definition.Name}",
                $"{text}\nClient: {job.ClientName} (reported by the AI app, not verified){ApiGotchas.ReviewText(result.ScriptWarnings)}\nSchema:\n{definition.Parameters}{(definition.Tests is null ? "" : "\nTest cases:\n" + definition.Tests)}",
                definition.Code, "Save tool", binding);
        }
        if (job.Command == "run-tool") MyTools.PrepareRun(action);
        return RunReview(job.Command, job.ClientName, action, ConsentSession.ResolveTarget(application, job.TargetDocument));
    }

    internal static ConsentReview RunReview(string command, string clientName, ActionJobContract action,
        Autodesk.Revit.DB.Document? document, string? inputDigests = null, string? managedBinding = null, string? elementIds = null)
    {
        var source = action.Code ?? throw new InvalidOperationException("Missing source code.");
        CodeSource.ValidateDisplayText(source);
        var heading = action.ToolName is null ? "Run C# code" : $"Run {action.ToolName}";
        if (action.DryRun) heading += " as a dry run";
        var details = $"Client: {clientName} (reported by the AI app, not verified)\nTarget model: {document?.Title ?? "No model"}\nTransaction: {action.TransactionMode}";
        if (action.ToolRevision is not null) details += $"\nRevision: {action.ToolRevision}";
        if (action.MaxSeconds is int maxSeconds) details += $"\nTime limit: {maxSeconds} seconds";
        if (action.Profile) details += "\nProfile: on";
        if (action.DryRun || action.ToolMode == "read") details += "\nRevit rolls back model changes. File, process, network, and explicit save effects are not rolled back.";
        if (inputDigests is not null) details += "\nInput SHA-256 digests:\n" + inputDigests;
        if (elementIds is not null) details += "\nElement inputs:\n" + elementIds;
        details += "\nArguments:\n" + action.ToolArgs;
        return new(heading, details, source, "Run", ConsentSession.Binding(command, action, document, managedBinding ?? inputDigests).Fingerprint());
    }
}
