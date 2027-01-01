using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Maintenance;

namespace RevitModelMcp.Core.Tests.Maintenance;

public sealed class LocalDataCleanupTests
{
    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "rmm-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Populate(string root)
    {
        foreach (var name in new[] { "RevitModelMcp", "revit-model-mcp" })
        {
            var nested = Path.Combine(root, name, "Packs", "deep");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(root, name, "settings.json"), "{}");
            File.WriteAllText(Path.Combine(nested, "tool.json"), "{}");
        }
    }

    [Test]
    public async Task GetDataDirectories_ReturnsBothFolders()
    {
        var directories = LocalDataCleanup.GetDataDirectories("C:\\Local");
        await Assert.That(directories.Count).IsEqualTo(2);
        await Assert.That(Path.GetFileName(directories[0])).IsEqualTo("RevitModelMcp");
        await Assert.That(Path.GetFileName(directories[1])).IsEqualTo("revit-model-mcp");
    }

    [Test]
    public async Task Inspect_CountsExistingFolderFiles()
    {
        var root = NewRoot();
        try
        {
            Populate(root);
            var inspection = LocalDataCleanup.Inspect(root);
            await Assert.That(inspection.ExistingDirectories.Count).IsEqualTo(2);
            await Assert.That(inspection.FileCount).IsEqualTo(4);
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task Inspect_CountsRevitFilesOnlyInTheLocalsAndNewFolders()
    {
        var root = NewRoot();
        try
        {
            Populate(root);
            await Assert.That(LocalDataCleanup.Inspect(root).RevitFileCount).IsEqualTo(0);
            foreach (var file in new[] { "locals/Tower_user.rvt", "locals/Tower_backup/Tower.RVT", "locals/readme.txt", "new/Project.rvt", "new/Door.rfa", "other/Sample.rvt" })
            {
                var path = Path.Combine(root, "RevitModelMcp", file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
            }
            var inspection = LocalDataCleanup.Inspect(root);
            await Assert.That(inspection.RevitFileCount).IsEqualTo(4);
            await Assert.That(inspection.FileCount).IsEqualTo(10);
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task Clear_RemovesBothFoldersWithNestedContent()
    {
        var root = NewRoot();
        try
        {
            Populate(root);
            var result = LocalDataCleanup.Clear(root);
            await Assert.That(result.DeletedFiles).IsEqualTo(4);
            await Assert.That(result.DeletedDirectories).IsEqualTo(6);
            await Assert.That(result.ClearedDirectories.Count).IsEqualTo(2);
            await Assert.That(result.FailedPaths.Count).IsEqualTo(0);
            await Assert.That(Directory.Exists(Path.Combine(root, "RevitModelMcp"))).IsFalse();
            await Assert.That(Directory.Exists(Path.Combine(root, "revit-model-mcp"))).IsFalse();
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task Clear_MissingFoldersIsClean()
    {
        var root = NewRoot();
        try
        {
            var result = LocalDataCleanup.Clear(root);
            await Assert.That(result.DeletedFiles).IsEqualTo(0);
            await Assert.That(result.FailedPaths.Count).IsEqualTo(0);
            await Assert.That(LocalDataCleanup.Inspect(root).ExistingDirectories.Count).IsEqualTo(0);
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task Clear_RefusesWhileReadOnlyLockIsActive()
    {
        var root = NewRoot();
        try
        {
            Populate(root);
            File.WriteAllText(Path.Combine(root, "RevitModelMcp", "read-only"), "lock");
            var before = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count();
            var result = LocalDataCleanup.Clear(root);
            await Assert.That(result.BlockedMessage).IsEqualTo(LocalDataCleanup.LockMessage);
            await Assert.That(result.DeletedFiles).IsEqualTo(0);
            await Assert.That(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count()).IsEqualTo(before);
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task Clear_RefusesWhileThePolicyOfTheComputerIsReadOnly()
    {
        var root = NewRoot();
        try
        {
            Populate(root);
            var policy = false;
            // The policy leaves no file in the data folders and can start after the window was opened.
            using var readOnlyLock = new ReadOnlyLock(Path.Combine(root, "RevitModelMcp", "read-only"), () => policy);
            policy = true;
            var before = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count();
            var result = LocalDataCleanup.Clear(root, readOnlyLock);
            await Assert.That(result.BlockedMessage).IsEqualTo("Read-only is enforced by workstation policy; ask your administrator.");
            await Assert.That(result.DeletedFiles).IsEqualTo(0);
            await Assert.That(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count()).IsEqualTo(before);
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task Clear_WithoutLockRemovesEverythingIncludingGuard()
    {
        var root = NewRoot();
        try
        {
            Populate(root);
            File.WriteAllText(Path.Combine(root, "RevitModelMcp", "read-only.guard"), "guard");
            var result = LocalDataCleanup.Clear(root);
            await Assert.That(result.BlockedMessage).IsNull();
            await Assert.That(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count()).IsEqualTo(0);
            await Assert.That(Directory.Exists(Path.Combine(root, "RevitModelMcp"))).IsFalse();
        }
        finally { Directory.Delete(root, true); }
    }
}
