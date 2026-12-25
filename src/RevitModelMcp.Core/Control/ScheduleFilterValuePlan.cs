namespace RevitModelMcp.Core.Control;

/// <summary>How a schedule filter value text is turned into the typed value Revit expects.</summary>
public enum ScheduleFilterValueKind
{
    /// <summary>The text as given.</summary>
    Text,

    /// <summary>A decimal number in the client's units.</summary>
    Number,

    /// <summary>A whole number stored as an integer.</summary>
    Integer,

    /// <summary>The name of the element the field references (Level, Phase, ...), filtered by its ElementId.</summary>
    ElementName,

    /// <summary>A whole number used as a raw ElementId.</summary>
    ElementIdLiteral
}

/// <summary>Outcome of resolving a name to one element ID.</summary>
public sealed record ScheduleNameResolution(long? Id, string? Error);

/// <summary>
/// Chooses the value types to try for a schedule filter. Fields that store an ElementId (Level, Phase, ...) only
/// accept an ElementId filter value, so a name must be resolved to the element and filtered by its ID.
/// </summary>
public static class ScheduleFilterValuePlan
{
    /// <summary>
    /// Explains why a number such as <c>1,500</c> or <c>1,234.5</c> is not used: its separators are ambiguous.
    /// Returns null when the text is unambiguous or the field stores text or an element reference.
    /// </summary>
    public static string? AmbiguousNumberError(string? storageType, string text)
    {
        if (storageType is "String" or "ElementId") return null;
        return Parameters.ParameterValueCodec.SeparatorError(text.Trim(), "filter value");
    }

    /// <summary>
    /// Ordered value kinds to try for a field with the given parameter storage type (null when unknown).
    /// Empty when a numeric field gets an ambiguous number.
    /// </summary>
    public static IReadOnlyList<ScheduleFilterValueKind> Plan(string? storageType, string text)
    {
        var isAmbiguous = AmbiguousNumberError(storageType, text) is not null;
        if (isAmbiguous && storageType is not null) return [];
        var isNumber = !isAmbiguous && Parameters.ParameterValueCodec.TryParseDouble(text, out _, out _);
        var isWhole = Parameters.ParameterValueCodec.TryParseInt(text, out _, out _);
        var isElementId = Parameters.ParameterValueCodec.TryParseElementId(text, out _, out _);
        var kinds = new List<ScheduleFilterValueKind>();
        switch (storageType)
        {
            case "ElementId":
                kinds.Add(ScheduleFilterValueKind.ElementName);
                if (isElementId) kinds.Add(ScheduleFilterValueKind.ElementIdLiteral);
                return kinds;
            case "String":
                return [ScheduleFilterValueKind.Text];
        }
        kinds.Add(ScheduleFilterValueKind.Text);
        if (isNumber) kinds.Add(ScheduleFilterValueKind.Number);
        if (isNumber && isWhole) kinds.Add(ScheduleFilterValueKind.Integer);
        if (storageType is null) kinds.Add(ScheduleFilterValueKind.ElementName);
        // An element reference with no sampled element also has unknown storage, so its raw ID is the last resort.
        if (storageType is null && isElementId) kinds.Add(ScheduleFilterValueKind.ElementIdLiteral);
        return kinds;
    }

    /// <summary>Finds the one element whose name equals the text (case-insensitive, trimmed); reports none or several.</summary>
    public static ScheduleNameResolution ResolveName(IEnumerable<(long Id, string Name)> candidates, string text)
    {
        var wanted = text.Trim();
        var ids = candidates
            .Where(candidate => string.Equals(candidate.Name?.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
            .Select(candidate => candidate.Id)
            .Distinct()
            .ToList();
        return ids.Count switch
        {
            1 => new ScheduleNameResolution(ids[0], null),
            0 => new ScheduleNameResolution(null, $"no element named '{wanted}' is referenced by this field."),
            _ => new ScheduleNameResolution(null, $"{ids.Count} elements are named '{wanted}'; filter by element ID instead.")
        };
    }
}
