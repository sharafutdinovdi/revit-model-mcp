using System.Text;
using RevitModelMcp.Core.Control;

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
        if (items.Count is 0 or > MaxCases) throw new ArgumentException($"tests must contain 1 to {MaxCases} cases.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> fields ||
                !fields.TryGetValue("name", out var value) || value is not string name || string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Every test case must be a JSON object with a name.");
            if (!names.Add(name)) throw new ArgumentException("Test case names must be distinct.");
            ValidateText(fields);
        }
    }

    internal static string ReviewText(ToolDefinition tool, ToolDefinition? previous)
    {
        var count = Count(tool.Tests);
        if (count == 0) return previous?.Tests is null ? "" : " Removes the stored test cases.";
        var change = previous?.Tests == tool.Tests ? "unchanged" : previous?.Tests is null ? "new" : "changed";
        return $" Test cases: {count} ({change}).";
    }

    private static List<object?> Parse(string cases)
    {
        if (Encoding.UTF8.GetByteCount(cases) > MaxBytes) throw new ArgumentException("tests exceed 64 KB.");
        try
        {
            if (PackCanonicalJson.Parse(cases, MaxJsonDepth) is List<object?> items) return items;
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"tests must be a JSON array. {exception.Message}", exception);
        }
        throw new ArgumentException("tests must be a JSON array.");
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
