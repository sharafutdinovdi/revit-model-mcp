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

    /// <param name="names">Resolved symbols as documentation IDs, and names the compiler could not bind, each with its line.</param>
    /// <param name="errors">Compile errors with the source text and the full receiver type the compiler reported.</param>
    public static CodeCompatibility Evaluate(IReadOnlyCollection<int> targetYears, int? runningYear, bool compiled,
        ((int Line, string Key)[] Symbols, (int Line, string Name, bool HasReceiver, string? Owner, string? OwnerName)[] Unbound) names,
        IEnumerable<(int Line, string Id, string? Symbol, string? Receiver)> errors)
    {
        var years = targetYears.OrderBy(year => year).ToList();
        var issues = new List<ApiCompatibilityIssue>();
        var found = new List<ApiAvailability>();
        var incomplete = false;
        var lookup = new ApiVersionIndex.NameLookup();
        foreach (var (line, key) in names.Symbols)
        {
            if (ApiVersionIndex.Find(key) is not { } availability)
            {
                incomplete = true;
                issues.Add(new ApiCompatibilityIssue { Symbol = key, Line = line, Unknown = true });
                continue;
            }
            found.Add(availability);
            if (years.Any(year => availability.In(year) != ApiYearStatus.Supported) ||
                years.Any(year => SignatureDiffers(availability, runningYear, year)))
                issues.Add(Describe(lookup, availability, line, years, false));
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var error in errors)
        {
            var match = Match(lookup, error.Id, error.Symbol, error.Receiver, out var name);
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
            issues.Add(Describe(lookup, match, error.Line, years, true));
        }
        foreach (var (line, name, hasReceiver, owner, ownerName) in names.Unbound)
        {
            if (owner is not null && !IsRevitType(owner)) continue;
            // A name on its own always has a diagnostic, unless an earlier error hides it.
            var ownerType = owner is not null ? "T:" + owner : ownerName is null ? null : lookup.Find(null, ownerName)?.Key;
            var type = ownerType?.StartsWith("T:", StringComparison.Ordinal) == true ? ApiVersionIndex.Find(ownerType) : null;
            var symbol = type is null ? name : type.Key.Substring(2) + "." + name;
            var match = type is not null ? lookup.Find(type.Key.Substring(2), name)
                : hasReceiver ? null : Match(lookup, "CS0103", name, null, out _);
            if (match is null)
            {
                incomplete = true;
                if (seen.Add(symbol)) issues.Add(new ApiCompatibilityIssue { Symbol = symbol, Line = line, Unresolved = true, Unknown = type is not null });
                continue;
            }
            if (!seen.Add(type is null ? match.Key : symbol)) continue;
            found.Add(match);
            // The entry of a missing type already says the same about its members.
            if (years.Any(year => match.In(year) != (ownerName is null ? ApiYearStatus.Supported : type!.In(year)) ||
                                  SignatureDiffers(match, runningYear, year)))
                issues.Add(Describe(lookup, match, line, years, true));
        }
        return new CodeCompatibility
        {
            Years = years.Select(year => new YearCompatibility
            {
                Year = year,
                Metadata = found.Any(item => item.In(year) == ApiYearStatus.Missing) ? "missing"
                    : incomplete || found.Any(item => SignatureDiffers(item, runningYear, year)) ? "unknown"
                    : found.Any(item => item.In(year) == ApiYearStatus.Obsolete) ? "obsolete" : "supported",
                Compilation = year != runningYear ? NotChecked : compiled ? "passed" : "failed",
                Runtime = NotChecked
            }).ToList(),
            CheckedSymbols = names.Symbols.Length,
            Issues = issues.OrderBy(issue => issue.Line).Take(MaxIssues).ToList(),
            IssuesTruncated = issues.Count > MaxIssues
        };
    }

    private static bool IsRevitType(string name) => name.StartsWith("Autodesk.Revit.", StringComparison.Ordinal);

    /// <summary>
    /// Tells whether the member had another return type or accessors in the year than in the running one, where the script was bound.
    /// Without a running signature to compare with, any change counts.
    /// </summary>
    private static bool SignatureDiffers(ApiAvailability item, int? runningYear, int year) => item.SignatureChanges.Count > 0 &&
        item.In(year) != ApiYearStatus.Missing &&
        (runningYear is not int running || !ApiVersionIndex.Covers(running) || item.In(running) == ApiYearStatus.Missing ||
         item.SignatureIn(running) != item.SignatureIn(year));

    /// <summary>Looks up an unresolved Revit name. The name is null when the error is not about the Revit API.</summary>
    private static ApiAvailability? Match(ApiVersionIndex.NameLookup lookup, string id, string? symbol, string? receiver, out string? name)
    {
        name = null;
        if (CodeSource.LastIdentifier(symbol) is not { } identifier) return null;
        switch (id)
        {
            case "CS1061" or "CS0117" when receiver is not null && IsRevitType(receiver):
                name = receiver + "." + identifier;
                return lookup.Find(receiver, identifier);
            case "CS0246" or "CS0103" or "CS0234":
                var type = lookup.Find(null, identifier);
                // Any other undeclared name is an ordinary compile error, already listed in errors.
                name = type?.Key;
                return type;
            default:
                return null;
        }
    }

    private static ApiCompatibilityIssue Describe(ApiVersionIndex.NameLookup lookup, ApiAvailability item, int line, List<int> years, bool unresolved)
    {
        var missing = years.Where(year => item.In(year) == ApiYearStatus.Missing).ToList();
        var others = !unresolved && missing.Count > 0 && item.Key[0] == 'M' ? Overloads(lookup, item.Key) : null;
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

    private static ApiAvailability? Overloads(ApiVersionIndex.NameLookup lookup, string key)
    {
        var end = key.IndexOf('(');
        var name = end < 0 ? key : key.Substring(0, end);
        var dot = name.LastIndexOf('.');
        return lookup.Find(name.Substring(2, dot - 2), name.Substring(dot + 1).Split('`')[0]);
    }

    private static List<int>? OrNull(IEnumerable<int> years) => years.ToList() is { Count: > 0 } list ? list : null;
}
