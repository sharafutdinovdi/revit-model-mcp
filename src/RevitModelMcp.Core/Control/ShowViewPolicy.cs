namespace RevitModelMcp.Core.Control;

public sealed record ShowViewCandidate(long Id, long? LevelId, bool IsFloorPlan, bool IsThreeDimensional,
    bool IsTemplate, bool IsPerspective, bool IsActive, bool IsOpen,
    bool ContainsElementBounds = true, bool IsCropActive = false, bool IsDefaultThreeDimensional = false,
    bool IsAreaPlan = false);

public static class ShowViewPolicy
{
    public static ShowViewCandidate? Choose(IEnumerable<ShowViewCandidate> candidates, IReadOnlyList<long> elementLevels,
        bool requiresAreaPlan = false) =>
        Rank(candidates, elementLevels, requiresAreaPlan).FirstOrDefault();

    public static string NoViewMessage(bool requiresAreaPlan) => requiresAreaPlan
        ? "No existing area plan can show all requested elements. Areas and area boundaries are visible only in area plans. Create or uncrop an area plan of the same area scheme and level in Revit, then retry."
        : "No existing floor plan or orthographic 3D view can show all requested elements. Create an uncropped 3D view with revit_create_view (kind='3d'), then retry.";

    /// <summary>
    ///     A cheap filter before the visibility check: an area plan shows only areas of its own scheme and level.
    ///     A negative ID is unknown and never excludes a plan.
    /// </summary>
    public static bool AreaPlanMatches(long planScheme, long planLevel, IEnumerable<(long Scheme, long Level)> areas)
    {
        static bool Matches(long plan, long area) => plan < 0 || area < 0 || plan == area;
        return areas.All(area => Matches(planScheme, area.Scheme) && Matches(planLevel, area.Level));
    }

    /// <summary>
    ///     Areas and area boundaries show only in area plans, so with <paramref name="requiresAreaPlan"/> no other view
    ///     qualifies. The level is not compared then: <see cref="AreaPlanMatches"/> and the visibility check cover it.
    /// </summary>
    public static IEnumerable<ShowViewCandidate> Rank(IEnumerable<ShowViewCandidate> candidates, IReadOnlyList<long> elementLevels,
        bool requiresAreaPlan = false)
    {
        var commonLevel = elementLevels.Count > 0 && elementLevels.All(level => level >= 0 && level == elementLevels[0])
            ? (long?)elementLevels[0] : null;
        return candidates
            .Where(view => !view.IsTemplate && !view.IsPerspective && view.ContainsElementBounds &&
                (requiresAreaPlan
                    ? view.IsAreaPlan
                    : view.IsThreeDimensional || view.IsFloorPlan && commonLevel.HasValue && view.LevelId == commonLevel))
            .OrderByDescending(view => !view.IsThreeDimensional)
            .ThenByDescending(view => view.IsThreeDimensional && view.IsDefaultThreeDimensional)
            .ThenBy(view => view.IsCropActive)
            .ThenByDescending(view => view.IsActive)
            .ThenByDescending(view => view.IsOpen)
            .ThenBy(view => view.Id);
    }
}
