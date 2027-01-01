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
            var facts = new List<ConsentFact> { new(Loc.T("Description"), DisplayText.Block(definition.Description), IsBlock: true) };
            facts.AddRange(review.Select(sentence => new ConsentFact(Loc.Message(sentence))));
            facts.Add(ClientFact(job.ClientName));
            facts.Add(new(Loc.T("Version ID"), definition.Revision));
            if (ApiGotchas.ReviewText(result.ScriptWarnings) is { Length: > 0 } warnings) facts.Add(new(DisplayText.Block(warnings).Trim()));
            facts.Add(new(Loc.T("Schema:"), DisplayText.Json(definition.Parameters), IsBlock: true));
            if (definition.Tests is not null) facts.Add(new(Loc.T("Test cases:"), DisplayText.Json(definition.Tests), IsBlock: true));
            return new ConsentReview(Loc.F("Save tool {0}", definition.Name), null, facts, definition.Code, Loc.T("Save tool"), binding);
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
        var facts = new List<ConsentFact>();
        if (action.ToolName is not null) facts.Add(new(Loc.T("Tool ID"), action.ToolName));
        if (action.ToolRevision is not null) facts.Add(new(Loc.T("Version ID"), action.ToolRevision));
        facts.Add(new(Loc.F("Transaction: {0}", action.TransactionMode)));
        // Only a saved tool has a read mode. Direct code keeps its changes even when the request calls itself a read.
        facts.Add(UndoFact(keepsChanges: !action.DryRun && (action.ToolName is null || action.ToolMode != "read")));
        facts.Add(ClientFact(clientName));
        if (action.MaxSeconds is int maxSeconds) facts.Add(new(Loc.N("Time limit: {0} seconds", "Time limit: {0} seconds", maxSeconds)));
        if (action.Profile) facts.Add(new(Loc.T("Profile: on")));
        if (inputDigests is not null) facts.Add(new(Loc.T("Input SHA-256 digests:"), DisplayText.Block(inputDigests), IsBlock: true));
        if (elementIds is not null) facts.Add(new(Loc.T("Element inputs:"), DisplayText.Json(elementIds), IsBlock: true));
        var redactPaths = action.RedactPaths || Environment.GetEnvironmentVariable("REVIT_MCP_REDACT_PATHS") == "1";
        facts.Add(new(Loc.T("Arguments:"), DisplayText.Json(action.ToolArgs), IsBlock: true)
        {
            ChatValue = redactPaths ? DisplayText.ChatJson(action.ToolArgs, redactPaths) : null
        });
        return new(heading, DisplayText.Line(document?.Title ?? Loc.T("No model")), facts, source, Loc.T("Approve and run"),
            ConsentSession.Binding(command, action, document, managedBinding ?? inputDigests).Fingerprint());
    }

    /// <summary>Both transaction modes keep all changes in one group per model, but only for models that are open when the run starts.</summary>
    internal static ConsentFact UndoFact(bool keepsChanges) => new(keepsChanges
        ? Loc.T("Undo in Revit takes back the changes in one step in each model that was open before the run. Models that the code opens are not covered.")
        : Loc.T("Revit does not keep the changes in models that were open before the run. Models that the code opens are not covered."));

    internal static ConsentFact PackFact(string? name, string? version) =>
        new(Loc.F("Pack: {0} {1}", DisplayText.Line(name, DisplayText.NameLength), DisplayText.Line(version, DisplayText.NameLength)));

    internal static ConsentFact[] PublisherFacts(string? publisher, bool pinned) =>
    [
        new(Loc.T("Publisher named in the pack"), DisplayText.Line(publisher, DisplayText.NameLength)),
        new(pinned ? PinnedText : Loc.T("Publisher not verified"))
    ];

    /// <summary>The label of a pack whose fingerprint is built into this version. The store build has no pack catalog to name.</summary>
#if STORE_CHANNEL
    internal static string PinnedText => Loc.T("Official");
#else
    internal static string PinnedText => Loc.T("From the Model MCP catalog");
#endif

    internal static ConsentFact ClientFact(string clientName) =>
        new(Loc.F("Client: {0} (reported by the AI app, not verified)", DisplayText.Line(clientName, DisplayText.NameLength)));
}
