using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Spreadsheets;

namespace RevitModelMcp.Core.Tools;

internal sealed class PackStagedInput(FileStream snapshot, PackRunDirectory directory, string extension, string sha256) : IDisposable
{
    internal long Bytes => snapshot.Length;
    internal string Extension { get; } = extension;
    internal string Sha256 { get; } = sha256;

    internal SpreadsheetTable Read(string? sheet, CancellationToken token)
    {
        snapshot.Position = 0;
        return Spreadsheet.ReadSelected(snapshot, Extension, sheet, token);
    }

    public void Dispose()
    {
        snapshot.Dispose();
        directory.Dispose();
    }

    internal void Discard()
    {
        snapshot.Dispose();
        directory.Abandon();
    }
}

internal sealed class PackRunInputs
{
    private readonly Dictionary<string, SpreadsheetTable> _tables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, string> Hashes => _hashes;
    internal static PackRunInputs Empty { get; } = new();

    internal SpreadsheetTable ReadTable(string name) => _tables.TryGetValue(name, out var table) ? table :
        throw new InvalidOperationException(Loc.Source("No table was supplied with that name for this run."));

    internal PackRunInputs WithoutFile(IReadOnlyList<ToolFormBlock> form, string name)
    {
        var result = new PackRunInputs();
        var removedTables = form.Where(block => block.Kind == "table" && block.File == name).Select(block => block.Name).ToArray();
        foreach (var table in _tables)
            if (table.Key != name && !removedTables.Contains(table.Key, StringComparer.Ordinal))
                result._tables.Add(table.Key, table.Value);
        foreach (var hash in _hashes)
            if (hash.Key != name) result._hashes.Add(hash.Key, hash.Value);
        return result;
    }

    internal static PackStagedInput Stage(string path, IReadOnlyCollection<string> extensions, CancellationToken token)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (!extensions.Contains(extension, StringComparer.Ordinal))
            throw new InvalidDataException(extensions.Count == 2
                ? Loc.Source("Choose a {0} or {1} spreadsheet.", extensions.First(), extensions.Last())
                : Loc.Source("Choose a {0} spreadsheet.", string.Join(" or ", extensions)));
        using var input = OpenSelected(path);
        return StageCore(input, extension, null, token);
    }

    internal static PackStagedInput Stage(Stream bytes, string extension, string expectedSha256, CancellationToken token) =>
        StageCore(bytes, extension, expectedSha256, token);

    internal static bool IsCurrent(string path, string expectedSha256, CancellationToken token)
    {
        using var input = OpenSelected(path);
        if (input.Length > Spreadsheet.MaxFileBytes) return false;
        return string.Equals(CopyAndHash(input, null, token), expectedSha256, StringComparison.Ordinal);
    }

    internal static PackRunInputs Validate(IReadOnlyList<ToolFormBlock> form, IReadOnlyDictionary<string, PackStagedInput> staged, CancellationToken token,
        bool requireAll = true)
    {
        var inputs = new PackRunInputs();
        long bytes = 0;
        long cells = 0;
        long rows = 0;
        long text = 0;
        foreach (var file in form.Where(block => block is { Kind: "file", Direction: "in" }))
        {
            if (!staged.TryGetValue(file.Name, out var snapshot))
            {
                if (requireAll && file.Required != false) throw new InvalidDataException(Loc.Source("Choose a file for {0}.", file.Label));
                continue;
            }
            if (file.Extensions?.Contains(snapshot.Extension, StringComparer.Ordinal) != true)
                throw new InvalidDataException(Loc.Source("Choose an allowed spreadsheet format for {0}.", file.Label));
            if ((bytes += snapshot.Bytes) > Spreadsheet.MaxFileBytes)
                throw new InvalidDataException(Loc.Source("The selected files exceed the combined 50 MB limit. Choose smaller files."));
            inputs._hashes.Add(file.Name, snapshot.Sha256);
            var declaration = form.SingleOrDefault(block => block.Kind == "table" && block.File == file.Name);
            var raw = snapshot.Read(declaration?.Sheet, token);
            var measured = raw.ReadBudget;
            var projectedCells = declaration is null ? 0 : (long)(raw.Rows.Count + 1) * declaration.Columns!.Length;
            if ((rows += measured.Rows) > Spreadsheet.MaxRows ||
                (cells += Math.Max(measured.Cells, projectedCells)) > Spreadsheet.MaxCells ||
                (text += measured.Text) > Spreadsheet.MaxTextLength)
                throw new InvalidDataException(Loc.Source("The selected spreadsheets contain too many rows, cells, or characters. Choose smaller files."));
            var typed = declaration is null ? raw : Project(raw, declaration, snapshot.Extension, token);
            inputs._tables.Add(file.Name, typed);
            if (declaration is not null) inputs._tables.Add(declaration.Name, typed);
        }
        if (inputs._hashes.Count != staged.Count) throw new InvalidDataException(Loc.Source("The run contains an undeclared input file."));
        return inputs;
    }

    internal static bool Match(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual) =>
        expected.Count == actual.Count && expected.All(input => actual.TryGetValue(input.Key, out var digest) && input.Value == digest);

    private static SpreadsheetTable Project(SpreadsheetTable source, ToolFormBlock declaration, string extension, CancellationToken token)
    {
        var columns = declaration.Columns!;
        var indexes = new int[columns.Length];
        var names = new string[columns.Length];
        var keyIndex = -1;
        for (var index = 0; index < columns.Length; index++)
        {
            var column = columns[index];
            names[index] = column.Name;
            indexes[index] = Array.FindIndex(source.Columns, header => string.Equals(header, column.Name, StringComparison.OrdinalIgnoreCase));
            if (column.Name == declaration.UniqueKey) keyIndex = index;
            if (indexes[index] < 0 && (column.Required || index == keyIndex))
                throw new InvalidDataException(declaration.Sheet is string sheet && extension == ".xlsx"
                    ? Loc.Source("The {0} sheet needs a {1} column. Add the column or choose another workbook.", sheet, column.Name)
                    : Loc.Source("This spreadsheet needs a {0} column. Add the column or choose another file.", column.Name));
        }
        if ((long)(source.Rows.Count + 1) * columns.Length > Spreadsheet.MaxCells)
            throw new InvalidDataException(Loc.Source("The spreadsheet contains too many cells. Choose a smaller file."));
        var keys = keyIndex < 0 ? null : new HashSet<object>();
        var rows = new object?[source.Rows.Count][];
        for (var rowIndex = 0; rowIndex < rows.Length; rowIndex++)
        {
            token.ThrowIfCancellationRequested();
            var sourceRow = source.Rows[rowIndex];
            var row = rows[rowIndex] = new object?[columns.Length];
            for (var index = 0; index < columns.Length; index++)
            {
                var column = columns[index];
                var columnIndex = indexes[index];
                if (columnIndex < 0 || columnIndex >= sourceRow.Length || sourceRow[columnIndex] is null or "")
                {
                    if (column.Required || index == keyIndex)
                        throw new InvalidDataException(Loc.Source("Row {0:N0} needs a value in {1}.", rowIndex + 2, column.Name));
                    continue;
                }
                row[index] = ConvertCell(sourceRow[columnIndex]!, column.Type, extension == ".csv") ??
                    throw new InvalidDataException(UnexpectedCell(rowIndex + 2, column));
            }
            if (keys is not null && !keys.Add(row[keyIndex]!))
                throw new InvalidDataException(Loc.Source("Row {0:N0} repeats a value in {1}. Use a different key for each row.", rowIndex + 2, columns[keyIndex].Name));
        }
        return new SpreadsheetTable(names, rows);
    }

    private static string UnexpectedCell(int row, ToolFormColumn column) => column.Type switch
    {
        "text" => Loc.Source("Row {0:N0}, column {1}, needs text. Fix the cell or choose another file.", row, column.Name),
        "number" => Loc.Source("Row {0:N0}, column {1}, needs a number. Fix the cell or choose another file.", row, column.Name),
        "integer" => Loc.Source("Row {0:N0}, column {1}, needs a whole number. Fix the cell or choose another file.", row, column.Name),
        "boolean" => Loc.Source("Row {0:N0}, column {1}, needs TRUE or FALSE. Fix the cell or choose another file.", row, column.Name),
        _ => Loc.Source("Row {0:N0}, column {1}, needs a supported value. Fix the cell or choose another file.", row, column.Name)
    };

    private static object? ConvertCell(object value, string type, bool csv) => type switch
    {
        "text" when value is string => value,
        "text" when value is long integer => integer.ToString(CultureInfo.InvariantCulture),
        "text" when value is double number => number.ToString("R", CultureInfo.InvariantCulture),
        "text" when value is bool boolean => boolean ? "TRUE" : "FALSE",
        "integer" when value is long => value,
        "integer" when value is string text && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
        "number" when value is long integer => (double)integer,
        "number" when value is double => value,
        "number" when csv && value is string text && Spreadsheet.TryCsvNumber(text, out var number) => number,
        "boolean" when value is bool => value,
        "boolean" when csv && value is string text && bool.TryParse(text, out var boolean) => boolean,
        _ => null
    };

    private static PackStagedInput StageCore(Stream input, string extension, string? expectedSha256, CancellationToken token)
    {
        if (extension is not (".csv" or ".xlsx")) throw new InvalidDataException(Loc.Source("Choose a CSV or XLSX spreadsheet."));
        if (input.CanSeek && input.Length - input.Position > Spreadsheet.MaxFileBytes)
            throw new InvalidDataException(Loc.Source("This file is {0:0.#} MB. Choose a spreadsheet no larger than 50 MB.", input.Length / 1_000_000d));
        var directory = PackRunDirectory.Create(PackRunDirectory.Root, "input-");
        FileStream? snapshot = null;
        try
        {
            snapshot = new FileStream(Path.Combine(directory.Path, "input" + extension), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            var digest = CopyAndHash(input, snapshot, token);
            if (expectedSha256 is not null && !string.Equals(digest, expectedSha256, StringComparison.Ordinal))
                throw new InvalidDataException(Loc.Source("The file does not match its approved SHA-256. Select it again and preview again."));
            snapshot.Flush();
            return new PackStagedInput(snapshot, directory, extension, digest);
        }
        catch
        {
            snapshot?.Dispose();
            directory.Abandon();
            throw;
        }
    }

    private static string CopyAndHash(Stream input, Stream? output, CancellationToken token)
    {
        using var hash = SHA256.Create();
        var buffer = new byte[32 * 1024];
        var total = 0;
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
        {
            token.ThrowIfCancellationRequested();
            if ((total += count) > Spreadsheet.MaxFileBytes)
                throw new InvalidDataException(Loc.Source("This file exceeds 50 MB. Choose a smaller spreadsheet."));
            hash.TransformBlock(buffer, 0, count, null, 0);
            output?.Write(buffer, 0, count);
        }
        token.ThrowIfCancellationRequested();
        hash.TransformFinalBlock([], 0, 0);
        return BitConverter.ToString(hash.Hash!).Replace("-", "").ToLowerInvariant();
    }

    private static FileStream OpenSelected(string path)
    {
        using var parent = PackRunDirectory.GuardFileParent(path);
        var windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        var input = windows ? new FileStream(PackRunDirectory.OpenReadHandle(path), FileAccess.Read, 32 * 1024, isAsync: false)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (windows)
            {
                var finalPath = new StringBuilder(path.Length + 16);
                var length = GetFinalPathNameByHandle(input.SafeFileHandle, finalPath, (uint)finalPath.Capacity, 0);
                if (GetFileType(input.SafeFileHandle) != 1 || length == 0 || length >= finalPath.Capacity ||
                    !string.Equals(finalPath.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(Loc.Source("Choose a regular file on a local drive without links or junctions."));
            }
            PackRunDirectory.ValidateFile(path);
            return input;
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle file);
}
