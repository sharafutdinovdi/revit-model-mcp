using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Activity;

/// <summary>Reads from an action result whether the job did all of its work and, if not, the short reason.</summary>
public static class ActivityOutcome
{
    /// <summary>True when the job returned a result, but a part of it failed, was cancelled or had nothing to change.</summary>
    public static bool IsIncomplete(ActionResultData? data) =>
        data is { Cancelled: true } or { Failed: int and > 0 } or { Failed: System.Collections.ICollection { Count: > 0 } } ||
        MissingParameterCount(data) > 0;

    /// <summary>The reason in English, or null when the summary of the job says everything.</summary>
    /// <param name="data">The result of the job, if it has one.</param>
    /// <param name="failure">The error of a failed job; null for other jobs.</param>
    public static string? Reason(ActionResultData? data, string? failure)
    {
        if (failure is not null)
        {
            if (data?.ExceptionType is string type) return WithoutType(failure, type);
            return data?.Diagnostics?.FirstOrDefault() is { } first
                ? Loc.Source("Line {0}: {1}: {2}", first.Line, first.Id, first.Message)
                : failure;
        }
        var missing = MissingParameterCount(data);
        if (missing > 0)
            return Loc.SourceN("Parameter not found on {0} element.", "Parameter not found on {0} elements.", missing);
        return (data?.Failed as IEnumerable<PlacementFailure>)?.FirstOrDefault()?.Reason;
    }

    /// <summary>Elements without the parameter, when an update changed no element at all.</summary>
    private static int MissingParameterCount(ActionResultData? data) =>
        data is { Count: 0, MatchedCount: > 0, Skipped: SkippedByReason skipped } ? skipped.Missing.Count : 0;

    /// <summary>A script error starts with the name of its exception type.</summary>
    private static string WithoutType(string error, string fullTypeName)
    {
        var prefix = fullTypeName.Substring(fullTypeName.LastIndexOfAny(['.', '+']) + 1) + ": ";
        return error.Length > prefix.Length && error.StartsWith(prefix, StringComparison.Ordinal) ? error.Substring(prefix.Length) : error;
    }
}
