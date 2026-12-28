using System.Globalization;
using System.Text;

namespace RevitModelMcp.Core.Control;

/// <summary>
/// Prepares text from an AI app or a pack for a person who reads an approval.
/// The result is only shown. Approvals stay bound to the original text.
/// </summary>
internal static class DisplayText
{
    internal const int NameLength = 80;

    /// <summary>Text on one line. Line breaks and hidden characters are shown as escapes, and longer text ends with an ellipsis.</summary>
    internal static string Line(string? text, int maxLength = int.MaxValue)
    {
        if (text is null) return "";
        var builder = new StringBuilder(Math.Min(text.Length, maxLength) + 1);
        for (var index = 0; index < text.Length; index++)
        {
            var before = builder.Length;
            Append(builder, text, ref index, lineBreaks: false);
            if (builder.Length <= maxLength) continue;
            builder.Length = before;
            return builder.Append('…').ToString();
        }
        return builder.ToString();
    }

    /// <summary>Text that keeps its line breaks and tabs. Other hidden characters are shown as escapes.</summary>
    internal static string Block(string? text)
    {
        if (text is null) return "";
        var builder = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++) Append(builder, text, ref index, lineBreaks: true);
        return builder.ToString();
    }

    /// <summary>JSON text with \uXXXX escapes of readable characters shown as the characters. Quotes and backslashes stay escaped.</summary>
    internal static string Json(string? json)
    {
        if (json is null) return "";
        var builder = new StringBuilder(json.Length);
        for (var index = 0; index < json.Length; index++)
        {
            if (json[index] != '\\')
            {
                Append(builder, json, ref index, lineBreaks: true);
                continue;
            }
            if (ReadEscape(json, index) is char unit)
            {
                var character = char.IsHighSurrogate(unit) && ReadEscape(json, index + 6) is char low && char.IsLowSurrogate(low)
                    ? new string([unit, low]) : unit.ToString();
                if (unit is '"' or '\\' || IsHidden(character, 0)) builder.Append(json, index, 6 * character.Length);
                else builder.Append(character);
                index += 6 * character.Length - 1;
                continue;
            }
            builder.Append('\\');
            if (index + 1 < json.Length && json[index + 1] == '\\')
            {
                builder.Append('\\');
                index++;
            }
        }
        return builder.ToString();
    }

    /// <summary>JSON for a chat. Paths are cut to file names when path redaction is on.</summary>
    internal static string ChatJson(string json, bool redactPaths) =>
        Json(redactPaths ? Serialization.CommandResponseJsonSerializer.RedactJson(json) : json);

    /// <summary>Ascending years with neighbours joined, for example "2022-2024, 2026".</summary>
    internal static string Years(IReadOnlyList<int> years)
    {
        var builder = new StringBuilder();
        for (var first = 0; first < years.Count; first++)
        {
            var last = first;
            while (last + 1 < years.Count && years[last + 1] == years[last] + 1) last++;
            if (builder.Length != 0) builder.Append(", ");
            builder.Append(years[first].ToString(CultureInfo.InvariantCulture));
            if (last != first) builder.Append('-').Append(years[last].ToString(CultureInfo.InvariantCulture));
            first = last;
        }
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, string text, ref int index, bool lineBreaks)
    {
        var character = text[index];
        if (character is '\n' or '\r' or '\t')
        {
            // A single carriage return is not a line break in most text, so it is shown.
            if (lineBreaks && (character != '\r' || index + 1 < text.Length && text[index + 1] == '\n')) builder.Append(character);
            else builder.Append(character switch { '\n' => "\\n", '\r' => "\\r", _ => "\\t" });
            return;
        }
        var length = char.IsSurrogatePair(text, index) ? 2 : 1;
        if (!IsHidden(text, index)) builder.Append(text, index, length);
        else
            for (var unit = index; unit < index + length; unit++)
                builder.Append("\\u").Append(((int)text[unit]).ToString("X4", CultureInfo.InvariantCulture));
        index += length - 1;
    }

    private static char? ReadEscape(string json, int index) =>
        index + 6 <= json.Length && json[index] == '\\' && json[index + 1] == 'u' &&
        ushort.TryParse(json.Substring(index + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit)
            ? (char)unit : null;

    private static bool IsHidden(string text, int index) =>
        // Variation selectors and these letters have no visible shape of their own.
        text[index] is >= '\uFE00' and <= '\uFE0F' or >= '\u180B' and <= '\u180F' ||
        char.IsSurrogatePair(text, index) && char.ConvertToUtf32(text, index) is >= 0xE0100 and <= 0xE01EF ||
        text[index] is '\u034F' or '\u115F' or '\u1160' or '\u17B4' or '\u17B5' or '\u2800' or '\u3164' or '\uFFA0' ||
        CharUnicodeInfo.GetUnicodeCategory(text, index) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
