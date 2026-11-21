using System.Globalization;
using System.Text;

namespace RevitModelMcp.Core.Spreadsheets;

public static partial class Spreadsheet
{
    private static SpreadsheetTable ReadCsv(Stream input, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(true, true), false, 4096, true);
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
                if (character is ',' or '\r' or '\n')
                {
                    FinishCell();
                    if (character == ',') continue;
                    if (character == '\r' && reader.Peek() == '\n') reader.Read();
                    FinishRow();
                }
                else if (closed || character == '"' && hasField)
                    throw new InvalidDataException("CSV quoting is invalid.");
                else if (character == '"') quoted = hasField = true;
                else Append(character);
            }
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("CSV must be valid UTF-8.", exception);
        }
        if (quoted && !closed) throw new InvalidDataException("CSV contains an unclosed quoted field.");
        if (hasField || row.Count != 0)
        {
            FinishCell();
            FinishRow();
        }
        return WithHeaders(rows);

        void Append(char value)
        {
            if (cell.Length == MaxCellLength) throw new InvalidDataException("CSV exceeds the cell length limit.");
            hasField = true;
            cell.Append(value);
        }

        void FinishCell()
        {
            if (row.Count == MaxColumns) throw new InvalidDataException("CSV exceeds the column limit.");
            var text = cell.ToString();
            row.Add(rows.Count == 0 || quoted ? text : CsvValue(text));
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

    private static object? CsvValue(string value)
    {
        if (value.Length == 0) return null;
        if (bool.TryParse(value, out var boolean)) return boolean;
        if (value.Length > 1 && value[0] == '0' && char.IsDigit(value[1])) return value;
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)) return integer;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            !double.IsInfinity(number) && !double.IsNaN(number)) return number;
        return value;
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
