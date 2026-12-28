using RevitModelMcp.Core.Activity;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Activity;

/// <summary>Activity pane and ribbon text in the interface language.</summary>
public static class PaneText
{
    public static string Caption => Loc.T("Model MCP activity");
    public static string RibbonButton => Loc.T("Activity");
    public static string Now => Loc.T("Now");
    public static string WaitingRevit => Loc.T("Waiting for Revit to be free");
    public static string WaitingApproval => Loc.T("Waiting for approval");
    public static string Running => Loc.T("running", "queue");
    public static string Review => Loc.T("Review");
    public static string Cancel => Loc.T("Cancel");
    public static string Undo => Loc.T("Undo");
    public static string DryRunTag => Loc.T("preview", "activity tag");
    public static string UndoneTag => Loc.T("undone");
    public static string FailedTag => Loc.T("failed", "activity tag");
    public static string ReadOnly => Loc.T("Read-only: agents cannot change the model");
    public static string ReadOnlyNotice => Loc.T("Read-only mode is on.");
    public static string NoActiveDocument => Loc.T("No active Revit document.");
    public static string EmptyTitle => Loc.T("Everything agents do in the model shows up here.");
    public static string EmptyHint => Loc.T("For example, ask: \"compare grids with the architectural link\".");
    public static string PaneUnavailable => Loc.T("The activity pane opens once a model or view is open.");
    public static string Element => Loc.T("Element");
    public static string DeletedElement => Loc.T("Deleted element");
    public static string ShowElements => Loc.T("Show changed elements");
    public static string ReleaseNotes => Loc.T("Release notes");
    public static string SelectInRevit => Loc.T("Select in Revit");
    public static string ZoomTo => Loc.T("Zoom to");
    public static string CopyIds => Loc.T("Copy IDs");
    public static string Isolate => Loc.T("Isolate");
    public static string IsolateTransaction => Loc.T("Isolate MCP elements");
    public static string OpenDocumentToSelect => Loc.T("Open this document to select elements");
    public static string NothingSelectable => Loc.T("No existing elements to select");
    public static string ProvisionalToolTip => Loc.T("Created in a preview and undone, so you cannot select it");
    public static string DeletedItemToolTip => Loc.T("Deleted; not selectable");

    public static string ChangedSection => Spaced(Loc.T("Changed", "elements"));
    public static string CreatedSection => Spaced(Loc.T("Created", "elements"));
    public static string DeletedSection => Spaced(Loc.T("Deleted", "elements"));

    public static string ShowAll(int count) => Loc.F("Show all {0}", count);

    public static string Copied(int count) => Loc.N("Copied {0} ID", "Copied {0} IDs", count);

    public static string QueuePosition(int position) => Loc.F("#{0} in queue", position);

    /// <summary>The row chips. Words fit for one kind of change; more kinds use short signs, and the tooltip has the words.</summary>
    public static string ChangedChip(int count, bool useWords) => useWords ? ChangedWords(count) : $"~{count}";
    public static string CreatedChip(int count, bool useWords) => useWords ? CreatedWords(count) : $"+{count}";
    public static string DeletedChip(int count, bool useWords) => useWords ? DeletedWords(count) : $"\u2212{count}";

    public static string ChipToolTip(string words, int count) => words + Environment.NewLine + Affected(count);

    public static string ChangedWords(int count) => Loc.N("{0} changed", "{0} changed", count);
    public static string CreatedWords(int count) => Loc.N("{0} added", "{0} added", count);
    public static string DeletedWords(int count) => Loc.N("{0} deleted", "{0} deleted", count);

    /// <summary>The English text has one form. The plural call lets other languages have more.</summary>
    public static string Affected(int count) => Loc.N(
        "{0} elements affected, including dependents", "{0} elements affected, including dependents", count);

    /// <summary>The client name of a row. Notices of the add-in itself are stored with the client name "System".</summary>
    public static string Client(ActivityEntry entry) =>
        entry.Command == "system-notice" ? Loc.T("System", "client name") : ActivityTitleBuilder.ClientLabel(entry.ClientName);

    /// <summary>The state of an entry in the dialog that replaces the pane while no document is open.</summary>
    public static string State(string state) => state switch
    {
        "done" => Loc.T("done", "activity state"),
        "failed" => Loc.T("failed", "activity state"),
        "dry_run" => DryRunTag,
        _ => state
    };

    /// <summary>Revit gives category names in its own language. Only the kinds that the add-in stores are translated.</summary>
    public static string? Category(string? category) => category switch
    {
        "View" => Loc.T("View", "element kind"),
        "level" => Loc.T("level", "element kind"),
        "grid" => Loc.T("grid", "element kind"),
        "image" => Loc.T("image", "element kind"),
        "point_cloud" => Loc.T("point_cloud", "element kind"),
        _ => category
    };

    public static string Day(DateTimeOffset time) => Spaced(ActivityDayLabel.For(time, DateTimeOffset.Now));

    /// <summary>
    /// Upper-cases a section label and separates its letters with hair spaces; WPF has no letter spacing.
    /// Chinese, Japanese and Korean text has no letter case and is not spaced.
    /// </summary>
    private static string Spaced(string text) => Loc.Language is "zh-Hans" or "ja" or "ko"
        ? text
        : string.Join("\u200A", text.ToUpper(ActivityDayLabel.Culture).Select(character => character.ToString()));
}

/// <summary>Stable per-client lane colour, used only for the row stripe and the client name.</summary>
internal static class ClientLane
{
    private static readonly string[] Fallback = ["#D16D8A", "#9BB04B", "#C98A5A"];
    private static readonly Dictionary<string, System.Windows.Media.Brush> Cache = new(StringComparer.Ordinal);

    public static System.Windows.Media.Brush For(string? clientName)
    {
        var name = (clientName ?? string.Empty).Trim().ToLowerInvariant();
        if (Cache.TryGetValue(name, out var cached)) return cached;
        var brush = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(Hex(name)));
        brush.Freeze();
        Cache[name] = brush;
        return brush;
    }

    private static string Hex(string name)
    {
        if (name.StartsWith("claude", StringComparison.Ordinal)) return "#D9A441";
        if (name.StartsWith("codex", StringComparison.Ordinal)) return "#3AA9A0";
        if (name.StartsWith("cursor", StringComparison.Ordinal)) return "#4FA3D9";
        // FNV-1a: string.GetHashCode is randomized per process on .NET Core, so it is not stable.
        var hash = 2166136261u;
        foreach (var character in name) hash = (hash ^ character) * 16777619u;
        return Fallback[hash % (uint)Fallback.Length];
    }
}
