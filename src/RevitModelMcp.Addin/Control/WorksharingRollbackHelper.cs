using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Control;

internal static class WorksharingRollbackHelper
{
    internal const string WarningDataKey = "worksharingRollbackWarning";

    /// <summary>
    /// Runs an action and, if a transaction or group rolled back in this document, releases or reports elements
    /// Revit borrowed from central. Rollbacks are observed through <c>DocumentChanged</c>, so pre-transaction
    /// refusals, read-only scripts and previews that never ran a transaction are left alone.
    /// </summary>
    internal static ActionResultData Run(Document? document, Func<ActionResultData> execute)
    {
        if (document is null) return execute();
        var application = document.Application;
        var priorChanges = new List<KeyValuePair<Document, bool>>();
        foreach (Document open in application.Documents)
            if (open.IsValidObject && open.IsWorkshared && !open.IsLinked) priorChanges.Add(new KeyValuePair<Document, bool>(open, open.IsModified));
        if (!priorChanges.Exists(pair => pair.Key.Equals(document)))
            priorChanges.Add(new KeyValuePair<Document, bool>(document, document.IsModified));
        var rolledBack = new List<Document>();
        void OnChanged(object? sender, DocumentChangedEventArgs arguments)
        {
            if (arguments.Operation is not (UndoOperation.TransactionRolledBack or UndoOperation.TransactionGroupRolledBack)) return;
            var changed = arguments.GetDocument();
            // Documents opened during execution are not in priorChanges; Finish treats their prior state as unknown.
            if (changed.IsValidObject && changed.IsWorkshared && !changed.IsLinked && !rolledBack.Contains(changed)) rolledBack.Add(changed);
        }
        string? Finish(bool committed)
        {
            var warnings = new List<string?>();
            foreach (var rolled in rolledBack)
            {
                if (!rolled.IsValidObject) continue;
                var known = priorChanges.FindIndex(pair => pair.Key.Equals(rolled));
                var prior = known < 0 || priorChanges[known].Value;
                warnings.Add(TryRelinquishAfterRollback(rolled, prior, committed));
            }
            return WorksharingRollbackGuard.CombineWarnings(warnings);
        }
        ActionResultData data;
        application.DocumentChanged += OnChanged;
        try { data = execute(); }
        catch (Exception exception)
        {
            application.DocumentChanged -= OnChanged;
            // Transactions and groups are disposed by now; the original failure still wins.
            if (Finish(false) is string failureWarning)
                exception.Data[WarningDataKey] = failureWarning;
            throw;
        }
        application.DocumentChanged -= OnChanged;
        var warning = Finish(data.Committed == true);
        // The preview only knows the model is workshared; report what the rollback really left behind.
        if (data.DeleteImpact is not null) data.DeleteImpact.WorksharedRollbackWarning = warning;
        if (warning is not null) data.Warning = data.Warning is null ? warning : data.Warning + " " + warning;
        return data;
    }

    /// <summary>Call only after every Transaction and TransactionGroup is rolled back and disposed.</summary>
    internal static string? TryRelinquishAfterRollback(Document doc, bool hadPriorLocalChanges, bool committed)
    {
        switch (WorksharingRollbackGuard.DecideAfterRollback(doc.IsWorkshared, doc.IsDetached, hadPriorLocalChanges, committed))
        {
            case WorksharingRollbackAction.WarnBorrowed:
                return WorksharingRollbackGuard.BorrowedElementsWarning(hadPriorLocalChanges: true);
            case WorksharingRollbackAction.RelinquishCheckedOut:
                try
                {
                    var transact = new TransactWithCentralOptions();
                    transact.SetLockCallback(new DocumentActions.NoWaitForCentralLock());
                    WorksharingUtils.RelinquishOwnership(doc, new RelinquishOptions(false) { CheckedOutElements = true }, transact);
                    return null;
                }
                catch (Exception exception)
                {
                    return WorksharingRollbackGuard.BorrowedElementsWarning(false, exception.GetType().Name);
                }
            default:
                return null;
        }
    }
}
