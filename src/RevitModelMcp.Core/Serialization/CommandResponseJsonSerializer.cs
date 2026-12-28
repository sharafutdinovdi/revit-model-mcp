using System.Diagnostics;
using System.Globalization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Serialization;

public static class CommandResponseJsonSerializer
{
    private static class ResponseSerializer<T>
    {
        internal static readonly DataContractJsonSerializer Instance = new(
            typeof(CommandResponse<T>),
            new DataContractJsonSerializerSettings
            {
                UseSimpleDictionaryFormat = true,
                EmitTypeInformation = System.Runtime.Serialization.EmitTypeInformation.Never
            });
    }

    private static readonly HashSet<string> ScriptCommands = ["execute-code", "run-tool", "compile-code"];

    /// <summary>Redacts the first answer of code and tool commands too. Other commands are redacted only when they are stored.</summary>
    public static string RedactForDelivery(string command, string json) =>
        (ScriptCommands.Contains(command) || command is "get-tool" or "save-tool") &&
        Environment.GetEnvironmentVariable("REVIT_MCP_REDACT_PATHS") == "1" ? RedactPaths(json) : json;

    /// <summary>Redacts every string and key of one JSON value.</summary>
    public static string RedactJson(string json)
    {
        var root = Load(json);
        var changed = RedactKeys(root);
        foreach (var element in Strings(root))
        {
            var redacted = RedactText(element.Value);
            if (redacted == element.Value) continue;
            element.Value = redacted;
            changed = true;
        }
        return changed ? Save(root) : json;
    }

    /// <summary>Redacts a response. For script commands, redactedFields names the compared fields that lost their original text.</summary>
    public static string RedactPaths(string json)
    {
        var root = Load(json);
        var data = root.Element("data");
        var isScript = ScriptCommands.Contains((string?)root.Element("command") ?? "");
        var fields = new List<string>();
        var tool = root.Element("data")?.Element("tool");
        var tools = root.Element("data")?.Element("tools");
        if (isScript)
        {
            foreach (var field in new[] { root.Element("error"), data?.Element("returnValue"), data?.Element("errors") })
            {
                if (field is null) continue;
                if (RedactKeys(field) | Strings(field).Any(element => RedactText(element.Value) != element.Value))
                    fields.Add(field.Name.LocalName);
            }
        }
        RedactKeys(root);
        if (isScript && data?.Element("resultArtifact") is { } artifact && (string?)artifact.Attribute("type") == "string")
        {
            var original = artifact.Value;
            try
            {
                artifact.Value = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    RedactJson(Encoding.UTF8.GetString(Convert.FromBase64String(original)))));
            }
            catch (Exception exception) when (exception is FormatException or System.Xml.XmlException)
            {
                artifact.Value = string.Empty;
            }
            if (artifact.Value != original && !fields.Contains("returnValue")) fields.Add("returnValue");
        }
        foreach (var element in Strings(root))
        {
            var name = (string?)element.Attribute("item") ?? element.Name.LocalName;
            if (name is "code" or "parameters" or "description" &&
                (tool is not null && element.Parent == tool || tools is not null && element.Parent?.Parent == tools)) continue;
            element.Value = RedactText(element.Value);
        }
        if (fields.Count > 0)
        {
            // A response is redacted again when it is stored, so earlier marks stay.
            var marks = root.Element("redactedFields");
            fields.AddRange(marks?.Elements().Select(item => item.Value) ?? []);
            marks?.Remove();
            root.Add(new System.Xml.Linq.XElement("redactedFields", new System.Xml.Linq.XAttribute("type", "array"),
                fields.Distinct().Select(field => new System.Xml.Linq.XElement("item", new System.Xml.Linq.XAttribute("type", "string"), field))));
        }
        return Save(root);
    }

    private static System.Xml.Linq.XElement Load(string json)
    {
        using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), System.Xml.XmlDictionaryReaderQuotas.Max);
        return System.Xml.Linq.XElement.Load(reader);
    }

    private static IEnumerable<System.Xml.Linq.XElement> Strings(System.Xml.Linq.XElement root) =>
        root.DescendantsAndSelf().Where(element => (string?)element.Attribute("type") == "string").ToList();

    /// <summary>JSON keys that are not XML names are stored in the item attribute.</summary>
    private static bool RedactKeys(System.Xml.Linq.XElement root)
    {
        var changed = false;
        foreach (var parent in root.DescendantsAndSelf())
        {
            HashSet<string>? occupied = null;
            Dictionary<string, int>? suffixes = null;
            foreach (var element in parent.Elements())
            {
                if (element.Attribute("item") is not { } key) continue;
                var redacted = RedactText(key.Value);
                if (redacted == key.Value) continue;
                occupied ??= [.. parent.Elements().Select(other => (string?)other.Attribute("item") ?? other.Name.LocalName)];
                suffixes ??= [];
                var unique = redacted;
                if (!occupied.Add(unique))
                {
                    if (!suffixes.TryGetValue(redacted, out var number)) number = 2;
                    while (!occupied.Add(unique = $"{redacted} ({number})")) number++;
                    suffixes[redacted] = number + 1;
                }
                key.Value = unique;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>The start of another absolute path or a URL.</summary>
    private const string NextStart =
        @"(?<![A-Za-z])[A-Za-z]:[\\/]|(?<=[\s""'(\[,;=])\\\\[^\\/\s]|RSN://|(?<![A-Za-z])[A-Za-z][A-Za-z0-9+.-]{1,20}://";

    /// <summary>A file name with a common extension before a semicolon or a closing quote. The text after it is a message, not a folder.</summary>
    private const string FileEnd =
        @"(?i:(?<=\.(?:cs|md))|(?<=\.(?:rvt|rfa|rte|rft|nwc|nwd|nwf|ifc|dwg|dxf|dgn|dwf|sat|skp|rcp|rcs|pdf|csv|xls|doc|txt|log|xml|png|jpg|bmp|zip|bak|tmp|dll|exe|msi))" +
        @"|(?<=\.(?:json|xlsx|xlsm|docx|dwfx|html|jpeg|tiff))|(?<=\.addin))(?:;|'(?!\w))";

    private const string PathEnd = "(?:" + NextStart + "|" + FileEnd + ")";

    /// <summary>In a path with backslashes, 1/2 is a count in the message.</summary>
    private const string Fraction = "(?<=[0-9])/(?=[0-9])";

    /// <summary>
    /// A path inside other text. A folder can contain a comma, a semicolon or an apostrophe, so the path goes on while a separator follows.
    /// Unclear text is taken as a folder, because hiding too much is safer than showing a folder name.
    /// A run of separators can start a path only at its beginning, which keeps the time linear.
    /// </summary>
    private static readonly Regex PathInText = new(
        @"(?:(?:\\\\[?.]\\)?(?<![A-Za-z])[A-Za-z]:\\|(?<!\\)(?<![\\/]{2})\\\\)" + PathBody(Fraction) +
        "|(?:(?<![A-Za-z])[A-Za-z]:/|RSN://)" + PathBody("(?!)"));

    private static string PathBody(string plainSlash) =>
        $@"(?>[\\/]*)(?:(?:(?:(?!{PathEnd})(?:[^"":\r\n<>|\\/]|{plainSlash}))+(?:(?!{PathEnd}|{plainSlash})[\\/])+)+" +
        $@"(?:(?!{PathEnd})[^""':\r\n,;<>|\\/])*|(?:(?!{PathEnd})[^""':\r\n,;<>|\\/])+)";

    private static string RedactText(string text) => PathInText.Replace(text, path => FileName(path.Value));

    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    private static string Save(System.Xml.Linq.XElement root)
    {
        foreach (var element in root.DescendantsAndSelf().Where(element => (string?)element.Attribute("type") == "null"))
            element.RemoveNodes();
        using var output = new MemoryStream();
        using (var writer = JsonReaderWriterFactory.CreateJsonWriter(output, Encoding.UTF8, false)) root.WriteTo(writer);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    // DataContractJsonSerializer writes non-finite doubles as bare NaN, INF and -INF tokens, which are not JSON.
    // Only tokens outside string literals are replaced, so genuine strings keep their text.
    private static string ReplaceNonFiniteNumbers(string json)
    {
        StringBuilder? builder = null;
        var copied = 0;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (c == '"')
            {
                for (i++; i < json.Length && json[i] != '"'; i++)
                    if (json[i] == '\\') i++;
                continue;
            }
            var start = i;
            var length = 0;
            if (c == 'N' && string.CompareOrdinal(json, i, "NaN", 0, 3) == 0) length = 3;
            else if (c == 'I' && string.CompareOrdinal(json, i, "INF", 0, 3) == 0) length = 3;
            else if (c == '-' && string.CompareOrdinal(json, i, "-INF", 0, 4) == 0) length = 4;
            else if (c == 'I' && string.CompareOrdinal(json, i, "Infinity", 0, 8) == 0) length = 8;
            else if (c == '-' && string.CompareOrdinal(json, i, "-Infinity", 0, 9) == 0) length = 9;
            if (length == 0) continue;
            builder ??= new StringBuilder(json.Length);
            builder.Append(json, copied, start - copied).Append("null");
            i += length - 1;
            copied = i + 1;
        }
        if (builder is null) return json;
        return builder.Append(json, copied, json.Length - copied).ToString();
    }

    public static string Serialize<T>(CommandResponse<T> response)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }
        if (response is CommandResponse<ActionResultData>
            { Command: "execute-code" or "run-tool", Success: true, Data.ResultCompleteness.Truncated: true } execution)
        {
            execution.Partial = true;
            execution.Skipped ??= [];
            if (!execution.Skipped.Any(item => item.What == "returnValue"))
            {
                execution.Skipped.Add(new SkippedRead
                {
                    What = "returnValue",
                    Reason = "Inline result truncated: " + string.Join(", ", execution.Data!.ResultCompleteness!.Reasons)
                });
                execution.SkippedCount = (execution.SkippedCount ?? 0) + 1;
            }
        }
        if (response is CommandResponse<ActionResultData>
            { Command: "execute-code" or "run-tool", Success: true, Data.LogOmittedCount: > 0 } logged)
        {
            logged.Partial = true;
            logged.Skipped ??= [];
            if (!logged.Skipped.Any(item => item.What == "log"))
            {
                logged.Skipped.Add(new SkippedRead
                {
                    What = "log",
                    Reason = ScriptLog.TruncationReason(logged.Data!.LogOmittedCount, logged.Data.Log?.Count ?? 0)
                });
                logged.SkippedCount = (logged.SkippedCount ?? 0) + 1;
            }
        }
        if (response is CommandResponse<ActionResultData> { Command: "process-models", Data.Models: { } processed } batch)
        {
            for (var index = 0; index < processed.Count; index++)
            {
                if (processed[index].Code is not { LogOmittedCount: > 0 } code) continue;
                if (processed[index].Status != "done") continue;
                code.Partial = true;
                code.Skipped ??= [];
                var reason = ScriptLog.TruncationReason(code.LogOmittedCount, code.Log.Count);
                if (!code.Skipped.Any(item => item.What == "log"))
                {
                    code.Skipped.Add(new SkippedRead { What = "log", Reason = reason });
                    code.SkippedCount++;
                }
                if (batch.Success) batch.Partial = true;
                batch.Skipped ??= [];
                var what = $"models[{index}].code.log";
                if (!batch.Skipped.Any(item => item.What == what))
                {
                    batch.Skipped.Add(new SkippedRead { What = what, Reason = reason });
                    batch.SkippedCount = (batch.SkippedCount ?? 0) + 1;
                }
            }
        }

        using var stream = new MemoryStream();
        ResponseSerializer<T>.Instance.WriteObject(stream, response);
        var json = ReplaceNonFiniteNumbers(Encoding.UTF8.GetString(stream.ToArray()));
        if (response is CommandResponse<ActionResultData> { Command: "execute-code" or "run-tool", Data: { } action })
        {
            const string dataStart = "\"data\":{";
            var index = json.IndexOf(dataStart, StringComparison.Ordinal);
            if (index >= 0)
                json = json.Insert(index + dataStart.Length,
                    "\"returnValue\":" + CodeResultLimiter.ToJson(action.ReturnValue) +
                    (json[index + dataStart.Length] == '}' ? string.Empty : ","));
        }
        if (response is CommandResponse<ActionResultData> { Command: "process-models", Data.Models: { } models })
        {
            foreach (var model in models)
            {
                if (model.Code is not { } code) continue;
                json = json.Replace("\"returnValue\":\"" + code.ReturnValueMarker + "\"",
                    "\"returnValue\":" + CodeResultLimiter.ToJson(code.ReturnValue));
            }
        }
        return json;
    }
}

public static class CommandResponseJsonFile
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);

    public static string CreatePath(string directory, DateTime localTime, string command, string? correlationId = null)
    {
        var timestamp = localTime.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        var safeCommand = new string(command.Where(character =>
            char.IsLetterOrDigit(character) || character is '-' or '_').ToArray());
        if (string.IsNullOrWhiteSpace(safeCommand)) safeCommand = "invalid";
        if (!string.IsNullOrEmpty(correlationId))
            return Path.Combine(directory, $"response_{timestamp}_{safeCommand}_{Uri.EscapeDataString(correlationId)}.json");

        var suffix = string.Empty;
        var counter = 0;
        string path;
        do
        {
            path = Path.Combine(directory, $"response_{timestamp}_{safeCommand}{suffix}.json");
            suffix = $"_{++counter:00}";
        }
        while (File.Exists(path));
        return path;
    }

    public static void Execute(string path, string command, Action<Stopwatch> operation, string? correlationId = null)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            operation(stopwatch);
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            Write(
                path,
                CommandResponse<object>.Fail(
                    command,
                    $"Failed to execute the command: {exception}",
                    stopwatch.ElapsedMilliseconds,
                    correlationId));
        }
    }

    public static void Write<T>(string path, CommandResponse<T> response) =>
        WriteContent(path, CommandResponseJsonSerializer.Serialize(response));

    public static void WriteContent(string path, string content)
    {
        var directory = Path.GetDirectoryName(path)
                        ?? throw new InvalidOperationException("No directory was specified for the response file.");
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, content, Utf8WithoutBom);
            const int maximumAttempts = 10;
            for (var attempt = 1; attempt <= maximumAttempts; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                        File.Replace(temporaryPath, path, destinationBackupFileName: null);
                    else
                        File.Move(temporaryPath, path);
                    break;
                }
                catch (Exception exception) when (attempt < maximumAttempts && exception is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(attempt);
                }
            }
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }
}
