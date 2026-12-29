using System.Runtime.Serialization;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Activity;

/// <summary>Lifecycle state of one recorded MCP job, shown as a status icon in the activity pane.</summary>
public enum ActivityState
{
    Queued,
    Running,
    Done,
    Failed,
    DryRun
}

/// <summary>One element touched by an action, as shown in an expanded activity row.</summary>
[DataContract]
public sealed class ActivityElementRef
{
    [DataMember(Name = "id")] public long Id { get; set; }
    [DataMember(Name = "category", EmitDefaultValue = false)] public string? Category { get; set; }
    [DataMember(Name = "name", EmitDefaultValue = false)] public string? Name { get; set; }
}

/// <summary>One entry in the in-memory activity ring buffer and the <c>activity.log</c> JSON-lines file.</summary>
[DataContract]
public sealed class ActivityEntry
{
    private string? _displaySummary;

    [DataMember(Name = "id")] public string Id { get; set; } = string.Empty;
    [DataMember(Name = "time")] public DateTimeOffset Time { get; set; }
    [DataMember(Name = "clientName")] public string ClientName { get; set; } = "unknown";
    [DataMember(Name = "command")] public string Command { get; set; } = string.Empty;
    [DataMember(Name = "toolName", EmitDefaultValue = false)] public string? ToolName { get; set; }
    [DataMember(Name = "document")] public string Document { get; set; } = string.Empty;
    [DataMember(Name = "state")] public string State { get; set; } = "done";
    [DataMember(Name = "summary")] public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// Why the job failed or did not do all of its work, in English. Set only when <see cref="Summary"/> does not say
    /// it: the summary of a script is its code.
    /// </summary>
    [DataMember(Name = "reason", EmitDefaultValue = false)] public string? Reason { get; set; }

    /// <summary>
    /// The summary in the interface language. It is not saved: <c>activity.log</c> and AI clients get the English
    /// <see cref="Summary"/>. Set it only for a summary that is not one known message.
    /// </summary>
    public string DisplaySummary
    {
        get => _displaySummary ??
            // A saved tool puts its own name before the message.
            (ToolName is { Length: > 0 } && Summary.StartsWith(ToolName + ": ", StringComparison.Ordinal)
                ? ToolName + ": " + Loc.Message(Summary.Substring(ToolName.Length + 2))
                : Loc.Message(Summary));
        set => _displaySummary = value;
    }

    [DataMember(Name = "releaseUrl", EmitDefaultValue = false)] public string? ReleaseUrl { get; set; }
    [DataMember(Name = "changed")] public List<ActivityElementRef> Changed { get; set; } = [];
    [DataMember(Name = "created")] public List<ActivityElementRef> Created { get; set; } = [];
    [DataMember(Name = "deleted")] public List<ActivityElementRef> Deleted { get; set; } = [];

    /// <summary>True number of changed elements; <see cref="Changed"/> holds at most the first 5000.</summary>
    [DataMember(Name = "changedTotal")] public int ChangedTotal { get; set; }
    [DataMember(Name = "createdTotal")] public int CreatedTotal { get; set; }
    [DataMember(Name = "deletedTotal")] public int DeletedTotal { get; set; }

    /// <summary>
    /// Elements the action itself targeted (for example the ids a <c>move</c> job was asked to move),
    /// distinct from <see cref="ChangedCount"/>/<see cref="CreatedCount"/>/<see cref="DeletedCount"/>,
    /// which also include dependents Revit touches as a side effect. Drives the row title; null when the
    /// command has no well-defined target count (dry runs still populate it the same as a real run).
    /// </summary>
    [DataMember(Name = "actionCount", EmitDefaultValue = false)] public int? ActionCount { get; set; }

    public int ChangedCount => Math.Max(ChangedTotal, Changed.Count);
    public int CreatedCount => Math.Max(CreatedTotal, Created.Count);
    public int DeletedCount => Math.Max(DeletedTotal, Deleted.Count);

    [DataMember(Name = "undoEntryName", EmitDefaultValue = false)] public string? UndoEntryName { get; set; }
    [DataMember(Name = "dryRun")] public bool DryRun { get; set; }
    [DataMember(Name = "undone")] public bool Undone { get; set; }

    /// <summary>
    /// The job returned a result, but a part of it failed, was cancelled or had nothing to change. It is not saved:
    /// <c>activity.log</c> keeps the state, the summary and the reason.
    /// </summary>
    public bool Incomplete { get; set; }

    /// <summary>What went wrong, in the interface language; empty for a job that did all of its work.</summary>
    public string Problem => State == "failed" || Incomplete
        ? Reason is null ? DisplaySummary : Loc.Message(Reason)
        : string.Empty;

    /// <summary><see cref="Problem"/> with the summary below it when they differ.</summary>
    public string ProblemDetails => Problem.Length == 0 || Reason is null ? Problem : Problem + "\n\n" + DisplaySummary;
}
