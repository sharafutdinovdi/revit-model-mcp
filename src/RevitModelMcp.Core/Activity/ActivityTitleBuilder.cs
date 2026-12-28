using System.Globalization;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Activity;

/// <summary>
/// Builds short activity pane titles in the interface language. Only queued and running jobs use process wording.
/// Recorded outcomes use completed wording, including previews and unsuccessful operations.
/// </summary>
public static class ActivityTitleBuilder
{
    /// <summary>The name of an AI app for display. The two names set by Model MCP itself are translated.</summary>
    public static string ClientLabel(string clientName) => clientName switch
    {
        "unknown" => Loc.T("Unknown app"),
        "Ribbon" => Loc.T("Ribbon", "client name"),
        _ => clientName
    };

    /// <summary>What a command does, in words. A command without a phrase keeps its own name.</summary>
    public static string CommandLabel(string command) => Operation(command) ?? command;

    /// <summary>
    /// Title of a recorded activity row. Uses the action's own target count when the entry has one, so a
    /// job that touches dependents as a side effect (moving a link along with the dimensions that follow
    /// it) still reads by what was asked for ("Moved 1 element"), not by everything Revit changed.
    /// </summary>
    public static string Build(ActivityEntry entry)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        if (entry.Command == "system-notice") return entry.DisplaySummary;
        if (entry.Command == "run-tool" && entry.ToolName is string toolName)
            return entry.State switch
            {
                "failed" => Failed(toolName),
                "running" or "queued" => Named(Loc.T("Running {0}", "activity title"), toolName),
                _ when entry.Incomplete => Incomplete(toolName),
                _ when entry.DryRun => Previewed(toolName),
                _ => Named(Loc.T("Ran {0}", "activity title"), toolName)
            };
        var count = entry.ActionCount ?? entry.ChangedCount + entry.CreatedCount + entry.DeletedCount;
        return entry.State switch
        {
            "queued" or "running" => InProgress(entry.Command, count),
            "failed" => Failed(CommandLabel(entry.Command)),
            "timeout" or "timed_out" => Named(Loc.T("Timed out: {0}", "activity title"), CommandLabel(entry.Command)),
            "cancelled" or "canceled" => Named(Loc.T("Cancelled: {0}", "activity title"), CommandLabel(entry.Command)),
            _ when entry.Incomplete => Incomplete(CommandLabel(entry.Command)),
            _ when entry.DryRun || entry.State == "dry_run" => Previewed(CommandLabel(entry.Command)),
            _ => Completed(entry.Command, count)
        };
    }

    /// <summary>Title of a job that is still running or waiting in the queue, ending with an ellipsis.</summary>
    public static string BuildRunning(string command) => InProgress(command, 0) + "…";

    private static string Completed(string command, int count) => command switch
    {
        "select" => count == 0 ? Loc.T("Selected elements") : Loc.N("Selected {0} element", "Selected {0} elements", count),
        "show" => count == 0 ? Loc.T("Showed elements") : Loc.N("Showed {0} element", "Showed {0} elements", count),
        "isolate" => count == 0 ? Loc.T("Isolated elements") : Loc.N("Isolated {0} element", "Isolated {0} elements", count),
        "move" => count == 0 ? Loc.T("Moved elements") : Loc.N("Moved {0} element", "Moved {0} elements", count),
        "delete" => count == 0 ? Loc.T("Deleted elements") : Loc.N("Deleted {0} element", "Deleted {0} elements", count),
        "edit-families" => count == 0 ? Loc.T("Edited families") : Loc.N("Edited {0} family", "Edited {0} families", count),
        "remove-links" => count == 0 ? Loc.T("Removed links") : Loc.N("Removed {0} link", "Removed {0} links", count),
        "place-family" => Loc.T("Placed a family"),
        "create-wall" => Loc.T("Created a wall"),
        "set-parameter" => Loc.T("Set a parameter", "activity title, completed"),
        "execute-code" => Loc.T("Executed code"),
        "batch" => Loc.T("Ran a batch"),
        "export-nwc" => Loc.T("Exported NWC"),
        "align-link-datums" => Loc.T("Aligned datums to link"),
        "undo-last" => Loc.T("Undid the last action"),
        "open-document" => Loc.T("Opened the document"),
        "close-document" => Loc.T("Closed the document"),
        "save-document" => Loc.T("Saved the document"),
        "sync-document" => Loc.T("Synchronized with central"),
        "set-view-visibility" => Loc.T("Changed view visibility"),
        _ => Ran(command)
    };

    private static string InProgress(string command, int count) => command switch
    {
        "select" => count == 0 ? Loc.T("Selecting elements") : Loc.N("Selecting {0} element", "Selecting {0} elements", count),
        "show" => count == 0 ? Loc.T("Showing elements") : Loc.N("Showing {0} element", "Showing {0} elements", count),
        "isolate" => count == 0 ? Loc.T("Isolating elements") : Loc.N("Isolating {0} element", "Isolating {0} elements", count),
        "move" => count == 0 ? Loc.T("Moving elements") : Loc.N("Moving {0} element", "Moving {0} elements", count),
        "delete" => count == 0 ? Loc.T("Deleting elements") : Loc.N("Deleting {0} element", "Deleting {0} elements", count),
        "edit-families" => count == 0 ? Loc.T("Editing families") : Loc.N("Editing {0} family", "Editing {0} families", count),
        "remove-links" => count == 0 ? Loc.T("Removing links") : Loc.N("Removing {0} link", "Removing {0} links", count),
        "place-family" => Loc.T("Placing a family"),
        "create-wall" => Loc.T("Creating a wall"),
        "set-parameter" => Loc.T("Setting a parameter"),
        "execute-code" => Loc.T("Executing code"),
        "batch" => Loc.T("Running a batch"),
        "export-nwc" => Loc.T("Exporting NWC"),
        "align-link-datums" => Loc.T("Aligning datums to link"),
        "undo-last" => Loc.T("Undoing the last action"),
        "open-document" => Loc.T("Opening the document"),
        "close-document" => Loc.T("Closing the document"),
        "save-document" => Loc.T("Saving the document"),
        "sync-document" => Loc.T("Synchronizing with central"),
        "set-view-visibility" => Loc.T("Changing view visibility"),
        _ => Running(command)
    };

    /// <summary>A short phrase that reads well after a colon. English uses the verb; other languages can use a noun.</summary>
    private static string? Operation(string command) => command switch
    {
        "select" => Loc.T("select elements", "operation"),
        "show" => Loc.T("show elements", "operation"),
        "isolate" => Loc.T("isolate elements", "operation"),
        "override-graphics" => Loc.T("change element graphics", "operation"),
        "move" => Loc.T("move elements", "operation"),
        "rotate" => Loc.T("rotate elements", "operation"),
        "copy" => Loc.T("copy elements", "operation"),
        "mirror" => Loc.T("mirror elements", "operation"),
        "delete" => Loc.T("delete elements", "operation"),
        "change-type" => Loc.T("change element types", "operation"),
        "set-parameter" => Loc.T("set a parameter", "operation"),
        "update-parameters" => Loc.T("update parameters", "operation"),
        "place-family" => Loc.T("place a family", "operation"),
        "place-families" => Loc.T("place families", "operation"),
        "load-family" => Loc.T("load a family", "operation"),
        "edit-families" => Loc.T("edit families", "operation"),
        "create-wall" => Loc.T("create a wall", "operation"),
        "walls-from-cad" => Loc.T("create walls from CAD", "operation"),
        "create-mep-run" => Loc.T("create an MEP run", "operation"),
        "link-cad" => Loc.T("link a CAD file", "operation"),
        "remove-links" => Loc.T("remove links", "operation"),
        "align-link-datums" => Loc.T("align levels and grids to a link", "operation"),
        "create-view" => Loc.T("create a view", "operation"),
        "duplicate-view" => Loc.T("duplicate a view", "operation"),
        "apply-view-template" => Loc.T("apply a view template", "operation"),
        "set-view-visibility" => Loc.T("change view visibility", "operation"),
        "activate-view" => Loc.T("switch the view", "operation"),
        "close-views" => Loc.T("close views", "operation"),
        "create-sheet" => Loc.T("create a sheet", "operation"),
        "place-views-on-sheet" => Loc.T("place views on a sheet", "operation"),
        "tag-elements" => Loc.T("tag elements", "operation"),
        "create-schedule" => Loc.T("create a schedule", "operation"),
        "new-document" => Loc.T("create a document", "operation"),
        "open-document" => Loc.T("open the document", "operation"),
        "activate-document" => Loc.T("switch the document", "operation"),
        "close-document" => Loc.T("close the document", "operation"),
        "save-document" => Loc.T("save the document", "operation"),
        "sync-document" => Loc.T("synchronize with central", "operation"),
        "process-models" => Loc.T("process models", "operation"),
        "export" => Loc.T("export files", "operation"),
        "export-nwc" => Loc.T("export NWC", "operation"),
        "execute-code" => Loc.T("run code", "operation"),
        "batch" => Loc.T("run a batch", "operation"),
        "undo-last" => Loc.T("undo the last action", "operation"),
        "save-tool" => Loc.T("save a tool", "operation"),
        "run-tool" => Loc.T("run a saved tool", "operation"),
        "delete-tool" => Loc.T("delete a saved tool", "operation"),
        "get-tool" => Loc.T("read a saved tool", "operation"),
        "list-tools" => Loc.T("list saved tools", "operation"),
        "set-read-only" => Loc.T("change Read-only", "operation"),
        _ => null
    };

    private static string Ran(string command) => Operation(command) is string operation
        ? Named(Loc.T("Done: {0}", "activity title"), operation)
        : Named(Loc.T("Ran {0}", "activity title"), command);

    private static string Running(string command) => Operation(command) is string operation
        ? Named(Loc.T("Running: {0}", "activity title"), operation)
        : Named(Loc.T("Running {0}", "activity title"), command);

    private static string Failed(string name) => Named(Loc.T("Failed: {0}", "activity title"), name);

    private static string Incomplete(string name) => Named(Loc.T("Not completed: {0}", "activity title"), name);

    private static string Previewed(string name) => Named(Loc.T("Preview: {0}", "activity title"), name);

    /// <summary>
    /// The titles that take any command or tool name have a context, so <see cref="Loc.Message"/> does not take
    /// another English message that starts with the same word for one of them.
    /// </summary>
    private static string Named(string title, string name) => string.Format(CultureInfo.CurrentCulture, title, name);
}
