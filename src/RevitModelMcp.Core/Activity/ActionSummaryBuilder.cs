using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Activity;

public enum CodeFailureKind { None, Compilation, Execution }

/// <summary>Pure input for <see cref="ActionSummaryBuilder"/>; carries only primitive facts about one action result.</summary>
public sealed class ActionSummaryContext
{
    public string Command { get; init; } = string.Empty;
    public string DocumentTitle { get; init; } = string.Empty;
    public int Count { get; init; }
    public bool DryRun { get; init; }
    public string? Family { get; init; }
    public string? TypeName { get; init; }
    public string? Parameter { get; init; }
    public bool ParameterMissing { get; init; }
    public string? WallType { get; init; }
    public bool Reset { get; init; }
    public bool CadLink { get; init; }
    public int BatchStepCount { get; init; }
    public int ProcessTotal { get; init; }
    public int ProcessFailed { get; init; }
    public int ProcessSkipped { get; init; }
    public int ProcessCancelled { get; init; }
    public string? OpenedAs { get; init; }
    public bool Saved { get; init; }
    public string? TargetPath { get; init; }
    public string? ViewName { get; init; }
    public string? ViewKind { get; init; }
    public string? SheetNumber { get; init; }
    public bool NeedsConfirmation { get; init; }
    public string? ConfirmationText { get; init; }
    public CodeFailureKind CodeFailure { get; init; }
    public bool NoChanges { get; init; }
}

/// <summary>
/// Builds the human-readable <c>summary</c> sentence returned with every action result, and the Revit undo
/// entry name derived from it: <c>MCP (&lt;clientName&gt;): &lt;short summary&gt;</c>, at most 60 characters.
/// The summary is English, because it goes to AI clients and to <c>activity.log</c>; the undo entry name is in
/// the interface language, because a person reads it in the Revit Undo list.
/// </summary>
public static class ActionSummaryBuilder
{
    private const int MaxGroupNameLength = 60;

    public static string BuildSummary(ActionSummaryContext context)
    {
        if (context is null) throw new ArgumentNullException(nameof(context));
        if (context.NeedsConfirmation) return Loc.Source("Needs confirmation: {0}", context.ConfirmationText);
        if (context.Command == "execute-code") return CodeSummary(context);
        var doc = string.IsNullOrWhiteSpace(context.DocumentTitle) ? "the model" : context.DocumentTitle;
        var count = context.Count;
        return context.Command switch
        {
            "select" => Loc.SourceN("Selected {0} element in {1}.", "Selected {0} elements in {1}.", count, doc),
            "show" => Loc.SourceN("Showed {0} element in {1}.", "Showed {0} elements in {1}.", count, doc),
            "isolate" when count == 0 => Loc.Source("Reset temporary isolation in {0}.", doc),
            "isolate" => Loc.SourceN("Isolated {0} element in {1}.", "Isolated {0} elements in {1}.", count, doc),
            "override-graphics" when context.Reset => context.DryRun
                ? Loc.SourceN("Would reset {0} element in {1}.", "Would reset {0} elements in {1}.", count, doc)
                : Loc.SourceN("Reset {0} element in {1}.", "Reset {0} elements in {1}.", count, doc),
            "override-graphics" => context.DryRun
                ? Loc.SourceN("Would highlight {0} element in {1}.", "Would highlight {0} elements in {1}.", count, doc)
                : Loc.SourceN("Highlighted {0} element in {1}.", "Highlighted {0} elements in {1}.", count, doc),
            "move" => context.DryRun
                ? Loc.SourceN("Would move {0} element in {1}.", "Would move {0} elements in {1}.", count, doc)
                : Loc.SourceN("Moved {0} element in {1}.", "Moved {0} elements in {1}.", count, doc),
            "rotate" => context.DryRun
                ? Loc.SourceN("Would rotate {0} element in {1}.", "Would rotate {0} elements in {1}.", count, doc)
                : Loc.SourceN("Rotated {0} element in {1}.", "Rotated {0} elements in {1}.", count, doc),
            "copy" => context.DryRun
                ? Loc.SourceN("Would copy {0} element in {1}.", "Would copy {0} elements in {1}.", count, doc)
                : Loc.SourceN("Copied {0} element in {1}.", "Copied {0} elements in {1}.", count, doc),
            "mirror" => context.DryRun
                ? Loc.SourceN("Would mirror {0} element in {1}.", "Would mirror {0} elements in {1}.", count, doc)
                : Loc.SourceN("Mirrored {0} element in {1}.", "Mirrored {0} elements in {1}.", count, doc),
            "change-type" => context.DryRun
                ? Loc.SourceN("Would change the type of {0} element in {1}.", "Would change the type of {0} elements in {1}.", count, doc)
                : Loc.SourceN("Changed the type of {0} element in {1}.", "Changed the type of {0} elements in {1}.", count, doc),
            "update-parameters" when context.ParameterMissing =>
                Loc.Source("No element has the parameter '{0}'. Nothing changed.", context.Parameter),
            "update-parameters" => context.DryRun
                ? Loc.SourceN("Would update parameter '{1}' on {0} element in {2}.", "Would update parameter '{1}' on {0} elements in {2}.", count, context.Parameter, doc)
                : Loc.SourceN("Updated parameter '{1}' on {0} element in {2}.", "Updated parameter '{1}' on {0} elements in {2}.", count, context.Parameter, doc),
            "delete" => context.DryRun
                ? Loc.SourceN("Would delete {0} element in {1}.", "Would delete {0} elements in {1}.", count, doc)
                : Loc.SourceN("Deleted {0} element in {1}.", "Deleted {0} elements in {1}.", count, doc),
            "place-family" when context.Family is null && string.IsNullOrWhiteSpace(context.TypeName) => context.DryRun
                ? Loc.Source("Would place a family instance in {0}.", doc)
                : Loc.Source("Placed a family instance in {0}.", doc),
            "place-family" => context.DryRun
                ? Loc.Source("Would place {0} in {1}.", FamilyName(context), doc)
                : Loc.Source("Placed {0} in {1}.", FamilyName(context), doc),
            "load-family" => context.DryRun
                ? Loc.SourceN("Would load {0} family in {1}.", "Would load {0} families in {1}.", count, doc)
                : Loc.SourceN("Loaded {0} family in {1}.", "Loaded {0} families in {1}.", count, doc),
            "place-families" => context.DryRun
                ? Loc.SourceN("Would place {0} family in {1}.", "Would place {0} families in {1}.", count, doc)
                : Loc.SourceN("Placed {0} family in {1}.", "Placed {0} families in {1}.", count, doc),
            "create-wall" when string.IsNullOrWhiteSpace(context.WallType) => context.DryRun
                ? Loc.Source("Would create a wall in {0}.", doc)
                : Loc.Source("Created a wall in {0}.", doc),
            "create-wall" => context.DryRun
                ? Loc.Source("Would create a {0} wall in {1}.", context.WallType, doc)
                : Loc.Source("Created a {0} wall in {1}.", context.WallType, doc),
            "create-mep-run" => MepRunSummary(context, doc),
            "link-cad" when context.CadLink => context.DryRun
                ? Loc.Source("Would link CAD in {0}.", doc)
                : Loc.Source("Linked CAD in {0}.", doc),
            "link-cad" => context.DryRun
                ? Loc.Source("Would import CAD in {0}.", doc)
                : Loc.Source("Imported CAD in {0}.", doc),
            "walls-from-cad" => context.DryRun
                ? Loc.SourceN("Would create {0} wall from CAD in {1}.", "Would create {0} walls from CAD in {1}.", count, doc)
                : Loc.SourceN("Created {0} wall from CAD in {1}.", "Created {0} walls from CAD in {1}.", count, doc),
            "create-view" => ViewSummary(context, doc),
            "duplicate-view" => context.DryRun
                ? Loc.Source("Would duplicate view '{0}' in {1}.", context.ViewName, doc)
                : Loc.Source("Duplicated view '{0}' in {1}.", context.ViewName, doc),
            "apply-view-template" => context.DryRun
                ? Loc.SourceN("Would apply a view template to {0} view in {1}.", "Would apply a view template to {0} views in {1}.", count, doc)
                : Loc.SourceN("Applied a view template to {0} view in {1}.", "Applied a view template to {0} views in {1}.", count, doc),
            "create-sheet" => context.DryRun
                ? Loc.Source("Would create sheet '{0} - {1}' in {2}.", context.SheetNumber, context.ViewName, doc)
                : Loc.Source("Created sheet '{0} - {1}' in {2}.", context.SheetNumber, context.ViewName, doc),
            "place-views-on-sheet" => context.DryRun
                ? Loc.SourceN("Would place {0} view on sheet '{1}' in {2}.", "Would place {0} views on sheet '{1}' in {2}.", count, context.ViewName, doc)
                : Loc.SourceN("Placed {0} view on sheet '{1}' in {2}.", "Placed {0} views on sheet '{1}' in {2}.", count, context.ViewName, doc),
            "tag-elements" => context.DryRun
                ? Loc.SourceN("Would create {0} tag in view '{1}' in {2}.", "Would create {0} tags in view '{1}' in {2}.", count, context.ViewName, doc)
                : Loc.SourceN("Created {0} tag in view '{1}' in {2}.", "Created {0} tags in view '{1}' in {2}.", count, context.ViewName, doc),
            "create-schedule" => context.DryRun
                ? Loc.SourceN("Would create schedule '{1}' with {0} field in {2}.", "Would create schedule '{1}' with {0} fields in {2}.", count, context.ViewName, doc)
                : Loc.SourceN("Created schedule '{1}' with {0} field in {2}.", "Created schedule '{1}' with {0} fields in {2}.", count, context.ViewName, doc),
            "set-parameter" => context.DryRun
                ? Loc.Source("Would set parameter '{0}' on 1 element in {1}.", context.Parameter, doc)
                : Loc.Source("Set parameter '{0}' on 1 element in {1}.", context.Parameter, doc),
            "batch" => context.DryRun
                ? Loc.SourceN("Would run a batch of {0} step in {1}.", "Would run a batch of {0} steps in {1}.", context.BatchStepCount, doc)
                : Loc.SourceN("Ran a batch of {0} step in {1}.", "Ran a batch of {0} steps in {1}.", context.BatchStepCount, doc),
            "process-models" when context.ProcessTotal > 0 && context.ProcessCancelled > 0 => context.DryRun
                ? Loc.Source("Previewed {0} of {1} models; {2} failed, {3} skipped, {4} cancelled.",
                    count, context.ProcessTotal, context.ProcessFailed, context.ProcessSkipped, context.ProcessCancelled)
                : Loc.Source("Processed {0} of {1} models; {2} failed, {3} skipped, {4} cancelled.",
                    count, context.ProcessTotal, context.ProcessFailed, context.ProcessSkipped, context.ProcessCancelled),
            "process-models" when context.ProcessTotal > 0 => context.DryRun
                ? Loc.Source("Previewed {0} of {1} models; {2} failed, {3} skipped.", count, context.ProcessTotal, context.ProcessFailed, context.ProcessSkipped)
                : Loc.Source("Processed {0} of {1} models; {2} failed, {3} skipped.", count, context.ProcessTotal, context.ProcessFailed, context.ProcessSkipped),
            "process-models" => context.DryRun
                ? Loc.Source("Previewed {0}.", doc)
                : Loc.Source("Processed {0}.", doc),
            "export-nwc" => context.DryRun
                ? Loc.Source("Would export an NWC file from {0}.", doc)
                : Loc.Source("Exported an NWC file from {0}.", doc),
            "edit-families" => context.DryRun
                ? Loc.SourceN("Would edit {0} family in {1}.", "Would edit {0} families in {1}.", count, doc)
                : Loc.SourceN("Edited {0} family in {1}.", "Edited {0} families in {1}.", count, doc),
            "align-link-datums" => context.DryRun
                ? Loc.Source("Would align link datums in {0}.", doc)
                : Loc.Source("Aligned link datums in {0}.", doc),
            "undo-last" => Loc.Source("Requested undo of the last MCP action in {0}.", doc),
            "open-document" => string.IsNullOrWhiteSpace(context.OpenedAs) || context.OpenedAs == OpenedDocumentMode.Normal
                ? Loc.Source("Opened '{0}'.", doc)
                : Loc.Source("Opened '{0}' ({1}).", doc, context.OpenedAs),
            "close-document" => context.Saved ? Loc.Source("Saved and closed '{0}'.", doc) : Loc.Source("Closed '{0}'.", doc),
            "save-document" => context.TargetPath is null
                ? Loc.Source("Saved '{0}'.", doc)
                : Loc.Source("Saved '{0}' as {1}.", doc, context.TargetPath),
            "sync-document" => Loc.Source("Synchronized '{0}' with its central model.", doc),
            "activate-document" => Loc.Source("Activated '{0}'.", doc),
            "activate-view" => Loc.Source("Activated view '{0}' in '{1}'.", context.ViewName, doc),
            "close-views" => Loc.SourceN("Closed {0} view in '{1}'.", "Closed {0} views in '{1}'.", count, doc),
            "new-document" => Loc.Source("Created '{0}'.", doc),
            "set-view-visibility" => context.DryRun
                ? Loc.SourceN("Would change {0} visibility setting on view '{1}' in {2}.", "Would change {0} visibility settings on view '{1}' in {2}.", count, context.ViewName, doc)
                : Loc.SourceN("Changed {0} visibility setting on view '{1}' in {2}.", "Changed {0} visibility settings on view '{1}' in {2}.", count, context.ViewName, doc),
            "remove-links" => context.DryRun
                ? Loc.SourceN("Would remove {0} link in {1}.", "Would remove {0} links in {1}.", count, doc)
                : Loc.SourceN("Removed {0} link in {1}.", "Removed {0} links in {1}.", count, doc),
            _ => Loc.Source("Ran {0} in {1}.", context.Command, doc)
        };
    }

    /// <summary>Code is the only action that can run without an open document.</summary>
    private static string CodeSummary(ActionSummaryContext context)
    {
        var doc = context.DocumentTitle;
        var hasDocument = !string.IsNullOrWhiteSpace(doc);
        return context.CodeFailure switch
        {
            CodeFailureKind.Compilation => hasDocument ? Loc.Source("Code failed to compile in {0}.", doc) : Loc.Source("Code failed to compile in the model."),
            CodeFailureKind.Execution => hasDocument ? Loc.Source("Code failed in {0}.", doc) : Loc.Source("Code failed in the model."),
            _ when context.DryRun => hasDocument ? Loc.Source("Ran a code preview in {0}.", doc) : Loc.Source("Ran a code preview in the model."),
            _ when context.NoChanges => hasDocument
                ? Loc.Source("Executed code in {0}. It changed nothing, so no undo entry was kept.", doc)
                : Loc.Source("Executed code in the model. It changed nothing, so no undo entry was kept."),
            _ => hasDocument ? Loc.Source("Executed code in {0}.", doc) : Loc.Source("Executed code in the model.")
        };
    }

    public static string BuildGroupName(string clientName, string summary)
    {
        var name = string.IsNullOrWhiteSpace(clientName) ? "unknown" : clientName.Trim();
        var prefix = $"MCP ({name}): ";
        if (prefix.Length >= MaxGroupNameLength) return Truncate(prefix, MaxGroupNameLength);
        var available = MaxGroupNameLength - prefix.Length;
        var trimmedSummary = Loc.Message(summary ?? string.Empty).TrimEnd('.', '。', ' ');
        var shortSummary = trimmedSummary.Length <= available ? trimmedSummary : Truncate(trimmedSummary, available);
        return prefix + shortSummary;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        return maxLength <= 1 ? value.Substring(0, maxLength) : value.Substring(0, maxLength - 1).TrimEnd() + "…";
    }

    private static string? FamilyName(ActionSummaryContext context) =>
        string.IsNullOrWhiteSpace(context.TypeName) ? context.Family : $"{context.Family}: {context.TypeName}";

    private static string MepRunSummary(ActionSummaryContext context, string doc) => context.ViewKind switch
    {
        "duct" => context.DryRun
            ? Loc.SourceN("Would create {0} segment of duct in {1}.", "Would create {0} segments of duct in {1}.", context.Count, doc)
            : Loc.SourceN("Created {0} segment of duct in {1}.", "Created {0} segments of duct in {1}.", context.Count, doc),
        "pipe" => context.DryRun
            ? Loc.SourceN("Would create {0} segment of pipe in {1}.", "Would create {0} segments of pipe in {1}.", context.Count, doc)
            : Loc.SourceN("Created {0} segment of pipe in {1}.", "Created {0} segments of pipe in {1}.", context.Count, doc),
        "cable_tray" => context.DryRun
            ? Loc.SourceN("Would create {0} segment of cable tray in {1}.", "Would create {0} segments of cable tray in {1}.", context.Count, doc)
            : Loc.SourceN("Created {0} segment of cable tray in {1}.", "Created {0} segments of cable tray in {1}.", context.Count, doc),
        "conduit" => context.DryRun
            ? Loc.SourceN("Would create {0} segment of conduit in {1}.", "Would create {0} segments of conduit in {1}.", context.Count, doc)
            : Loc.SourceN("Created {0} segment of conduit in {1}.", "Created {0} segments of conduit in {1}.", context.Count, doc),
        _ => context.DryRun
            ? Loc.SourceN("Would create {0} segment of {1} in {2}.", "Would create {0} segments of {1} in {2}.", context.Count, context.ViewKind?.Replace('_', ' '), doc)
            : Loc.SourceN("Created {0} segment of {1} in {2}.", "Created {0} segments of {1} in {2}.", context.Count, context.ViewKind?.Replace('_', ' '), doc)
    };

    private static string ViewSummary(ActionSummaryContext context, string doc) => context.ViewKind switch
    {
        "floor_plan" => context.DryRun
            ? Loc.Source("Would create floor plan '{0}' in {1}.", context.ViewName, doc)
            : Loc.Source("Created floor plan '{0}' in {1}.", context.ViewName, doc),
        "ceiling_plan" => context.DryRun
            ? Loc.Source("Would create ceiling plan '{0}' in {1}.", context.ViewName, doc)
            : Loc.Source("Created ceiling plan '{0}' in {1}.", context.ViewName, doc),
        "structural_plan" => context.DryRun
            ? Loc.Source("Would create structural plan '{0}' in {1}.", context.ViewName, doc)
            : Loc.Source("Created structural plan '{0}' in {1}.", context.ViewName, doc),
        "3d" => context.DryRun
            ? Loc.Source("Would create 3D view '{0}' in {1}.", context.ViewName, doc)
            : Loc.Source("Created 3D view '{0}' in {1}.", context.ViewName, doc),
        "drafting" => context.DryRun
            ? Loc.Source("Would create drafting view '{0}' in {1}.", context.ViewName, doc)
            : Loc.Source("Created drafting view '{0}' in {1}.", context.ViewName, doc),
        "section" => context.DryRun
            ? Loc.Source("Would create section '{0}' in {1}.", context.ViewName, doc)
            : Loc.Source("Created section '{0}' in {1}.", context.ViewName, doc),
        _ => context.DryRun
            ? Loc.Source("Would create view '{0}' in {1}.", context.ViewName, doc)
            : Loc.Source("Created view '{0}' in {1}.", context.ViewName, doc)
    };
}
