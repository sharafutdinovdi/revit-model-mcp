using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

public sealed record AddinManifestReport(string RevitYear, bool HasDuplicates, IReadOnlyList<string> Paths, string? Warning);

public static class AddinManifestDiagnostic
{
    public const string ManifestFileName = "RevitModelMcp.addin";

    public static IReadOnlyList<string> DefaultSearchRoots(string revitYear, string? programData = null, string? appData = null, string? programFiles = null)
    {
        var roots = new List<string>();
        // Revit 2027 and later load all-users manifests from Program Files.
        var machineRoot = int.TryParse(revitYear, out var year) && year >= 2027 ? programFiles : null;
        foreach (var baseDirectory in new[] { programData, appData, machineRoot })
        {
            if (!string.IsNullOrWhiteSpace(baseDirectory))
                Add(Path.Combine(baseDirectory!, "Autodesk", "Revit", "Addins", revitYear));
        }
        foreach (var baseDirectory in new[] { programData, appData })
        {
            if (string.IsNullOrWhiteSpace(baseDirectory)) continue;
            foreach (var bundle in Bundles(Path.Combine(baseDirectory!, "Autodesk", "ApplicationPlugins")))
                Add(Path.Combine(bundle, "Contents", revitYear));
        }
        return roots;

        void Add(string root)
        {
            if (!roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);
        }
    }

    private static string[] Bundles(string plugins)
    {
        try
        {
            return Directory.Exists(plugins) ? Directory.GetDirectories(plugins, "*.bundle") : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unreadable plugin folder must not hide duplicates in the other folders.
            return [];
        }
    }

    /// <summary>The log line for duplicates: without paths when redaction is on.</summary>
    public static string? LogMessage(AddinManifestReport report, bool redactPaths)
    {
        if (report is null) throw new ArgumentNullException(nameof(report));
        return redactPaths && report.HasDuplicates
            ? $"Found {report.Paths.Count} {ManifestFileName} manifests for Revit {report.RevitYear}."
            : report.Warning;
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
            Loc.Source("Found {0} {1} manifests for Revit {2}: {3}. Remove the extra copy so older builds do not shadow updates.",
                paths.Count, ManifestFileName, revitYear, string.Join(", ", paths)));
    }
}
