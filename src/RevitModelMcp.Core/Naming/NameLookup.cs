namespace RevitModelMcp.Core.Naming;

internal static class NameLookup
{
    /// <summary>
    /// Finds the item that a caller named. Keys are tried in order, and the first key with a match decides.
    /// Several items with the same key are refused, so an action never picks one of them silently.
    /// </summary>
    internal static T Single<T>(string kind, string reference, IReadOnlyCollection<T> candidates, Func<T, string> describe,
        params Func<T, string>[] keys)
    {
        foreach (var key in keys)
        {
            var matches = candidates.Where(candidate => string.Equals(key(candidate), reference, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
                throw new ArgumentException($"{kind} '{reference}' matches {matches.Count} items: {string.Join(", ", matches.Select(describe))}. Name one of them exactly.");
        }
        throw new ArgumentException($"{kind} '{reference}' was not found. Candidates: {string.Join(", ", candidates.Select(describe))}.");
    }
}
