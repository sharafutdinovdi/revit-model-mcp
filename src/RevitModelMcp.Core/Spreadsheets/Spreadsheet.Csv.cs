using System.Globalization;
using System.Text;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Spreadsheets;

public static partial class Spreadsheet
{
    private static SpreadsheetTable ReadCsv(Stream input, bool inferValues, CancellationToken cancellationToken)
    {
        var start = input.Position;
        var first = input.ReadByte();
        var second = input.ReadByte();
        var encoding = (first, second) switch
        {
            (0xFF, 0xFE) => new UnicodeEncoding(false, false, true),
            (0xFE, 0xFF) => new UnicodeEncoding(true, false, true),
            _ => (Encoding)new UTF8Encoding(true, true)
        };
        if (encoding is UTF8Encoding) input.Position = start;
        var dataStart = input.Position;
        char separator;
        try
        {
            using var headerReader = new StreamReader(input, encoding, false, 4096, true);
            separator = CsvSeparator(headerReader, cancellationToken);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException(Loc.Source("Save the CSV as UTF-8 or UTF-16 and choose it again."), exception);
        }
        input.Position = dataStart;
        using var reader = new StreamReader(input, encoding, false, 4096, true);
        var budget = new TableBudget(cancellationToken);
        var rows = new List<object?[]>();
        var row = new List<object?>();
        var cell = new StringBuilder();
        var quoted = false;
        var closed = false;
        var hasField = false;
        try
        {
            while (reader.Read() is var next && next >= 0)
            {
                var character = (char)next;
                if (quoted && !closed)
                {
                    if (character == '"')
                    {
                        if (reader.Peek() == '"')
                        {
                            reader.Read();
                            Append('"');
                        }
                        else closed = true;
                    }
                    else Append(character);
                    continue;
                }
                if (character == '\0') throw new InvalidDataException(Loc.Source("This is not a text CSV file. Save it as CSV and choose it again."));
                if (character == separator || character is '\r' or '\n')
                {
                    FinishCell();
                    if (character == separator) continue;
                    if (character == '\r' && reader.Peek() == '\n') reader.Read();
                    FinishRow();
                }
                else if (closed || character == '"' && hasField)
                    throw new InvalidDataException(Loc.Source("CSV quoting is invalid."));
                else if (character == '"') quoted = hasField = true;
                else Append(character);
            }
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException(Loc.Source("Save the CSV as UTF-8 or UTF-16 and choose it again."), exception);
        }
        if (quoted && !closed) throw new InvalidDataException(Loc.Source("CSV contains an unclosed quoted field."));
        if (hasField || row.Count != 0)
        {
            FinishCell();
            FinishRow();
        }
        return WithHeaders(rows) with { ReadBudget = budget.Totals };

        void Append(char value)
        {
            if (value == '\0') throw new InvalidDataException(Loc.Source("This is not a text CSV file. Save it as CSV and choose it again."));
            if (cell.Length == MaxCellLength) throw new InvalidDataException(Loc.Source("CSV exceeds the cell length limit."));
            hasField = true;
            cell.Append(value);
        }

        void FinishCell()
        {
            if (row.Count == MaxColumns) throw new InvalidDataException(Loc.Source("CSV exceeds the column limit."));
            var text = cell.ToString();
            row.Add(rows.Count == 0 || quoted || !inferValues ? text : CsvValue(text));
            cell.Clear();
            quoted = closed = hasField = false;
        }

        void FinishRow()
        {
            var values = row.ToArray();
            budget.AddRow(values);
            rows.Add(values);
            row.Clear();
        }
    }

    private static char CsvSeparator(StreamReader reader, CancellationToken token)
    {
        var quoted = false;
        var commas = 0;
        var semicolons = 0;
        var tabs = 0;
        var length = 0;
        while (reader.Read() is var next && next >= 0)
        {
            if (++length > MaxColumns * (2 * MaxCellLength + 3))
                throw new InvalidDataException(Loc.Source("The CSV header is too large."));
            if ((length & 4095) == 0) token.ThrowIfCancellationRequested();
            if (next == '"') quoted = !quoted;
            if (quoted) continue;
            if (next is '\r' or '\n') break;
            if (next == ',') commas++;
            if (next == ';') semicolons++;
            if (next == '\t') tabs++;
        }
        return tabs > commas && tabs > semicolons ? '\t' : semicolons > commas ? ';' : ',';
    }

    private static object? CsvValue(string value)
    {
        if (value.Length == 0) return null;
        if (bool.TryParse(value, out var boolean)) return boolean;
        if (value.Length > 1 && value[0] == '0' && char.IsDigit(value[1])) return value;
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)) return integer;
        if (TryCsvNumber(value, out var number)) return number;
        return value;
    }

    internal static bool TryCsvNumber(string value, out double number)
    {
        if (value.IndexOf(',') >= 0 && value.IndexOf('.') < 0) value = value.Replace(',', '.');
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
               !double.IsInfinity(number) && !double.IsNaN(number);
    }

    private static void WriteCsv(Stream output, SpreadsheetTable table, CancellationToken cancellationToken)
    {
        using var writer = new StreamWriter(output, new UTF8Encoding(true, true), 4096, true) { NewLine = "\r\n" };
        WriteRow(table.Columns);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteRow(row);
        }

        void WriteRow(object?[] row)
        {
            for (var index = 0; index < row.Length; index++)
            {
                if (index != 0) writer.Write(',');
                if (row[index] is null) continue;
                if (row[index] is not string text)
                {
                    writer.Write(Scalar(row[index]!));
                    continue;
                }
                writer.Write('"');
                if (text.Length != 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r') writer.Write('\'');
                foreach (var character in text)
                {
                    if (character == '"') writer.Write('"');
                    writer.Write(character);
                }
                writer.Write('"');
            }
            writer.WriteLine();
        }
    }
}
