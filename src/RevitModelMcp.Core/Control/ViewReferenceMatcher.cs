namespace RevitModelMcp.Core.Control;

public static class ViewReferenceMatcher
{
    public static T? Find<T>(
        IEnumerable<T> views,
        string reference,
        Func<T, long> idSelector,
        Func<T, string> nameSelector,
        Func<T, string?>? sheetNumberSelector = null,
        Func<T, string>? typeSelector = null,
        Func<T, string?>? sheetCollectionSelector = null)
        where T : class
    {
        var candidates = views as IReadOnlyList<T> ?? views.ToList();
        var byName = candidates.Where(view =>
            string.Equals(nameSelector(view), reference, StringComparison.Ordinal)).ToList();
        var bySheetNumber = sheetNumberSelector is null ? [] : candidates.Where(view =>
            string.Equals(sheetNumberSelector(view), reference, StringComparison.OrdinalIgnoreCase)).ToList();
        var matches = byName.Concat(bySheetNumber).Distinct().ToList();
        if (matches.Count > 1)
        {
            throw new InvalidOperationException($"View '{reference}' is ambiguous: " +
                string.Join("; ", matches.Select(view =>
                    $"id={idSelector(view)}, name={nameSelector(view)}, type={typeSelector?.Invoke(view) ?? "unknown"}" +
                    (sheetNumberSelector?.Invoke(view) is string number ? $", number={number}" : string.Empty) +
                    (sheetCollectionSelector is not null && sheetNumberSelector?.Invoke(view) is not null
                        ? $", collection={sheetCollectionSelector(view) ?? "none"}" : string.Empty))) +
                $". Pass the id as text instead, for example \"{idSelector(matches[0])}\".");
        }
        if (byName.Count == 1) return byName[0];

        if (long.TryParse(reference, out var id))
        {
            var byId = candidates.FirstOrDefault(view => idSelector(view) == id);
            if (byId is not null) return byId;
        }
        return bySheetNumber.SingleOrDefault();
    }
}

public static class JobTargetMatcher
{
    public static bool Matches(
        ControlJobParseResult job,
        string? documentTitle,
        string? documentPath,
        int processId,
        string? documentId = null)
    {
        if (job.TargetProcessId.HasValue && job.TargetProcessId.Value != processId)
        {
            return false;
        }

        if (job.TargetProcessId.HasValue)
        {
            return true;
        }

        if (job.TargetDocument is null)
        {
            return true;
        }

        return MatchesDocument(documentTitle, documentPath, job.TargetDocument, documentId);
    }

    public static bool CanDispatch(
        ControlJobParseResult job,
        int processId,
        IEnumerable<(string? Title, string? Path, string? DocumentId)> documents)
    {
        if (job.TargetProcessId.HasValue && job.TargetProcessId.Value != processId) return false;
        if (job.TargetDocument is null) return true;
        return documents.Any(document =>
            MatchesDocument(document.Title, document.Path, job.TargetDocument, document.DocumentId));
    }

    public static bool MatchesDocument(string? title, string? path, string reference, string? documentId = null) =>
        Match(title, path, reference, documentId) != DocumentMatch.None;

    /// <summary>The documents with an exact match, or the partial matches when no document matches exactly.</summary>
    public static List<T> FindDocuments<T>(
        IEnumerable<T> documents,
        string reference,
        Func<T, (string? Title, string? Path, string? DocumentId)> describe)
    {
        var partial = new List<T>();
        var exact = new List<T>();
        foreach (var document in documents)
        {
            var (title, path, documentId) = describe(document);
            var match = Match(title, path, reference, documentId);
            if (match == DocumentMatch.Exact) exact.Add(document);
            else if (match == DocumentMatch.Partial) partial.Add(document);
        }
        return exact.Count > 0 ? exact : partial;
    }

    /// <summary>The only document that <see cref="FindDocuments{T}"/> returns; anything else is refused.</summary>
    public static T ResolveDocument<T>(
        IEnumerable<T> documents,
        string reference,
        Func<T, (string? Title, string? Path, string? DocumentId)> describe)
    {
        var matches = FindDocuments(documents, reference, describe);
        return matches.Count switch
        {
            0 => throw new InvalidOperationException($"The addressed document '{reference}' is not open."),
            1 => matches[0],
            _ => throw new InvalidOperationException(
                $"The document reference '{reference}' is ambiguous ({matches.Count} open documents match): " +
                string.Join("; ", matches.Select(match =>
                {
                    var (title, _, documentId) = describe(match);
                    return $"{title} ({documentId})";
                })) + ". Use the document ID from revit_documents or the full path.")
        };
    }

    private static DocumentMatch Match(string? title, string? path, string reference, string? documentId)
    {
        if (reference.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
            return ExactOrNone(string.Equals(reference, documentId, StringComparison.OrdinalIgnoreCase));
        if (reference.IndexOfAny(['/', '\\']) >= 0)
            return ExactOrNone(string.Equals(path?.Replace('\\', '/'), reference.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        var fileName = Path.GetFileName((path ?? string.Empty).Replace('\\', '/'));
        if (IsSameName(title, reference) || IsSameName(fileName, reference)) return DocumentMatch.Exact;
        return Contains(title, reference) || Contains(fileName, reference) ? DocumentMatch.Partial : DocumentMatch.None;
    }

    private static DocumentMatch ExactOrNone(bool matches) => matches ? DocumentMatch.Exact : DocumentMatch.None;

    private static bool IsSameName(string? value, string reference) =>
        value is { Length: > 0 } &&
        string.Equals(WithoutExtension(value), WithoutExtension(reference), StringComparison.OrdinalIgnoreCase);

    private static string WithoutExtension(string name) =>
        name.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;

    public static bool TryClaim(
        string triggerPath,
        ControlJobParseResult job,
        string? documentTitle,
        string? documentPath,
        int processId,
        string? documentId = null)
    {
        if (!Matches(job, documentTitle, documentPath, processId, documentId))
        {
            return false;
        }

        File.Delete(triggerPath);
        return true;
    }

    private static bool Contains(string? value, string target)
    {
        return value?.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private enum DocumentMatch
    {
        None,
        Partial,
        Exact
    }
}
