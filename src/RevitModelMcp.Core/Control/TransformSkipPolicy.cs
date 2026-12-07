namespace RevitModelMcp.Core.Control;

public enum TransformSkipReason { Pinned, InGroup, Hosted, Constrained }

/// <summary>
/// Decides which elements a move, rotate or in-place mirror cannot change and how the skips are reported.
/// </summary>
public static class TransformSkipPolicy
{
    public const double PoseTolerance = 0.001;

    public static bool Supports(string command, bool copy) => command is "move" or "rotate" || command == "mirror" && !copy;

    public static TransformSkipReason? ClassifyBefore(bool pinned, bool inGroup) =>
        pinned ? TransformSkipReason.Pinned : inGroup ? TransformSkipReason.InGroup : null;

    public static TransformSkipReason ClassifyUnchanged(bool hosted) =>
        hosted ? TransformSkipReason.Hosted : TransformSkipReason.Constrained;

    public static bool SamePose(IReadOnlyList<double>? before, IReadOnlyList<double>? after)
    {
        if (before is null || after is null) return before is null && after is null;
        if (before.Count != after.Count) return false;
        for (var index = 0; index < before.Count; index++)
            if (Math.Abs(before[index] - after[index]) > PoseTolerance) return false;
        return true;
    }

    public static void Add(SkippedByReason skipped, TransformSkipReason reason, long id)
    {
        switch (reason)
        {
            case TransformSkipReason.Pinned: (skipped.Pinned ??= []).Add(id); break;
            case TransformSkipReason.InGroup: skipped.InGroup.Add(id); break;
            case TransformSkipReason.Hosted: (skipped.Hosted ??= []).Add(id); break;
            default: (skipped.Constrained ??= []).Add(id); break;
        }
    }

    public static int Total(SkippedByReason skipped) =>
        skipped.InGroup.Count + (skipped.Pinned?.Count ?? 0) + (skipped.Hosted?.Count ?? 0) + (skipped.Constrained?.Count ?? 0);

    public static int ChangedCount(int requested, SkippedByReason skipped) => requested - Total(skipped);

    public static string Warning(SkippedByReason skipped)
    {
        var parts = new List<string>();
        if (skipped.InGroup.Count > 0) parts.Add(GroupSkipPolicy.SkipWarning(skipped.InGroup.Count));
        if (skipped.Pinned is { Count: > 0 })
            parts.Add($"{Plural(skipped.Pinned.Count)} skipped because {(skipped.Pinned.Count == 1 ? "it is" : "they are")} pinned; unpin in Revit to change {(skipped.Pinned.Count == 1 ? "it" : "them")}.");
        if (skipped.Hosted is { Count: > 0 })
            parts.Add($"{Plural(skipped.Hosted.Count)} skipped because Revit kept {(skipped.Hosted.Count == 1 ? "it" : "them")} on the host and {(skipped.Hosted.Count == 1 ? "it" : "they")} did not change.");
        if (skipped.Constrained is { Count: > 0 })
            parts.Add($"{Plural(skipped.Constrained.Count)} skipped because a constraint, such as a curtain wall grid, kept {(skipped.Constrained.Count == 1 ? "it" : "them")} in place.");
        if (parts.Count > 0) parts.Add(DescribeIds(skipped));
        return string.Join(" ", parts);
    }

    public static string NoneChangedMessage(string command, int requested, SkippedByReason skipped)
    {
        var verb = command switch { "move" => "moved", "rotate" => "rotated", _ => "mirrored" };
        var reasons = new List<string>();
        if (skipped.Pinned is { Count: > 0 }) reasons.Add($"{skipped.Pinned.Count} pinned");
        if (skipped.InGroup.Count > 0) reasons.Add($"{skipped.InGroup.Count} in groups");
        if (skipped.Hosted is { Count: > 0 }) reasons.Add($"{skipped.Hosted.Count} hosted and unchanged");
        if (skipped.Constrained is { Count: > 0 }) reasons.Add($"{skipped.Constrained.Count} constrained and unchanged");
        return $"None of the {requested} requested elements could be {verb} ({string.Join(", ", reasons)}). Nothing was changed. {DescribeIds(skipped)}";
    }

    private static string DescribeIds(SkippedByReason skipped)
    {
        var reasons = new List<string>();
        if (skipped.Pinned is { Count: > 0 }) reasons.Add($"pinned: {string.Join(", ", skipped.Pinned)}");
        if (skipped.InGroup.Count > 0) reasons.Add($"in groups: {string.Join(", ", skipped.InGroup)}");
        if (skipped.Hosted is { Count: > 0 }) reasons.Add($"hosted and unchanged: {string.Join(", ", skipped.Hosted)}");
        if (skipped.Constrained is { Count: > 0 }) reasons.Add($"constrained or rolled back: {string.Join(", ", skipped.Constrained)}");
        return $"Skipped element ids ({string.Join("; ", reasons)}).";
    }

    private static string Plural(int count) => count == 1 ? "1 element was" : $"{count} elements were";
}

/// <summary>
/// Collects what a graphic override changed per view so the result never reports success with an empty count.
/// Elements outside a view's visible set are skipped; an override that touched no view is an error.
/// </summary>
public sealed class OverrideGraphicsReport
{
    private readonly Dictionary<string, int> perView = new(StringComparer.Ordinal);
    private readonly List<string> touched = [];
    private readonly HashSet<long> notVisible = [];
    private readonly HashSet<long> touchedIds = [];

    public IReadOnlyList<string> ViewsTouched => touched;

    public IReadOnlyDictionary<string, int> ElementsPerView => perView;

    public int Count => perView.Values.Sum();

    /// <summary>Records a view that received overrides. A repeated view name gets its id appended so no entry is lost.</summary>
    public void AddView(string viewName, long viewId, int elements)
    {
        var key = perView.ContainsKey(viewName) ? $"{viewName} ({viewId})" : viewName;
        touched.Add(key);
        perView[key] = elements;
    }

    /// <summary>Records requested elements that were not visible in a view and so were not overridden.</summary>
    public void AddNotVisible(IEnumerable<long> elementIds)
    {
        foreach (var id in elementIds) notVisible.Add(id);
    }

    /// <summary>The error text when nothing was overridden, or null when at least one view was touched.</summary>
    public string? EmptyMessage(int requested, bool reset) => Count > 0 ? null : reset
        ? $"None of the {requested} requested elements could be reset: no selected view was eligible."
        : $"None of the {requested} requested elements are visible in the selected views, so nothing was overridden.";

    /// <summary>A warning naming requested elements that were not visible in any touched view, or null.</summary>
    public string? Warning(IEnumerable<long> requested)
    {
        var missing = requested.Where(id => notVisible.Contains(id) && !touchedIds.Contains(id)).OrderBy(id => id).ToList();
        return missing.Count == 0 ? null
            : $"{(missing.Count == 1 ? "1 element was" : $"{missing.Count} elements were")} not visible in any selected view and not overridden (ids {string.Join(", ", missing)}).";
    }

    /// <summary>Records elements that received overrides in at least one view.</summary>
    public void AddOverridden(IEnumerable<long> elementIds)
    {
        foreach (var id in elementIds) touchedIds.Add(id);
    }
}
