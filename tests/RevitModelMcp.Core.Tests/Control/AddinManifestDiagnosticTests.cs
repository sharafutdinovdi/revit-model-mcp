using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class AddinManifestDiagnosticTests
{
    private static readonly string Program = Path.Combine("pd", "Autodesk", "Revit", "Addins", "2026");
    private static readonly string Roaming = Path.Combine("ad", "Autodesk", "Revit", "Addins", "2026");

    [Test]
    public async Task Check_NoManifest_HasNoWarning()
    {
        var report = AddinManifestDiagnostic.Check("2026", [Program, Roaming], _ => false);
        await Assert.That(report.HasDuplicates).IsFalse();
        await Assert.That(report.Paths.Count).IsEqualTo(0);
        await Assert.That(report.Warning).IsNull();
    }

    [Test]
    public async Task Check_OneManifest_HasNoWarning()
    {
        var report = AddinManifestDiagnostic.Check("2026", [Program, Roaming], path => path.StartsWith(Program, StringComparison.Ordinal));
        await Assert.That(report.HasDuplicates).IsFalse();
        await Assert.That(report.Paths.Count).IsEqualTo(1);
        await Assert.That(report.Warning).IsNull();
    }

    [Test]
    public async Task Check_TwoManifests_ReportsBothPathsInWarning()
    {
        var report = AddinManifestDiagnostic.Check("2026", [Program, Roaming], _ => true);
        await Assert.That(report.HasDuplicates).IsTrue();
        await Assert.That(report.Paths.Count).IsEqualTo(2);
        await Assert.That(report.Warning!).Contains("Found 2 RevitModelMcp.addin manifests for Revit 2026");
        await Assert.That(report.Warning!).Contains(Path.Combine(Program, "RevitModelMcp.addin"));
        await Assert.That(report.Warning!).Contains(Path.Combine(Roaming, "RevitModelMcp.addin"));
    }

    [Test]
    public async Task LogMessage_WithRedaction_HasOnlyTheCountAndYear()
    {
        var report = AddinManifestDiagnostic.Check("2026", [Program, Roaming], _ => true);
        await Assert.That(AddinManifestDiagnostic.LogMessage(report, redactPaths: true))
            .IsEqualTo("Found 2 RevitModelMcp.addin manifests for Revit 2026.");
        await Assert.That(AddinManifestDiagnostic.LogMessage(report, redactPaths: false)).IsEqualTo(report.Warning);
        var single = AddinManifestDiagnostic.Check("2026", [Program], _ => true);
        await Assert.That(AddinManifestDiagnostic.LogMessage(single, redactPaths: true)).IsNull();
    }

    [Test]
    public async Task Check_SameRootWithDifferentCase_IsNotADuplicate()
    {
        var report = AddinManifestDiagnostic.Check("2026", [Program, Program.ToUpperInvariant()], _ => true);
        await Assert.That(report.HasDuplicates).IsFalse();
        await Assert.That(report.Paths.Count).IsEqualTo(1);
    }

    [Test]
    public async Task DefaultSearchRoots_AreScopedToTheRevitYear()
    {
        var roots2025 = AddinManifestDiagnostic.DefaultSearchRoots("2025", "pd", "ad");
        var roots2026 = AddinManifestDiagnostic.DefaultSearchRoots("2026", "pd", "ad");
        await Assert.That(roots2026.Count).IsEqualTo(2);
        await Assert.That(roots2025.Intersect(roots2026, StringComparer.OrdinalIgnoreCase).Count()).IsEqualTo(0);
        var report = AddinManifestDiagnostic.Check("2026", roots2026, path => path.Contains("2025", StringComparison.Ordinal));
        await Assert.That(report.HasDuplicates).IsFalse();
        await Assert.That(report.Paths.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("2026", 1)]
    [Arguments("2027", 2)]
    [Arguments("2028", 2)]
    public async Task Check_ProgramFilesManifest_CountsOnlyFrom2027(string year, int expected)
    {
        var machine = Path.Combine("pf", "Autodesk", "Revit", "Addins", year, AddinManifestDiagnostic.ManifestFileName);
        var user = Path.Combine("ad", "Autodesk", "Revit", "Addins", year, AddinManifestDiagnostic.ManifestFileName);
        var report = AddinManifestDiagnostic.Check(year, AddinManifestDiagnostic.DefaultSearchRoots(year, "pd", "ad", "pf"),
            path => path == machine || path == user);
        await Assert.That(report.Paths.Count).IsEqualTo(expected);
        await Assert.That(report.HasDuplicates).IsEqualTo(expected > 1);
    }

    [Test]
    [Arguments("ad")]
    [Arguments("pd")]
    public async Task Check_BundleManifestBesidePerUserManifest_IsADuplicate(string bundleBase)
    {
        var temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var programData = Path.Combine(temp, "pd");
            var appData = Path.Combine(temp, "ad");
            var user = CreateManifest(appData, "Autodesk", "Revit", "Addins", "2026");
            var bundle = CreateManifest(temp, bundleBase, "Autodesk", "ApplicationPlugins", "RevitModelMcp.bundle", "Contents", "2026");
            CreateManifest(temp, bundleBase, "Autodesk", "ApplicationPlugins", "RevitModelMcp.bundle", "Contents", "2025");
            CreateManifest(temp, bundleBase, "Autodesk", "ApplicationPlugins", "RevitModelMcp.old", "Contents", "2026");
            var report = AddinManifestDiagnostic.Check("2026", AddinManifestDiagnostic.DefaultSearchRoots("2026", programData, appData));
            await Assert.That(report.HasDuplicates).IsTrue();
            await Assert.That(report.Paths.Count).IsEqualTo(2);
            await Assert.That(report.Paths.Contains(user)).IsTrue();
            await Assert.That(report.Paths.Contains(bundle)).IsTrue();
        }
        finally
        {
            Directory.Delete(temp, true);
        }
    }

    private static string CreateManifest(params string[] folders)
    {
        var folder = Path.Combine(folders);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, AddinManifestDiagnostic.ManifestFileName);
        File.WriteAllText(path, "");
        return path;
    }

    [Test]
    public async Task DefaultSearchRoots_SkipsEmptyAndDuplicateRoots()
    {
        var roots = AddinManifestDiagnostic.DefaultSearchRoots("2026", "same", "SAME");
        await Assert.That(roots.Count).IsEqualTo(1);
        await Assert.That(AddinManifestDiagnostic.DefaultSearchRoots("2026", null, "").Count).IsEqualTo(0);
    }
}
