using System.Text;

namespace RevitModelMcp.Core.Export;

/// <summary>Parses an RFC 4180 CSV document and neutralizes spreadsheet formula injection in each field.</summary>
public static class CsvSanitizer
{
    public static string Neutralize(string csv, char delimiter = ',')
    {
        var output = new StringBuilder(csv.Length + 16);
        var field = new StringBuilder();
        var quoted = false;
        var inQuotes = false;
        var rowStart = true;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < csv.Length && csv[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else field.Append(c);
                continue;
            }
            if (c == '"' && field.Length == 0 && !quoted) { inQuotes = true; quoted = true; rowStart = false; }
            else if (c == delimiter) { Flush(output, field, quoted, delimiter, true); quoted = false; rowStart = false; }
            else if (c == '\r' || c == '\n')
            {
                Flush(output, field, quoted, delimiter, false);
                quoted = false;
                if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') { i++; output.Append("\r\n"); }
                else output.Append(c);
                rowStart = true;
            }
            else { field.Append(c); rowStart = false; }
        }
        if (!rowStart) Flush(output, field, quoted, delimiter, false);
        return output.ToString();
    }

    public static string NeutralizeField(string value)
    {
        if (value.Length == 0) return value;
        var trimmed = value.TrimStart(' ');
        if (trimmed.Length == 0) return value;
        var first = trimmed[0];
        if (first is '=' or '@' or '\t' or '\r') return "'" + value;
        if (first is '+' or '-' && !IsPlainNumber(trimmed.TrimEnd())) return "'" + value;
        return value;
    }

    private static bool IsPlainNumber(string value)
    {
        var i = 0;
        if (value[i] is '+' or '-') i++;
        var digits = 0;
        while (i < value.Length && char.IsAsciiDigit(value[i])) { i++; digits++; }
        if (digits == 0) return false;
        if (i == value.Length) return true;
        if (value[i] is not ('.' or ',')) return false;
        i++;
        var fraction = 0;
        while (i < value.Length && char.IsAsciiDigit(value[i])) { i++; fraction++; }
        return fraction > 0 && i == value.Length;
    }

    private static void Flush(StringBuilder output, StringBuilder field, bool wasQuoted, char delimiter, bool append)
    {
        var value = NeutralizeField(field.ToString());
        field.Clear();
        var needsQuotes = wasQuoted || value.IndexOfAny(['"', '\r', '\n', delimiter]) >= 0;
        if (needsQuotes) output.Append('"').Append(value.Replace("\"", "\"\"")).Append('"');
        else output.Append(value);
        if (append) output.Append(delimiter);
    }
}
