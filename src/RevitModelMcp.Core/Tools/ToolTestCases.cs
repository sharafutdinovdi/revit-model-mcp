using System.Text;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tools;

/// <summary>
/// Test cases stored with a saved tool as JSON text. The add-in stores, signs and shares them.
/// The MCP server owns the meaning of each case.
/// </summary>
internal static class ToolTestCases
{
    internal const int MaxCases = 50;
    internal const int MaxBytes = 65536;
    private const int MaxJsonDepth = 16;

    /// <summary>Returns the cases for a new revision: omitted cases keep the stored ones, an empty array removes them.</summary>
    internal static string? Merge(string? requested, string? stored)
    {
        if (requested is null) return stored;
        return Parse(requested).Count == 0 ? null : requested;
    }

    internal static int Count(string? cases) => cases is null ? 0 : Parse(cases).Count;

    internal static void Validate(string? cases)
    {
        if (cases is null) return;
        var items = Parse(cases);
        if (items.Count is 0 or > MaxCases) throw new ArgumentException(Loc.Source("tests must contain 1 to {0} cases.", MaxCases));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> fields ||
                !fields.TryGetValue("name", out var value) || value is not string name || string.IsNullOrWhiteSpace(name))
                throw new ArgumentException(Loc.Source("Every test case must be a JSON object with a name."));
            if (!names.Add(name)) throw new ArgumentException(Loc.Source("Test case names must be distinct."));
            ValidateText(fields);
        }
    }

    internal static string ReviewText(ToolDefinition tool, ToolDefinition? previous)
    {
        var count = Count(tool.Tests);
        if (count == 0) return previous?.Tests is null ? "" : " " + Loc.Source("Removes the stored test cases.");
        return " " + (previous?.Tests == tool.Tests ? Loc.Source("Test cases: {0} (unchanged).", count) : previous?.Tests is null
            ? Loc.Source("Test cases: {0} (new).", count) : Loc.Source("Test cases: {0} (changed).", count));
    }

    private static List<object?> Parse(string cases)
    {
        if (Encoding.UTF8.GetByteCount(cases) > MaxBytes) throw new ArgumentException(Loc.Source("tests exceed 64 KB."));
        try
        {
            if (PackCanonicalJson.Parse(cases, MaxJsonDepth) is List<object?> items) return items;
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException(Loc.Source("tests must be a JSON array. {0}", exception.Message), exception);
        }
        throw new ArgumentException(Loc.Source("tests must be a JSON array."));
    }

    private static void ValidateText(object? value)
    {
        switch (value)
        {
            case string text:
                PackCanonicalJson.ValidateDisplayText(text);
                break;
            case Dictionary<string, object?> fields:
                foreach (var field in fields)
                {
                    PackCanonicalJson.ValidateDisplayText(field.Key);
                    ValidateText(field.Value);
                }
                break;
            case List<object?> items:
                foreach (var item in items) ValidateText(item);
                break;
        }
    }
}
