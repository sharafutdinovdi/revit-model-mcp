using System.Runtime.Serialization;
using System.Text;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tools;

[DataContract]
internal sealed record PackFileChange(
    [property: DataMember(IsRequired = true)] string Path,
    [property: DataMember] string? Before,
    [property: DataMember] string? After);

[DataContract]
internal sealed record PackJournalEntry(
    [property: DataMember] string? BeforeRegistry,
    [property: DataMember(IsRequired = true)] string AfterRegistry,
    [property: DataMember(IsRequired = true)] PackFileChange[] Files,
    [property: DataMember(IsRequired = true)] string[] CreatedDirectories,
    [property: DataMember(IsRequired = true)] string[] RemovedTools,
    [property: DataMember(IsRequired = true)] string[] SavedTools);

internal static class PackJournal
{
    internal const string FileName = ".pack-journal";
    private const string PendingFile = ".pack-pending";

    internal static string? ReadSigned(ToolStore store, string name)
    {
        var path = Resolve(store, name);
        try
        {
            if (!File.Exists(path)) return null;
            var envelope = File.ReadAllText(path);
            if (envelope.Length < 45 || envelope[44] != '\n') throw IntegrityError();
            var payload = envelope[45..];
            var expected = Signature(store, name, payload);
            var difference = 0;
            for (var index = 0; index < expected.Length; index++) difference |= expected[index] ^ envelope[index];
            if (difference != 0) throw IntegrityError();
            return payload;
        }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception))
        {
            throw IntegrityError(exception);
        }
    }

    internal static void WriteSigned(ToolStore store, string name, string payload) =>
        ToolStore.AtomicWrite(Resolve(store, name), Signature(store, name, payload) + "\n" + payload);

    private static string Signature(ToolStore store, string name, string payload) =>
        store.ApprovalSignature("Model MCP tools-v2\n" + name + "\n" + payload);

    internal static string? Hash(string? payload) => payload is null ? null : CodeSource.CodeHash(payload);

    internal static PackFileChange Capture(ToolStore store, string path, string? after)
    {
        var fullPath = Resolve(store, path);
        return new PackFileChange(path, ReadFile(fullPath), after is null ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(after)));
    }

    private static string? ReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > ToolShare.MaxPackBytes) throw IntegrityError();
        return Convert.ToBase64String(File.ReadAllBytes(path));
    }

    internal static void Write(ToolStore store, PackJournalEntry entry)
    {
        var payload = ToolJson.Serialize(entry);
        WriteSigned(store, FileName, payload);
        WriteSigned(store, PendingFile, Hash(payload)!);
    }

    internal static void ApplyFiles(ToolStore store, PackJournalEntry entry)
    {
        foreach (var file in entry.Files) SetFile(store, file.Path, file.After);
    }

    internal static void Commit(ToolStore store, string registry, PackJournalEntry entry, Action checkGate)
    {
        Write(store, entry);
        try
        {
            ApplyFiles(store, entry);
            checkGate();
            WriteSigned(store, PackStore.RegistryFile, registry);
        }
        catch
        {
            if (!Recover(store)) throw;
            return;
        }
        try { Recover(store); }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception)) { }
    }

    internal static bool Recover(ToolStore store)
    {
        var payload = ReadSigned(store, FileName);
        var pending = ReadSigned(store, PendingFile);
        if (pending is not null && pending != Hash(payload)) throw IntegrityError();
        if (payload is null) return false;
        PackJournalEntry journal;
        try { journal = ToolJson.Deserialize<PackJournalEntry>(payload); }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception)) { throw IntegrityError(exception); }
        var registry = Hash(ReadSigned(store, PackStore.RegistryFile));
        var committed = registry == journal.AfterRegistry;
        if (!committed && registry != journal.BeforeRegistry) throw IntegrityError();

        foreach (var file in journal.Files)
        {
            var path = Resolve(store, file.Path);
            var current = ReadFile(path);
            if (current != file.After && (committed || current != file.Before)) throw IntegrityError();
        }

        if (committed)
        {
            foreach (var name in journal.RemovedTools)
            {
                ToolStore.ValidateName(name);
                var directory = Resolve(store, name);
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            foreach (var name in journal.SavedTools)
            {
                ToolStore.ValidateName(name);
                store.PruneHistory(name, File.ReadAllText(Resolve(store, name + "/active")).Trim());
            }
        }
        else
        {
            for (var index = journal.Files.Length - 1; index >= 0; index--)
            {
                var file = journal.Files[index];
                SetFile(store, file.Path, file.Before);
            }
            foreach (var name in journal.CreatedDirectories)
            {
                var directory = Resolve(store, name);
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }
        File.Delete(Resolve(store, PendingFile));
        File.Delete(Resolve(store, FileName));
        return committed;
    }

    private static void SetFile(ToolStore store, string relativePath, string? content)
    {
        var path = Resolve(store, relativePath);
        if (content is null)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ToolStore.AtomicWrite(path, Convert.FromBase64String(content));
    }

    private static string Resolve(ToolStore store, string relativePath)
    {
        var path = store.DirectoryPath;
        foreach (var segment in relativePath.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.Any(character =>
                    !(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-')))
                throw IntegrityError();
            path = Path.Combine(path, segment);
            ToolStore.RefuseLink(path);
        }
        return path;
    }

    internal static InvalidOperationException IntegrityError(Exception? inner = null) =>
        new(Loc.Source("Pack storage integrity cannot be verified. Managed tools require repair before continuing."), inner);
}
