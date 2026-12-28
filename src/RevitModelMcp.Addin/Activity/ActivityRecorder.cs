using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Activity;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Activity;

/// <summary>Builds one <see cref="ActivityEntry"/> per finished action job and files it in <see cref="ActivityLog"/>.</summary>
internal static class ActivityRecorder
{
    public static void RecordSystemNotice(NoticeText notice, bool failed = false, bool alreadyLogged = false) =>
        RecordSystemNotice(notice.English, failed: failed, shown: notice.Shown, alreadyLogged: alreadyLogged);

    /// <param name="message">The English text for the log. The pane shows its translation.</param>
    /// <param name="releaseUrl">The page of the release notes.</param>
    /// <param name="failed">True for a notice about a failure.</param>
    /// <param name="shown">The text for the pane when the message is not one known text.</param>
    /// <param name="alreadyLogged">True when the add-in log has the same text already.</param>
    public static void RecordSystemNotice(string message, string? releaseUrl = null, bool failed = false, string? shown = null,
        bool alreadyLogged = false)
    {
        if (!alreadyLogged)
        {
            if (failed) PluginLog.Warn("Notice: " + message);
            else PluginLog.Info("Notice: " + message);
        }
        ActivityLog.Record(new ActivityEntry
        {
            DisplaySummary = shown ?? Loc.Message(message),
            Time = DateTimeOffset.Now,
            ClientName = "System",
            Command = "system-notice",
            Summary = message,
            ReleaseUrl = releaseUrl,
            State = failed ? "failed" : "done"
        });
    }

    public static void RecordAction(ControlJobParseResult job, Document? document, ActionResultData? data,
        CommandResponse<ActionResultData> response, ChangeCapture? changes)
    {
        var dryRun = data?.DryRun ?? false;
        var entry = new ActivityEntry
        {
            Time = DateTimeOffset.Now,
            ClientName = job.ClientName,
            Command = job.Command,
            ToolName = job.Command == "run-tool" ? job.Action?.Name : null,
            Document = document?.Title ?? data?.Title ?? string.Empty,
            Summary = job.Command == "execute-code" && job.Action?.Code is string code
                ? CodeActivitySummary(code, document?.PathName)
                : data?.Summary ?? response.Message ?? response.Error ?? string.Empty,
            DryRun = dryRun,
            UndoEntryName = data?.UndoName,
            ActionCount = data?.Count,
            Incomplete = ActivityOutcome.IsIncomplete(data),
            State = ResolveState(response.Success || response.Partial, dryRun)
        };
        SetReason(entry, ActivityOutcome.Reason(data, Failure(response)), document);
        Record(entry, document, data?.UndoName, data?.RolledBack == true, changes,
            dryRun && document is not null && data is not null
                ? () => FillDryRun(entry, document, data) : null, response.Success, response.Partial);
    }

    private static string? Failure<T>(CommandResponse<T> response) =>
        response.Success || response.Partial ? null : response.Error ?? response.Message;

    private static void SetReason(ActivityEntry entry, string? reason, Document? document)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason == entry.Summary) return;
        entry.Reason = RedactPaths(reason!, document?.PathName);
    }

    private static string CodeActivitySummary(string code, string? documentPath)
    {
        var firstLine = RedactPaths(CodeSource.FirstLine(code), documentPath);
        if (firstLine.Length > 160) firstLine = firstLine.Substring(0, 160);
        return $"{firstLine} [{CodeSource.CodeHash(code).Substring(0, 12)}]";
    }

    private static string RedactPaths(string text, string? documentPath)
    {
        if (Environment.GetEnvironmentVariable("REVIT_MCP_REDACT_PATHS") != "1") return text;
        if (!string.IsNullOrEmpty(documentPath))
            text = text.Replace(documentPath!, "[redacted model path]")
                .Replace(documentPath!.Replace("\\", "\\\\"), "[redacted model path]");
        return Regex.Replace(text, @"(?:[A-Za-z]:\\|\\\\)[^""']+", "[redacted path]");
    }

    public static void RecordFamilyEdit(ControlJobParseResult job, Document? document, FamilyEditData? data,
        CommandResponse<FamilyEditData> response, ChangeCapture? changes)
    {
        var dryRun = data?.DryRun ?? false;
        var entry = new ActivityEntry
        {
            Time = DateTimeOffset.Now,
            ClientName = job.ClientName,
            Command = job.Command,
            Document = document?.Title ?? string.Empty,
            Summary = data?.Summary ?? response.Message ?? response.Error ?? string.Empty,
            DryRun = dryRun,
            UndoEntryName = data?.UndoName,
            ActionCount = data?.Families.Count(family => family.Status != "skipped"),
            Incomplete = data?.FailedFamily is not null,
            State = ResolveState(response.Success || response.Partial, dryRun)
        };
        SetReason(entry, Failure(response) ?? data?.Families.FirstOrDefault(family => family.Name == data.FailedFamily)?.Reason, document);
        Record(entry, document, data?.UndoName, data?.RolledBack == true, changes,
            dryRun && document is not null && data is not null
                ? () => FillFamilyDryRun(entry, document, data) : null, response.Success, response.Partial);
    }

    private static void Record(ActivityEntry entry, Document? document, string? undoName, bool rolledBack,
        ChangeCapture? changes, Action? fillDryRun = null, bool success = true, bool partial = false)
    {
        if (JobDialogScope.Current?.DismissalWarning is string warning)
        {
            entry.DisplaySummary += " " + Loc.T("Dismissed Revit's save reminder without saving.");
            entry.Summary = $"{entry.Summary} {warning}.";
        }
        if (fillDryRun is not null) fillDryRun();
        else changes?.Fill(entry);
        ActivityLog.Record(entry);
        if (document is not null && undoName is { Length: > 0 })
            UndoTracker.RecordOwnCommit(document.Title, undoName);
        else if (changes is not null && UndoRestorePolicy.ShouldRestore(success, partial, rolledBack, undoName, false,
            NoChangeGuardPolicy.RestoresUndoStateWithoutEntry(entry.Command)))
            // A rolled-back or failed job leaves the undo stack where it was before the job.
            UndoTracker.Restore(changes.UndoStateAtStart);
    }

    private static void FillDryRun(ActivityEntry entry, Document document, ActionResultData data)
    {
        var changed = new Dictionary<long, ActivityElementRef>();
        var created = new Dictionary<long, ActivityElementRef>();
        var deleted = new Dictionary<long, ActivityElementRef>();

        void Add(long id, bool isCreated = false, string? category = null, string? name = null, bool isDeleted = false)
        {
            var element = document.GetElement(ActionCommandExecutor.CreateId(id));
            var reference = new ActivityElementRef
            {
                Id = id,
                Category = element?.Category?.Name ?? category,
                Name = element?.Name ?? name
            };
            if (isDeleted)
            {
                changed.Remove(id);
                deleted[id] = reference;
            }
            // The rollback removed the elements that the dry run created, so a missing element is a created one.
            else if (isCreated || element is null) created[id] = reference;
            else if (!deleted.ContainsKey(id)) changed[id] = reference;
        }

        void AddResult(string command, ActionResultData result)
        {
            if (result.Steps is not null)
            {
                foreach (var step in result.Steps)
                    if (step.Data is not null)
                        AddResult(step.Command, step.Data);
                return;
            }
            foreach (var id in result.Verification?.Changed ?? []) Add(id, isDeleted: command is "delete" or "remove-links");
            if (result.Id is long createdId) Add(createdId, isCreated: true, category: result.Category);
            if (result.Items is not null)
                foreach (var item in result.Items.Where(item => item.HostId.HasValue && item.Status is ("moved" or "created")))
                {
                    Add(item.HostId!.Value, item.Status == "created", item.Kind, item.Name);
                    if (item.PlanViewId is long planId) Add(planId, isCreated: true, category: "View");
                }
            if (result.Visibility is { Changes.Count: > 0 } visibility)
                Add(visibility.ViewId, visibility.Changes.Any(change => change.Setting == "duplicatedFrom"),
                    "View", visibility.ViewName);
            foreach (var link in result.LinkRemoval?.Removed ?? []) Add(link.Id, category: link.Kind, name: link.Name, isDeleted: true);
        }

        AddResult(entry.Command, data);
        entry.ChangedTotal = changed.Count;
        entry.CreatedTotal = created.Count;
        entry.DeletedTotal = deleted.Count;
        entry.Changed = changed.Values.Take(ChangeCapture.MaxRefs).ToList();
        entry.Created = created.Values.Take(ChangeCapture.MaxRefs).ToList();
        entry.Deleted = deleted.Values.Take(ChangeCapture.MaxRefs).ToList();
    }

    private static void FillFamilyDryRun(ActivityEntry entry, Document document, FamilyEditData data)
    {
        if (document.IsFamilyDocument) return;
        var names = data.Families.Where(family => family.Status == "changed")
            .Select(family => family.Name).ToHashSet(StringComparer.Ordinal);
        using var families = new FilteredElementCollector(document).OfClass(typeof(Family));
        var references = families.Cast<Family>().Where(family => names.Contains(family.Name))
            .Select(family => new ActivityElementRef
            {
                Id = RevitModelMcp.Capture.RevitValueReader.GetId(family.Id),
                Category = family.FamilyCategory?.Name,
                Name = family.Name
            }).ToList();
        entry.ChangedTotal = references.Count;
        entry.Changed = references.Take(ChangeCapture.MaxRefs).ToList();
    }

    private static string ResolveState(bool successOrPartial, bool dryRun)
    {
        if (!successOrPartial) return "failed";
        return dryRun ? "dry_run" : "done";
    }
}
