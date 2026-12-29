using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitModelMcp.Core.Diagnostics;

/// <summary>Builds the lines of the add-in log. The time stays first and the process stays as "pid N": the server reads both over SSH.</summary>
internal static class LogLine
{
    private const int MaximumMessageLength = 2000;
    private const int MaximumDetailsLength = 16_000;

    /// <summary>A Revit Server or cloud address. Web addresses stay in the log.</summary>
    private const string ServerPath =
        @"(?:Autodesk Docs|Autodesk Forma|BIM 360(?: \w+)?)://|(?<![A-Za-z])(?!https?://)[A-Za-z][A-Za-z0-9+.-]*://";

    private const string NotNextPath =
        @"(?!(?<![A-Za-z])[A-Za-z]:[\\/]|(?<=[\s""'(\[,;=])(?:\\\\|//)[^\\/\s]|" + ServerPath + ")";

    /// <summary>A path starts with a drive, a network share or a server address. It ends at its last separator before a character that no path contains.</summary>
    private static readonly Regex Folders = new(
        @"(?:(?<![A-Za-z])[A-Za-z]:[\\/]|\\\\|(?<!:)//|" + ServerPath + ")" +
        $@"(?:(?:{NotNextPath}[^""\r\n<>|])*{NotNextPath}[\\/])?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Prefix(string? revitVersion, int processId)
    {
        var year = revitVersion is { Length: 4 } ? $"R{revitVersion[2..]} " : string.Empty;
        return $"{year}pid {processId.ToString(CultureInfo.InvariantCulture)}";
    }

    public static string Format(DateTimeOffset time, string level, string prefix, string message, bool redactPaths) =>
        $"{time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} [{level}] {prefix} | " +
        Clean(redactPaths ? RedactFolders(message) : message, MaximumMessageLength);

    /// <summary>Formats the full exception as indented lines under one debug line.</summary>
    public static string FormatDetails(DateTimeOffset time, string prefix, Exception exception, bool redactPaths)
    {
        var text = redactPaths ? RedactFolders(exception.ToString()) : exception.ToString();
        if (text.Length > MaximumDetailsLength) text = text[..MaximumDetailsLength] + "...";
        var lines = text.Split(['\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => "    " + Clean(line.Trim(), MaximumMessageLength));
        return Format(time, "DBG", prefix, "Details of the line above:", redactPaths) +
            Environment.NewLine + string.Join(Environment.NewLine, lines);
    }

    /// <summary>One line that names the reason of an exception.</summary>
    public static string Reason(Exception exception) => $"{exception.GetType().Name}: {exception.Message}";

    /// <summary>Leaves only file names. A sentence after a path can lose words up to its last slash.</summary>
    public static string RedactFolders(string text) => Folders.Replace(text, string.Empty);

    private static string Clean(string text, int maximumLength)
    {
        var builder = new StringBuilder(Math.Min(text.Length, maximumLength) + 3);
        foreach (var character in text)
        {
            if (builder.Length >= maximumLength) return builder.Append("...").ToString();
            if (character == '\r') builder.Append("\\r");
            else if (character == '\n') builder.Append("\\n");
            else builder.Append(char.IsControl(character) || character is '\u2028' or '\u2029' ? ' ' : character);
        }
        return builder.ToString();
    }
}
