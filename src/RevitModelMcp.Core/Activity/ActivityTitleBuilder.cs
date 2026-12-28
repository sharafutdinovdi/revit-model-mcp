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
        "unknown" => Loc.T("unknown", "client name"),
        "Ribbon" => Loc.T("Ribbon", "client name"),
        _ => clientName
    };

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
                "running" or "queued" => Running(toolName),
                _ when entry.DryRun => Previewed(toolName),
                _ => Ran(toolName)
            };
        var count = entry.ActionCount ?? entry.ChangedCount + entry.CreatedCount + entry.DeletedCount;
        return entry.State switch
        {
            "queued" or "running" => InProgress(entry.Command, count),
            "failed" => Failed(entry.Command),
            "timeout" or "timed_out" => Named(Loc.T("Timed out {0}", "activity title"), entry.Command),
            "cancelled" or "canceled" => Named(Loc.T("Cancelled {0}", "activity title"), entry.Command),
            _ when entry.DryRun || entry.State == "dry_run" => Previewed(entry.Command),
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

    private static string Ran(string name) => Named(Loc.T("Ran {0}", "activity title"), name);

    private static string Running(string name) => Named(Loc.T("Running {0}", "activity title"), name);

    private static string Failed(string name) => Named(Loc.T("Failed {0}", "activity title"), name);

    private static string Previewed(string name) => Named(Loc.T("Previewed {0}", "activity title"), name);

    /// <summary>
    /// The titles that take any command or tool name have a context, so <see cref="Loc.Message"/> does not take
    /// another English message that starts with the same word for one of them.
    /// </summary>
    private static string Named(string title, string name) => string.Format(CultureInfo.CurrentCulture, title,
        name == "execute-code" ? Loc.T("execute-code", "activity title") : name);
}
