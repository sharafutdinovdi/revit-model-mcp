using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Maintenance;

public sealed class LocalDataCleanupResult
{
    public int DeletedFiles { get; init; }
    public int DeletedDirectories { get; init; }
    public IReadOnlyList<string> ClearedDirectories { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> FailedPaths { get; init; } = Array.Empty<string>();
    public string? BlockedMessage { get; init; }
}

public sealed class LocalDataInspection
{
    public IReadOnlyList<string> ExistingDirectories { get; init; } = Array.Empty<string>();
    public int FileCount { get; init; }

    /// <summary>Models and families in the folders of local copies and new documents. They can hold work that exists nowhere else.</summary>
    public int RevitFileCount { get; init; }
}

/// <summary>Finds and removes the per-user Model MCP data folders under LocalApplicationData.</summary>
public static class LocalDataCleanup
{
    /// <summary>The add-in saves local copies of central models and new documents here.</summary>
    private static readonly string[] DocumentFolders = ["locals", "new"];

    public static string LockMessage => Loc.Source(
        "Workstation read-only lock is active. Turn off read-only mode from the Model MCP ribbon first, then run cleanup again.");

    public static IReadOnlyList<string> GetDataDirectories(string? localAppDataPath = null)
    {
        var root = localAppDataPath ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[] { Path.Combine(root, "RevitModelMcp"), Path.Combine(root, "revit-model-mcp") };
    }

    public static LocalDataInspection Inspect(string? localAppDataPath = null)
    {
        var existing = new List<string>();
        var files = 0;
        var revitFiles = 0;
        foreach (var directory in GetDataDirectories(localAppDataPath))
        {
            if (!Directory.Exists(directory) || IsLink(directory)) continue;
            existing.Add(directory);
            files += Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Count();
            revitFiles += DocumentFolders.Sum(name => CountRevitFiles(Path.Combine(directory, name)));
        }
        return new LocalDataInspection { ExistingDirectories = existing, FileCount = files, RevitFileCount = revitFiles };
    }

    private static int CountRevitFiles(string directory) => !Directory.Exists(directory) || IsLink(directory) ? 0 :
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Count(path =>
            Path.GetExtension(path).ToLowerInvariant() is ".rvt" or ".rfa");

    /// <param name="localAppDataPath">The folder that holds the data folders; null for the one of the current user.</param>
    /// <param name="readOnlyLock">The lock of the running add-in. It also knows the policy of the computer, which has no file here.</param>
    public static LocalDataCleanupResult Clear(string? localAppDataPath = null, ReadOnlyLock? readOnlyLock = null)
    {
        readOnlyLock?.Refresh();
        if (readOnlyLock is { State: { IsLocked: true } state })
            return new LocalDataCleanupResult { BlockedMessage = state.Refusal };
        var lockRoot = localAppDataPath ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (File.Exists(Path.Combine(lockRoot, "RevitModelMcp", "read-only")))
            return new LocalDataCleanupResult { BlockedMessage = LockMessage };
        var failed = new List<string>();
        var cleared = new List<string>();
        var files = 0;
        var directories = 0;
        foreach (var directory in GetDataDirectories(localAppDataPath))
        {
            if (!Directory.Exists(directory)) continue;
            if (IsLink(directory))
            {
                failed.Add(directory);
                continue;
            }
            var before = failed.Count;
            DeleteContents(directory, failed, ref files, ref directories);
            if (TryDelete(() => Directory.Delete(directory), directory, failed)) directories++;
            if (failed.Count == before) cleared.Add(directory);
        }
        return new LocalDataCleanupResult
        {
            DeletedFiles = files,
            DeletedDirectories = directories,
            ClearedDirectories = cleared,
            FailedPaths = failed
        };
    }

    private static void DeleteContents(string directory, List<string> failed, ref int files, ref int directories)
    {
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(directory).ToList(); }
        catch (IOException) { failed.Add(directory); return; }
        catch (UnauthorizedAccessException) { failed.Add(directory); return; }
        foreach (var entry in entries)
        {
            if (Directory.Exists(entry) && !IsLink(entry))
            {
                DeleteContents(entry, failed, ref files, ref directories);
                if (TryDelete(() => Directory.Delete(entry), entry, failed)) directories++;
            }
            else if (Directory.Exists(entry))
            {
                if (TryDelete(() => Directory.Delete(entry), entry, failed)) directories++;
            }
            else if (TryDelete(() => File.Delete(entry), entry, failed))
            {
                files++;
            }
        }
    }

    private static bool TryDelete(Action delete, string path, List<string> failed)
    {
        try
        {
            delete();
            return true;
        }
        catch (IOException) { failed.Add(path); }
        catch (UnauthorizedAccessException) { failed.Add(path); }
        return false;
    }

    private static bool IsLink(string path) =>
        new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);
}
