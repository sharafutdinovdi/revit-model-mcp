using System.Collections.Concurrent;

namespace RevitModelMcp.Core.Control;

/// <summary>Thread safe cache of values read from files. A changed last write time or length reloads the value.</summary>
internal sealed class FileStampCache<TValue>(Func<string, TValue> load)
{
    private readonly ConcurrentDictionary<string, (DateTime Modified, long Length, TValue Value)> _entries = new(StringComparer.Ordinal);

    /// <summary>Returns false when the file does not exist.</summary>
    internal bool TryGet(string path, out TValue value)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            value = default!;
            return false;
        }
        if (_entries.TryGetValue(path, out var entry) && entry.Modified == file.LastWriteTimeUtc && entry.Length == file.Length)
        {
            value = entry.Value;
            return true;
        }
        value = load(path);
        _entries[path] = (file.LastWriteTimeUtc, file.Length, value);
        return true;
    }
}
