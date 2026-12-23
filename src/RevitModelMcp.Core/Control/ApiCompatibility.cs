using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

/// <summary>
/// Compares the Revit API symbols of a compile-checked script with the version index.
/// Only the running year is compiled and nothing is run, so the other levels stay not_checked.
/// </summary>
public static class ApiCompatibility
{
    private const int MaxIssues = 50;
    private const string NotChecked = "not_checked";

    /// <param name="symbols">Resolved symbols as documentation IDs, each with its first line.</param>
    /// <param name="errors">Compile errors with the source text and the full receiver type the compiler reported.</param>
    public static CodeCompatibility Evaluate(IReadOnlyCollection<int> targetYears, int? runningYear, bool compiled,
        IReadOnlyCollection<(int Line, string Key)> symbols, IEnumerable<(int Line, string Id, string? Symbol, string? Receiver)> errors)
    {
        var years = targetYears.OrderBy(year => year).ToList();
        var compared = runningYear is int current ? years.Append(current).ToList() : years;
        var issues = new List<ApiCompatibilityIssue>();
        var found = new List<ApiAvailability>();
        var incomplete = false;
        foreach (var (line, key) in symbols)
        {
            if (ApiVersionIndex.Find(key) is not { } availability)
            {
                incomplete = true;
                issues.Add(new ApiCompatibilityIssue { Symbol = key, Line = line, Unknown = true });
                continue;
            }
            found.Add(availability);
            if (years.Any(year => availability.In(year) != ApiYearStatus.Supported) ||
                availability.SignatureChanges.Skip(1).Any(change => change.Year > compared.Min() && change.Year <= compared.Max()))
                issues.Add(Describe(availability, line, years, false));
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var error in errors)
        {
            var match = Match(error.Id, error.Symbol, error.Receiver, out var name);
            // A name the running year does have failed for another reason, such as a missing using directive.
            var explained = match is not null && !(runningYear is int running && ApiVersionIndex.Covers(running) &&
                match.In(running) != ApiYearStatus.Missing);
            if (!explained) incomplete = true;
            if (name is null || !seen.Add(name)) continue;
            if (match is null)
            {
                issues.Add(new ApiCompatibilityIssue { Symbol = name, Line = error.Line, Unresolved = true, Unknown = true });
                continue;
            }
            if (explained) found.Add(match);
            issues.Add(Describe(match, error.Line, years, true));
        }
        return new CodeCompatibility
        {
            Years = years.Select(year => new YearCompatibility
            {
                Year = year,
                Metadata = found.Any(item => item.In(year) == ApiYearStatus.Missing) ? "missing" : incomplete ? "unknown"
                    : found.Any(item => item.In(year) == ApiYearStatus.Obsolete) ? "obsolete" : "supported",
                Compilation = year != runningYear ? NotChecked : compiled ? "passed" : "failed",
                Runtime = NotChecked
            }).ToList(),
            CheckedSymbols = symbols.Count,
            Issues = issues.OrderBy(issue => issue.Line).Take(MaxIssues).ToList(),
            IssuesTruncated = issues.Count > MaxIssues
        };
    }

    /// <summary>Looks up an unresolved Revit name. The name is null when the error is not about the Revit API.</summary>
    private static ApiAvailability? Match(string id, string? symbol, string? receiver, out string? name)
    {
        name = null;
        if (CodeSource.LastIdentifier(symbol) is not { } identifier) return null;
        switch (id)
        {
            case "CS1061" or "CS0117" when receiver?.StartsWith("Autodesk.Revit.", StringComparison.Ordinal) == true:
                name = receiver + "." + identifier;
                return ApiVersionIndex.FindByName(receiver, identifier);
            case "CS0246" or "CS0103" or "CS0234":
                var type = ApiVersionIndex.FindByName(null, identifier);
                // Any other undeclared name is an ordinary compile error, already listed in errors.
                name = type?.Key;
                return type;
            default:
                return null;
        }
    }

    private static ApiCompatibilityIssue Describe(ApiAvailability item, int line, List<int> years, bool unresolved)
    {
        var missing = years.Where(year => item.In(year) == ApiYearStatus.Missing).ToList();
        var others = !unresolved && missing.Count > 0 && item.Key[0] == 'M' ? Overloads(item.Key) : null;
        return new ApiCompatibilityIssue
        {
            Symbol = item.Key,
            Line = line,
            Unresolved = unresolved,
            ExistsIn = OrNull(ApiVersionIndex.Years.Where(year => item.In(year) != ApiYearStatus.Missing)),
            MissingIn = OrNull(missing),
            ObsoleteIn = OrNull(years.Where(year => item.In(year) == ApiYearStatus.Obsolete)),
            OtherOverloadsIn = others is null ? null : OrNull(missing.Where(year => others.In(year) != ApiYearStatus.Missing)),
            SignatureChanges = item.SignatureChanges.Count > 0 ? item.SignatureChanges.ToList() : null,
            ReplacementHint = item.ReplacementHint
        };
    }

    private static ApiAvailability? Overloads(string key)
    {
        var end = key.IndexOf('(');
        var name = end < 0 ? key : key.Substring(0, end);
        var dot = name.LastIndexOf('.');
        return ApiVersionIndex.FindByName(name.Substring(2, dot - 2), name.Substring(dot + 1).Split('`')[0]);
    }

    private static List<int>? OrNull(IEnumerable<int> years) => years.ToList() is { Count: > 0 } list ? list : null;
}
