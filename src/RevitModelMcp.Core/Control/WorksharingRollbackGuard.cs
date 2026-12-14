namespace RevitModelMcp.Core.Control;

public enum WorksharingRollbackAction
{
    None,
    RelinquishCheckedOut,
    WarnBorrowed
}

/// <summary>
/// Policy for elements that Revit borrows from central while a transaction runs and keeps after it rolls back.
/// Detached models have no central link, so nothing can stay borrowed there.
/// </summary>
public static class WorksharingRollbackGuard
{
    public static WorksharingRollbackAction Decide(bool isWorkshared, bool isDetached, bool hadPriorLocalChanges)
    {
        if (!isWorkshared || isDetached) return WorksharingRollbackAction.None;
        return hadPriorLocalChanges ? WorksharingRollbackAction.WarnBorrowed : WorksharingRollbackAction.RelinquishCheckedOut;
    }

    /// <summary>Committed edits in the same call count as local changes, so they are never relinquished.</summary>
    public static WorksharingRollbackAction DecideAfterRollback(bool isWorkshared, bool isDetached, bool hadPriorLocalChanges, bool committed)
        => Decide(isWorkshared, isDetached, hadPriorLocalChanges || committed);

    /// <summary>Joins distinct non-empty warnings; a single warning is returned unchanged.</summary>
    public static string? CombineWarnings(IEnumerable<string?> warnings)
    {
        var distinct = new List<string>();
        foreach (var warning in warnings)
            if (!string.IsNullOrEmpty(warning) && !distinct.Contains(warning!)) distinct.Add(warning!);
        return distinct.Count == 0 ? null : string.Join(" ", distinct);
    }

    public static string BorrowedElementsWarning(bool hadPriorLocalChanges, string? relinquishError = null)
    {
        if (hadPriorLocalChanges)
            return "Rolled back on a workshared model with prior local changes; elements touched during this call may remain borrowed until you relinquish or synchronize with central.";
        if (relinquishError is not null)
            return "Rolled back on a workshared model, but automatic relinquish failed; elements touched during this call may remain borrowed until you relinquish or synchronize with central.";
        return string.Empty;
    }
}
