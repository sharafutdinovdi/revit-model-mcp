namespace RevitModelMcp.Core.Control;

public sealed record AddinManifestReport(string RevitYear, bool HasDuplicates, IReadOnlyList<string> Paths, string? Warning);

public static class AddinManifestDiagnostic
{
    public const string ManifestFileName = "RevitModelMcp.addin";

    public static IReadOnlyList<string> DefaultSearchRoots(string revitYear, string? programData = null, string? appData = null)
    {
        var roots = new List<string>();
        foreach (var baseDirectory in new[] { programData, appData })
        {
            if (string.IsNullOrWhiteSpace(baseDirectory)) continue;
            var root = Path.Combine(baseDirectory, "Autodesk", "Revit", "Addins", revitYear);
            if (!roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);
        }
        return roots;
    }

    public static AddinManifestReport Check(string revitYear, IEnumerable<string> searchRoots, Func<string, bool>? fileExists = null)
    {
        if (searchRoots is null) throw new ArgumentNullException(nameof(searchRoots));
        var exists = fileExists ?? File.Exists;
        var paths = new List<string>();
        foreach (var root in searchRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var path = Path.Combine(root, ManifestFileName);
            if (paths.Contains(path, StringComparer.OrdinalIgnoreCase) || !exists(path)) continue;
            paths.Add(path);
        }
        if (paths.Count <= 1) return new AddinManifestReport(revitYear, false, paths, null);
        return new AddinManifestReport(revitYear, true, paths,
            $"Found {paths.Count} {ManifestFileName} manifests for Revit {revitYear}: {string.Join(", ", paths)}. Remove the extra copy so older builds do not shadow updates.");
    }
}
