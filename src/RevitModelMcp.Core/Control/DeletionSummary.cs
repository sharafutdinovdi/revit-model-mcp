using System.Runtime.Serialization;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

[DataContract]
public sealed class DeleteCategoryImpact
{
    [DataMember(Name = "category", EmitDefaultValue = false)] public string Category { get; set; } = string.Empty;
    [DataMember(Name = "count")] public int Count { get; set; }
    [DataMember(Name = "requestedCount")] public int RequestedCount { get; set; }
    [DataMember(Name = "cascadedCount")] public int CascadedCount { get; set; }
    [DataMember(Name = "sampleIds", EmitDefaultValue = false)] public List<long> SampleIds { get; set; } = [];
    [DataMember(Name = "truncated")] public bool Truncated { get; set; }
}

[DataContract]
[KnownType(typeof(List<DeleteCategoryImpact>))]
public sealed class DeleteImpactPreview
{
    [DataMember(Name = "requestedCount")] public int RequestedCount { get; set; }
    [DataMember(Name = "totalDeletedCount")] public int TotalDeletedCount { get; set; }
    [DataMember(Name = "cascadedCount")] public int CascadedCount { get; set; }
    [DataMember(Name = "categories", EmitDefaultValue = false)] public List<DeleteCategoryImpact> Categories { get; set; } = [];
    [DataMember(Name = "sampleCascadedIds", EmitDefaultValue = false)] public List<long> SampleCascadedIds { get; set; } = [];
    [DataMember(Name = "truncated")] public bool Truncated { get; set; }
    [DataMember(Name = "omittedCategoryCount")] public int OmittedCategoryCount { get; set; }
    [DataMember(Name = "worksharedRollbackWarning", EmitDefaultValue = false)] public string? WorksharedRollbackWarning { get; set; }

    /// <summary>Every category before the payload cap; not serialized.</summary>
    internal IReadOnlyList<DeleteCategoryImpact> AllCategories { get; set; } = [];
}

/// <summary>Reports deletions honestly: Revit removes more elements at commit than Delete returns.</summary>
public static class DeletionSummary
{
    /// <summary>Neutral caveat written before the outcome of the rollback is known.</summary>
    public const string WorksharedRollbackWarningText =
        "This is a workshared model; if the rolled-back trial delete leaves elements borrowed, the response warning says so.";

    private const string Uncategorized = "Uncategorized";

    public static DeleteImpactPreview BuildImpactPreview(IEnumerable<long> requestedIds, IEnumerable<long> deletedIds,
        IReadOnlyDictionary<long, string> categoriesById, bool isWorkshared = false,
        int maxCategories = 20, int maxSampleIds = 20, int maxSampleIdsPerCategory = 5)
    {
        var requested = requestedIds.Distinct().OrderBy(id => id).ToList();
        var requestedSet = new HashSet<long>(requested);
        var deleted = deletedIds.Distinct().OrderBy(id => id).ToList();
        var cascaded = deleted.Where(id => !requestedSet.Contains(id)).ToList();

        var all = deleted
            .GroupBy(id => categoriesById.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name) ? name : Uncategorized)
            .Select(group =>
            {
                var ids = group.ToList();
                var requestedInGroup = ids.Count(requestedSet.Contains);
                return new DeleteCategoryImpact
                {
                    Category = group.Key,
                    Count = ids.Count,
                    RequestedCount = requestedInGroup,
                    CascadedCount = ids.Count - requestedInGroup,
                    SampleIds = ids.Take(maxSampleIdsPerCategory).ToList(),
                    Truncated = ids.Count > maxSampleIdsPerCategory
                };
            })
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Category, StringComparer.Ordinal)
            .ToList();

        var categories = all.Take(maxCategories).ToList();
        var omitted = all.Count - categories.Count;
        return new DeleteImpactPreview
        {
            RequestedCount = requested.Count,
            TotalDeletedCount = deleted.Count,
            CascadedCount = cascaded.Count,
            Categories = categories,
            AllCategories = all,
            SampleCascadedIds = cascaded.Take(maxSampleIds).ToList(),
            OmittedCategoryCount = omitted,
            Truncated = omitted > 0 || cascaded.Count > maxSampleIds || categories.Any(c => c.Truncated),
            WorksharedRollbackWarning = isWorkshared ? WorksharedRollbackWarningText : null
        };
    }

    public static string PreviewText(DeleteImpactPreview impact, string documentTitle)
    {
        var text = $"Delete at least {impact.TotalDeletedCount} elements ({impact.RequestedCount} requested, {impact.CascadedCount} cascaded) from {documentTitle}.";
        if (impact.CascadedCount > 0)
        {
            var cascaded = impact.AllCategories.Where(c => c.CascadedCount > 0).OrderByDescending(c => c.CascadedCount).ToList();
            if (cascaded.Count > 0)
            {
                text += " Cascaded by category: " + string.Join(", ", cascaded.Take(5).Select(c => $"{c.Category} ({c.CascadedCount})"));
                text += cascaded.Count > 5 ? $" (+{cascaded.Count - 5} more categories)." : ".";
            }
        }
        if (!string.IsNullOrEmpty(impact.WorksharedRollbackWarning)) text += " " + impact.WorksharedRollbackWarning;
        return text + " Revit may remove more at commit (groups, dimensions, constraints). One undo entry restores them.";
    }

    /// <summary>IDs present before the deletion, absent after the commit and not already reported, in ascending order.</summary>
    public static List<long> ExtraRemoved(IEnumerable<long> before, IEnumerable<long> after, IEnumerable<long> reported)
    {
        var remaining = new HashSet<long>(after);
        var known = new HashSet<long>(reported);
        return before.Where(id => !remaining.Contains(id) && !known.Contains(id)).Distinct().OrderBy(id => id).ToList();
    }

    public static string PreviewText(int deletedCount, int requested, int dependents, string documentTitle) =>
        $"Delete at least {deletedCount} elements ({requested} requested, {dependents} dependents) from {documentTitle}. Revit may remove more at commit (groups, dimensions, constraints). One undo entry restores them.";

    public static string ExtraWarning(int extra) => Loc.SourceN(
        "Revit also removed {0} element at commit (for example empty groups or dimensions).",
        "Revit also removed {0} elements at commit (for example empty groups or dimensions).", extra);
}
