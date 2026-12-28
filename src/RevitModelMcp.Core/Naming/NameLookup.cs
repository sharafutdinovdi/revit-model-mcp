namespace RevitModelMcp.Core.Naming;

internal static class NameLookup
{
    /// <summary>
    /// Finds the item that a caller named. Key groups are tried in order, and the first group with a match decides.
    /// Several items that match in one group are refused, so an action never picks one of them silently.
    /// </summary>
    internal static T Single<T>(string kind, string reference, IReadOnlyCollection<T> candidates, Func<T, string> describe,
        params Func<T, string[]>[] keyGroups)
    {
        foreach (var keys in keyGroups)
        {
            var matches = candidates.Where(candidate => keys(candidate).Contains(reference, StringComparer.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
                throw new ArgumentException($"{kind} '{reference}' matches {matches.Count} items: {string.Join(", ", matches.Select(describe))}. Use a reference that matches only one of them.");
        }
        throw new ArgumentException($"{kind} '{reference}' was not found. Candidates: {string.Join(", ", candidates.Select(describe))}.");
    }
}
