using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Spreadsheets;

public sealed record SpreadsheetTable(string[] Columns, IReadOnlyList<object?[]> Rows)
{
    internal (int Rows, int Cells, int Text) ReadBudget { get; init; }
}

public static partial class Spreadsheet
{
    public const int MaxFileBytes = 50_000_000;
    public const int MaxRows = 200_000;
    public const int MaxColumns = 200;
    public const int MaxCells = 1_000_000;
    public const int MaxCellLength = 32_767;
    internal const int MaxTextLength = 32 * 1024 * 1024 / sizeof(char);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static SpreadsheetTable Read(Stream input, string extension, CancellationToken cancellationToken = default) =>
        ReadCore(input, extension, null, true, cancellationToken);

    internal static SpreadsheetTable ReadSelected(Stream input, string extension, string? sheet, CancellationToken cancellationToken) =>
        ReadCore(input, extension, sheet, false, cancellationToken);

    private static SpreadsheetTable ReadCore(Stream input, string extension, string? sheet, bool inferCsv, CancellationToken cancellationToken)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));
        if (!input.CanSeek || input.Length > MaxFileBytes) throw new InvalidDataException(Loc.Source("Spreadsheet exceeds the file size limit or cannot be inspected."));
        if (string.Equals(extension, ".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            var start = input.Position;
            var workbook = input.ReadByte() == 'P' && input.ReadByte() == 'K';
            input.Position = start;
            if (!workbook) throw new InvalidDataException(Loc.Source("This is not an XLSX workbook. Save it as XLSX or choose another file."));
            return ReadWorkbook(input, sheet, cancellationToken);
        }
        if (string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase))
            return ReadCsv(input, inferCsv, cancellationToken);
        throw new InvalidDataException(Loc.Source("Only XLSX and CSV files are supported."));
    }

    public static void WriteNew(string path, SpreadsheetTable table, CancellationToken cancellationToken = default) =>
        WriteNewAndHash(path, table, MaxFileBytes, null, cancellationToken);

    internal static (long Bytes, string Sha256) WriteNewAndHash(string path, SpreadsheetTable table,
        long limit, string? sheet, CancellationToken cancellationToken)
    {
        if (table is null) throw new ArgumentNullException(nameof(table));
        var extension = Path.GetExtension(path);
        var workbook = string.Equals(extension, ".xlsx", StringComparison.OrdinalIgnoreCase);
        if (!workbook && !string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(Loc.Source("Only XLSX and CSV outputs are supported."), nameof(path));

        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".{Guid.NewGuid():N}.tmp");
        var created = false;
        long length;
        string digest;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                created = true;
                var budget = new TableBudget(cancellationToken);
                budget.AddRow(table.Columns);
                foreach (var row in table.Rows)
                {
                    if (row.Length != table.Columns.Length) throw new InvalidDataException(Loc.Source("Output row does not match the header width."));
                    budget.AddRow(row);
                }
                ValidateHeaders(table.Columns);
                var bounded = new EntryStream(null, _ => cancellationToken.ThrowIfCancellationRequested(), output, limit: limit);
                if (workbook) WriteWorkbook(bounded, table, sheet ?? "Sheet1", cancellationToken);
                else WriteCsv(bounded, table, cancellationToken);
                length = output.Length;
                output.Flush();
                output.Position = 0;
                using var hash = SHA256.Create();
                digest = BitConverter.ToString(hash.ComputeHash(output)).Replace("-", "").ToLowerInvariant();
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path);
            created = false;
            return (length, digest);
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
    }

    private static SpreadsheetTable WithHeaders(List<object?[]> rows)
    {
        if (rows.Count == 0) throw new InvalidDataException(Loc.Source("The spreadsheet has no header row."));
        var columns = Array.ConvertAll(rows[0], value => (value as string)?.Trim() ?? "");
        ValidateHeaders(columns);
        rows.RemoveAt(0);
        foreach (var row in rows)
            if (row.Length > columns.Length) throw new InvalidDataException(Loc.Source("A data row extends beyond the header row."));
        return new SpreadsheetTable(columns, rows);
    }

    private static void ValidateHeaders(string[] columns)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (columns.Length == 0) throw new InvalidDataException(Loc.Source("The spreadsheet has no header columns."));
        foreach (var column in columns)
            if (string.IsNullOrWhiteSpace(column) || !names.Add(column.Trim()))
                throw new InvalidDataException(Loc.Source("Header names must be nonempty and unique."));
    }

    private static object Number(string value)
    {
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) return integer;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            !double.IsInfinity(number) && !double.IsNaN(number)) return number;
        throw new InvalidDataException(Loc.Source("A numeric cell has an invalid value."));
    }

    private static string Scalar(object cell) => cell switch
    {
        bool boolean => boolean ? "TRUE" : "FALSE",
        double number when !double.IsInfinity(number) && !double.IsNaN(number) => number.ToString("R", CultureInfo.InvariantCulture),
        float number when !float.IsInfinity(number) && !float.IsNaN(number) => number.ToString("R", CultureInfo.InvariantCulture),
        byte or sbyte or short or ushort or int or uint or long or ulong or decimal => Convert.ToString(cell, CultureInfo.InvariantCulture)!,
        _ => throw new InvalidDataException(Loc.Source("Only blank, text, finite numbers and boolean cells are supported."))
    };

    private sealed class TableBudget(CancellationToken cancellationToken)
    {
        private int _rows;
        private int _cells;
        private int _textLength;
        internal (int Rows, int Cells, int Text) Totals => (_rows, _cells, _textLength);

        internal void AddRow(object?[] row)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_rows > MaxRows || row.Length > MaxColumns || (_cells += row.Length) > MaxCells)
                throw new InvalidDataException(Loc.Source("Spreadsheet exceeds the row, column or cell limit."));
            foreach (var cell in row)
                if (cell is string text) AddText(text);
        }

        internal void AddText(string text)
        {
            if (text.Length > MaxCellLength || (_textLength += text.Length) > MaxTextLength)
                throw new InvalidDataException(Loc.Source("Spreadsheet exceeds the cell length or retained text limit."));
        }
    }
}
