using Autodesk.Revit.UI;
using RevitModelMcp.Activity;
using RevitModelMcp.Capture;
using RevitModelMcp.Consent;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Output;
using RevitModelMcp.Policy;

namespace RevitModelMcp.Control;

internal static class MyTools
{
    internal static ToolSession Session { get; } = new();

    internal static ToolStore Store { get; } = new(ToolStore.DefaultDirectory);
    internal static ToolPresentationStore Presentation { get; } = new(ToolStore.DefaultPresentationDirectory);

    internal static void PrepareRun(ActionJobContract action)
    {
        var tool = Store.Get(action.Name ?? throw new ArgumentException(Loc.Source("name is required.")));
        tool.RequireBinding(action.ToolBinding);
        if (tool.PackTransaction is not null) action.TransactionMode = tool.PackTransaction;
        action.Args = ToolArguments.Validate(tool.Parameters, action.ToolArgs);
        action.ToolConfirmationText = ToolSession.RunText(tool, action.Args,
            action.RedactPaths || Environment.GetEnvironmentVariable("REVIT_MCP_REDACT_PATHS") == "1");
        action.ToolName = tool.Name;
        action.ToolRevision = tool.Revision;
        action.ToolMode = tool.Mode;
        action.ToolApprovalBinding = tool.ExecutionApprovalBinding(action.TransactionMode);
        action.Code = tool.Code;
        action.ToolConfirmationText += $" Transaction mode: {action.TransactionMode}.";
    }

    internal static void ExecuteCatalog(UIApplication application, ControlJobParseResult job, DateTimeOffset startedAt)
    {
        ActionResultData? data = null;
        CommandResponse<ActionResultData> response;
        try
        {
            if (job.Command == "save-tool") CheckSaveGate(ConsentSession.Mode);
            else
            {
                if (PolicyProvider.Refusal(job.Command) is string refusal) throw new InvalidOperationException(refusal);
                if (job.Command is not ("list-tools" or "get-tool") && ActionCommandExecutor.ReadOnlyMode)
                    throw new InvalidOperationException(PolicyProvider.ReadOnlyMessage);
            }
            if (job.Error is not null) throw new ArgumentException(job.Error);
            var action = job.Action ?? throw new ArgumentException(Loc.Source("Missing tool arguments."));
            data = job.Command switch
            {
                "list-tools" => List(),
                "get-tool" => Get(action.Name ?? ""),
                "save-tool" => Save(application, action, job),
                "delete-tool" => Delete(action),
                _ => throw new ArgumentException(Loc.Source("Unknown tool command."))
            };
            response = data.CodeError is null
                ? CommandResponse<ActionResultData>.Ok(job.Command, data, 0)
                : CommandResponse<ActionResultData>.Fail(job.Command, data.CodeError, 0);
            response.Data = data;
        }
        catch (Exception exception)
        {
            response = CommandResponse<ActionResultData>.Fail(job.Command, exception.Message, 0);
        }
        if (data?.NeedsConfirmation != true) ActivityRecorder.RecordAction(job, null, data, response, null);
        CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command,
            ReadCommandReader.ReadResponder(application), job.CorrelationId).Write(response);
    }

    private static ActionResultData Get(string name)
    {
        var tool = Store.Get(name);
        return new ActionResultData
        {
            Tool = tool,
            ToolBinding = tool.ApprovalBinding(),
            // Path redaction can rewrite the cases in this response. The hash shows the reader whether they are original.
            TestsHash = tool.Tests is null ? null : CodeSource.CodeHash(tool.Tests),
            Summary = Loc.Source("Retrieved saved tool for review.")
        };
    }

    private static ActionResultData List()
    {
        using var storeLock = Store.AcquireStoreLock();
        var tools = Store.List(out var invalid);
        var catalogue = new PackStore(Store).Catalogue();
        return new ActionResultData
        {
            Tools = tools.Select(tool => tool with { Code = "", Pack = null, Tests = null }).ToList(),
            Invalid = invalid,
            InstalledPacks = catalogue.Select(pack => new InstalledPackSummary(
                PackStore.Identity(pack.Exchange), pack.Exchange.Pack.Name, pack.Exchange.Pack.AiInstruction)).ToArray(),
            PackMembership = catalogue.SelectMany(pack => pack.Members.Where(member => member.Disposition != "missing")
                .Select(member => member.Disposition == "managed"
                    ? new PackToolMembership(member.FinalName, pack.Exchange.Pack.Id, pack.Exchange.Pack.Name, pack.Exchange.Pack.Version)
                    : new PackToolMembership(member.FinalName, Membership: $"modified, was {pack.Exchange.Pack.Id}"))).ToArray(),
            Summary = Loc.Source("Listed saved tools and installed packs.")
        };
    }

    private static ActionResultData Save(UIApplication application, ActionJobContract action, ControlJobParseResult job)
    {
        var mode = ConsentSession.Mode;
        var (definition, _, binding, review) = DescribeSave(action, job.ClientName);
        CheckSaveGate(mode);
        ConsentSession.RequireExecutionAdmission("save-tool", ribbon: false);
        if (mode == CodeConsentMode.Ask) ConsentSession.Consume(binding);
        action.Code = definition.Code;
        action.ToolRevision = definition.Revision;
        var compilation = CodeExecution.Execute(application, null, null, action,
            new ActionCommandExecutor.ActionFailures(), job.ClientName, job.JobId, compileOnly: true);
        if (compilation.CodeError is not null) return compilation;
        if (mode != CodeConsentMode.Ask)
        {
            var confirmation = ConfirmationStore.Gate("save-tool", definition.Name, binding, "", action.ConfirmToken, string.Join(" ", review),
                Loc.Source("Needs confirmation to save {0} ({1}).", definition.Name, definition.Revision), Loc.Source("The tool definition changed. Review it again."));
            if (confirmation is not null)
            {
                confirmation.Tool = definition;
                confirmation.ScriptWarnings = compilation.ScriptWarnings;
                return confirmation;
            }
        }
        Store.Save(definition, () =>
        {
            CheckSaveGate(mode);
            if (DescribeSave(action, job.ClientName).Binding != binding)
                throw new InvalidOperationException(Loc.Source("The saved tool or its pack changed. Review it again."));
        });
        MyToolsRibbon.Refresh();
        return new ActionResultData
        {
            Tool = definition,
            Summary = Loc.Source("Saved {0} ({1}).", definition.Name, definition.Revision),
            ScriptWarnings = compilation.ScriptWarnings
        };
    }

    private static void CheckSaveGate(CodeConsentMode expectedMode)
    {
        if (ResponseDelivery.CancellationRequested?.Invoke() == true)
            throw new OperationCanceledException(Loc.Source("Job cancelled before saving."));
        if (ConsentSession.ExecutionRefusal("save-tool", ConsentSession.CurrentOrigin ?? JobOrigin.Http) is string refusal)
            throw new InvalidOperationException(refusal);
        if (ConsentSession.Mode != expectedMode)
            throw new InvalidOperationException(Loc.Source("The code approval mode changed. Review it again."));
    }

    /// <summary>Describes a save. The review is a list of English sentences.</summary>
    internal static (ToolDefinition Definition, ToolDefinition? Previous, string Binding, IReadOnlyList<string> Review)
        DescribeSave(ActionJobContract action, string clientName)
    {
        var name = action.Name ?? "";
        var packs = new PackStore(Store);
        var (observed, owner) = packs.ObserveWithOwner(name);
        var previous = observed.Definition;
        var code = ToolDefinition.Normalize(action.Code ?? "");
        var definition = new ToolDefinition
        {
            Name = name,
            Description = action.ToolDescription ?? "",
            Parameters = action.ToolParameters ?? "",
            Code = code,
            Mode = action.ToolMode,
            TestedRevitYears = action.ToolYears.Distinct().OrderBy(year => year).ToArray(),
            Created = DateTimeOffset.UtcNow.ToString("O"),
            Author = clientName,
            Revision = ToolDefinition.Hash(code),
            ReplacedRevision = previous?.Revision ?? "",
            Tests = ToolTestCases.Merge(action.ToolTests, previous?.Tests)
        };
        definition.Validate();
        var review = ToolSession.SaveSentences(definition, previous).ToList();
        if (owner is not null) review.Add(Loc.Source("This replaces a managed member of {0} ({1}).", owner.Id, owner.Version));
        var binding = definition.ApprovalBinding() + ":" + observed.Stamp + ":" + owner?.Id + ":" + owner?.Fingerprint;
        return (definition, previous, binding, review);
    }

    private static ActionResultData Delete(ActionJobContract action)
    {
        var name = action.Name ?? "";
        var binding = Store.DeletionBinding(name);
        var confirmation = ConfirmationStore.Gate("delete-tool", name, binding, "",
            action.ConfirmToken, $"Delete saved tool {name} and all its revisions? This cannot be undone.",
            Loc.Source("Needs confirmation to delete {0}.", name), Loc.Source("The tool changed. Review it again."));
        if (confirmation is not null) return confirmation;
        string? note;
        using (Store.AcquireStoreLock())
        {
            Store.Delete(name, binding);
            note = Presentation.Delete(name);
        }
        MyToolsRibbon.Refresh();
        return new ActionResultData
        {
            Summary = note is null ? Loc.Source("Deleted saved tool {0}.", name) : Loc.Source("Deleted saved tool {0}. {1}", name, note)
        };
    }
}
