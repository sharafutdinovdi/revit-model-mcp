using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Spreadsheets;

namespace RevitModelMcp.Core.Tools;

internal sealed record PackPublishedArtifact(string Path, string Name, string Sha256, long Bytes);
internal sealed record PackRunPublication(PackPublishedArtifact[] Files, string? Error, int Omitted);

internal sealed class PackRunArtifacts(string? outputRoot = null)
{
    private readonly Dictionary<string, Output> _outputs = new(StringComparer.Ordinal);
    private int _rows;
    private int _cells;
    private int _text;

    internal void Declare(IReadOnlyList<ToolFormBlock> form, string outputName, string basename, string extension,
        string[] columns, IEnumerable<object?[]> rows, CancellationToken token, string? sheet = null)
    {
        var field = form.FirstOrDefault(block => block.Kind == "file" && block.Direction == "out" && block.Name == outputName);
        if (field?.Extensions?.Contains(extension, StringComparer.Ordinal) != true)
            throw new ArgumentException(Loc.Source("The requested output name or format is not declared in the run form."), nameof(outputName));
        if (_outputs.Count >= 16 || _outputs.ContainsKey(outputName))
            throw new InvalidOperationException(Loc.Source("The run has too many output tables or declares the same output twice."));
        ValidateName(basename);
        if (sheet is not null && (extension != ".xlsx" || sheet.Length is < 1 or > 31 ||
            sheet.IndexOfAny(['[', ']', ':', '*', '?', '/', '\\']) >= 0 || sheet.Any(char.IsControl) || sheet[0] == '\'' || sheet[^1] == '\''))
            throw new ArgumentException(Loc.Source("Choose a valid worksheet name of 1 to 31 characters."), nameof(sheet));
        var filename = basename + extension;
        if (_outputs.Values.Any(output => string.Equals(output.Name, filename, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException(Loc.Source("The run has two output files with the same name."), nameof(basename));
        var table = new List<object?[]>();
        var rowCount = _rows;
        var cellCount = _cells;
        var textCount = _text;
        Measure(columns);
        foreach (var row in rows)
        {
            if (row is null || row.Length != columns.Length)
                throw new ArgumentException(Loc.Source("Every output row must have one cell per column."), nameof(rows));
            Measure(row);
            table.Add((object?[])row.Clone());
        }
        _outputs.Add(outputName, new Output(filename, new SpreadsheetTable((string[])columns.Clone(), table), sheet));
        _rows = rowCount;
        _cells = cellCount;
        _text = textCount;

        void Measure(object?[] cells)
        {
            token.ThrowIfCancellationRequested();
            if (++rowCount > Spreadsheet.MaxRows || cells.Length > Spreadsheet.MaxColumns || (cellCount += cells.Length) > Spreadsheet.MaxCells)
                throw new InvalidDataException(Loc.Source("The output exceeds the limit for rows, columns, or cells."));
            foreach (var cell in cells)
                if (cell is string text && (text.Length > Spreadsheet.MaxCellLength || (textCount += text.Length) > Spreadsheet.MaxTextLength))
                    throw new InvalidDataException(Loc.Source("The output exceeds the text limit."));
        }
    }

    internal void Omit(IReadOnlyList<ToolFormBlock> form, string outputName)
    {
        if (!form.Any(block => block is { Kind: "file", Direction: "out" } && block.Name == outputName) || _outputs.ContainsKey(outputName))
            throw new ArgumentException(Loc.Source("The output is not declared in the form or already has a result."), nameof(outputName));
        _outputs.Add(outputName, new Output("", null, null));
    }

    internal PackRunPublication Publish(IReadOnlyList<ToolFormBlock> form, CancellationToken token)
    {
        var promised = form.Where(block => block is { Kind: "file", Direction: "out" }).ToArray();
        var files = new List<PackPublishedArtifact>();
        var omitted = 0;
        string? error = null;
        PackRunDirectory? directory = null;
        long bytesRemaining = 100_000_000;
        try
        {
            foreach (var field in promised)
            {
                if (!_outputs.TryGetValue(field.Name, out var output))
                {
                    omitted++;
                    error ??= Loc.Source("The tool did not supply a declared output file.");
                    continue;
                }
                if (output.Table is null) continue;
                try
                {
                    token.ThrowIfCancellationRequested();
                    directory ??= PackRunDirectory.Create(outputRoot ?? PackRunDirectory.Root, "output-");
                    var path = Path.Combine(directory.Path, output.Name);
                    var (bytes, digest) = Spreadsheet.WriteNewAndHash(path, output.Table, Math.Min(bytesRemaining, Spreadsheet.MaxFileBytes), output.Sheet, token);
                    bytesRemaining -= bytes;
                    files.Add(new PackPublishedArtifact(path, output.Name, digest, bytes));
                }
                catch (OperationCanceledException)
                {
                    omitted++;
                    error = Loc.Source("File publication stopped. The model outcome is unchanged.");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Xml.XmlException)
                {
                    omitted++;
                    error ??= Loc.Source("An output file could not be written. Check the destination, file format, and size limits.");
                }
            }
        }
        finally
        {
            directory?.Dispose();
        }
        return new PackRunPublication(files.ToArray(), error, omitted);
    }

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 100 || name is "." or ".." || name[^1] is '.' or ' ' || name[0] == ' ' ||
            !Regex.IsMatch(name, @"\A[\w .-]+\z", RegexOptions.CultureInvariant) || PackRunDirectory.IsDevice(name))
            throw new ArgumentException(Loc.Source("Choose a plain file name without a path, reserved name, or trailing period."), nameof(name));
    }

    private sealed record Output(string Name, SpreadsheetTable? Table, string? Sheet);
}

internal sealed class PackRunDirectory(string path, FileStream lease, IDisposable folders) : IDisposable
{
    internal static string Root { get; } = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitModelMcp", "PackRuns");
    private static readonly Lazy<Timer> CleanupTimer = new(() => new Timer(
        _ => Clean(Root), null, TimeSpan.Zero, TimeSpan.FromHours(1)));
    internal string Path { get; } = path;

    internal static void ScheduleCleanup() => _ = CleanupTimer.Value;

    internal static PackRunDirectory Create(string root, string prefix)
    {
        using var parent = GuardDirectory(root, create: true);
        var directory = System.IO.Path.Combine(root, prefix + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(directory)) throw new IOException(Loc.Source("A new run folder could not be reserved."));
        var guarded = GuardDirectory(directory, create: true);
        try
        {
            var lease = new FileStream(System.IO.Path.Combine(directory, ".active"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            ScheduleCleanup();
            return new PackRunDirectory(directory, lease, guarded);
        }
        catch
        {
            guarded.Dispose();
            throw;
        }
    }

    internal static IDisposable GuardFileParent(string path)
    {
        ValidateSyntax(path);
        var parent = GuardDirectory(System.IO.Path.GetDirectoryName(path)!, create: false);
        try
        {
            ValidateFile(path);
            return parent;
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    internal static void ValidateFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new InvalidDataException(Loc.Source("Choose a regular file without links or junctions."));
    }

    internal static SafeFileHandle OpenReadHandle(string path)
    {
        var handle = CreateFile(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException(Loc.Source("The spreadsheet could not be opened."));
        }
        if (GetFileInformationByHandleEx(handle, 9, out var attributes, 8) &&
            (attributes.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0)
            return handle;
        handle.Dispose();
        throw new InvalidDataException(Loc.Source("Choose a regular file without links or junctions."));
    }

    internal static void ValidateDirectory(string path, bool create)
    {
        using var guard = GuardDirectory(path, create);
    }

    private static IDisposable GuardDirectory(string path, bool create)
    {
        ValidateSyntax(path);
        var parts = new Stack<DirectoryInfo>();
        for (var part = new DirectoryInfo(path); part is not null; part = part.Parent) parts.Push(part);
        var handles = new FolderHandles();
        try
        {
            foreach (var part in parts)
            {
                if (create && !part.Exists) part.Create();
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    var handle = CreateFile(part.FullName, 0x80, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    handles.Add(handle);
                    if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var attributes, 8) ||
                        (attributes.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new InvalidDataException(Loc.Source("Choose an accessible local folder without links or junctions."));
                }
                else if ((part.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException(Loc.Source("Choose a local folder without links or junctions."));
            }
            return handles;
        }
        catch
        {
            handles.Dispose();
            throw;
        }
    }

    private sealed class FolderHandles : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];
        internal void Add(SafeFileHandle handle) => _handles.Add(handle);

        public void Dispose()
        {
            for (var index = _handles.Count - 1; index >= 0; index--) _handles[index].Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        internal FileAttributes FileAttributes;
        internal uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out FileAttributeTagInfo attributes, uint size);

    private static void ValidateSyntax(string path)
    {
        var windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path) || path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || !string.Equals(path, System.IO.Path.GetFullPath(path), StringComparison.Ordinal))
            throw new InvalidDataException(Loc.Source("Choose a regular path on a local drive."));
        var root = System.IO.Path.GetPathRoot(path)!;
        if (windows && (root.Length != 3 || root[1] != ':' || root[2] != '\\' || path.IndexOf('/', 0) >= 0) ||
            path.Substring(root.Length).Split(System.IO.Path.DirectorySeparatorChar).Any(part => part.Length > 0 &&
                (part is "." or ".." || part[^1] is '.' or ' ' || part.Contains(':') || part.Any(char.IsControl) || IsDevice(part))))
            throw new InvalidDataException(Loc.Source("Choose a path without reserved names, streams, or ambiguous components."));
        if (windows && new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new InvalidDataException(Loc.Source("Choose a file or folder on a local drive."));
    }

    internal static bool IsDevice(string part)
    {
        var dot = part.IndexOf('.');
        var name = (dot < 0 ? part : part.Substring(0, dot)).TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
            name[3] is >= '0' and <= '9' or '¹' or '²' or '³';
    }

    private static void Clean(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            using var guard = GuardDirectory(root, create: false);
            var cutoff = DateTime.UtcNow.AddHours(-24);
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                var name = System.IO.Path.GetFileName(directory);
                if (!name.StartsWith("input-", StringComparison.Ordinal) &&
                    !name.StartsWith("output-", StringComparison.Ordinal) &&
                    !name.StartsWith("transfer-", StringComparison.Ordinal)) continue;
                if (!Guid.TryParseExact(name.Substring(name.IndexOf('-') + 1), "N", out _)) continue;
                var marker = System.IO.Path.Combine(directory, ".active");
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 || !File.Exists(marker) ||
                    (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 || File.GetLastWriteTimeUtc(marker) > cutoff) continue;
                try
                {
                    using (File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    Remove(directory);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private static void Remove(string directory)
    {
        using (GuardDirectory(directory, create: false))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                if ((File.GetAttributes(entry) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0) File.Delete(entry);
        }
        Directory.Delete(directory);
    }

    public void Dispose()
    {
        try { lease.WriteByte(0); }
        finally
        {
            lease.Dispose();
            folders.Dispose();
        }
    }

    internal void Abandon()
    {
        lease.Dispose();
        folders.Dispose();
        try { Remove(Path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }
}
