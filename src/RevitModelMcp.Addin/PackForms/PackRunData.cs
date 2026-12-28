using System.Globalization;
using System.IO;
using Autodesk.Revit.DB;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Spreadsheets;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.PackForms;

internal sealed class PackField(ToolFormBlock block)
{
    internal ToolFormBlock Block { get; } = block;
    internal PackStagedInput? Input { get; set; }
    internal string? InputPath { get; set; }
    internal string? RejectedName { get; set; }
    internal string? Error { get; set; }
    internal long[]? Elements { get; set; }
    internal object? Option { get; set; } = block.Default ?? block.Choices?.FirstOrDefault();
    private readonly string _scope = block.Kind == "elements" ? ScopeText(block.Category) : "";
    internal string Summary => Block.Kind switch
    {
        "file" => Path.GetFileName(InputPath) ?? Loc.T("No file selected"),
        "elements" => Elements is null ? _scope : Loc.N("{0:N0} selected", "{0:N0} selected", Elements.Length),
        _ => Option is bool enabled ? enabled ? Loc.T("On") : Loc.T("Off") : Convert.ToString(Option, CultureInfo.CurrentCulture) ?? ""
    };

    internal static string[] ExtensionsFor(ToolFormBlock block) => block.Extensions ?? [];

    private static string ScopeText(string? category) => category switch
    {
        null => Loc.T("All eligible elements in this model"),
        "OST_Doors" => Loc.T("All doors in this model"),
        _ => Loc.F("All {0} in this model", CategoryName(category))
    };

    /// <summary>The name of a category in the language of Revit, or its code when Revit has no name for it.</summary>
    private static string CategoryName(string category)
    {
        try
        {
            if (Enum.TryParse<BuiltInCategory>(category, out var code) && LabelUtils.GetLabelFor(code) is { Length: > 0 } name) return name;
        }
        catch (Exception exception)
        {
            PluginLog.Skipped($"category {category} display label", exception);
        }
        return category.StartsWith("OST_", StringComparison.Ordinal) ? category.Substring(4) : category;
    }
}

internal sealed class PackRunArguments(string json, PackRunInputs inputs, string? outputRoot = null)
{
    [ThreadStatic] internal static PackRunArguments? Active;
    internal static string RunRoot => PackRunDirectory.Root;
    internal string Json { get; } = json;
    internal PackRunInputs Inputs { get; } = inputs;
    internal PackRunArtifacts Artifacts { get; } = new(outputRoot);
    internal IReadOnlyList<ToolFormBlock> Form { get; set; } = [];
    internal IReadOnlyDictionary<string, long[]> Elements { get; set; } = new Dictionary<string, long[]>();

    internal static PackRunArguments Prepare(IReadOnlyList<PackField> fields, ToolDefinition tool, PackRunInputs inputs,
        string? outputRoot, CancellationToken cancellationToken)
    {
        var arguments = new Dictionary<string, string?>(StringComparer.Ordinal);
        var elements = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (field.Block.Kind == "elements" && field.Elements is not null)
                elements.Add(field.Block.Name, field.Elements);
            if (field.Block.Kind == "options" && field.Option is not null)
                arguments.Add(field.Block.Name, Convert.ToString(field.Option, CultureInfo.InvariantCulture));
            if (field.Input is not null)
            {
                try
                {
                    if (PackRunInputs.IsCurrent(field.InputPath!, field.Input.Sha256, cancellationToken)) continue;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
                throw new PackChangedInputException(field);
            }
        }
        var json = new ToolParameterForm(tool.Parameters).Validate(arguments);
        if ((long)System.Text.Encoding.UTF8.GetByteCount(CodeResultLimiter.ToJson(elements)) +
            System.Text.Encoding.UTF8.GetByteCount(json) > 64 * 1024)
            throw new InvalidDataException(Loc.Source("Too many elements were selected. Choose fewer elements."));
        return new PackRunArguments(json, inputs, outputRoot) { Form = tool.Form!, Elements = elements };
    }

    internal bool Matches(PackRunArguments preview) =>
        Json == preview.Json && PackRunInputs.Match(preview.Inputs.Hashes, Inputs.Hashes) &&
        Elements.Count == preview.Elements.Count &&
        Elements.All(field => preview.Elements.TryGetValue(field.Key, out var selected) && field.Value.SequenceEqual(selected));
}

internal sealed class PackChangedInputException(PackField field) : IOException(Loc.Source("The selected spreadsheet changed or is no longer available. Choose it again and preview again."))
{
    internal PackField Field { get; } = field;
}

internal sealed record PackRunRow(string Row, string Element, string Status, string Detail, IReadOnlyList<string>? Cells = null)
{
    public string StatusText => ShownStatus(Status);

    internal static string ShownStatus(string status) => status switch
    {
        "Accepted" => Loc.T("Accepted"),
        "Ready" => Loc.T("Ready"),
        "Skipped" => Loc.T("Skipped"),
        _ => status
    };
}

internal sealed record PackRunReceipt(int Checked, int Applied, int Skipped, string Action, string Heading,
    IReadOnlyList<PackRunRow> Rows, IReadOnlyList<PackPublishedArtifact> Files, string? OutputError, string? Detail,
    bool Committed, bool CanUndo, bool CountsAvailable = true, int Omitted = 0, IReadOnlyList<string>? Columns = null,
    bool ChangesMayRemain = false)
{
    internal static PackRunReceipt Read(ActionResultData data, bool preview, PackRunArguments arguments, CancellationToken cancellationToken)
    {
        var result = data.ResultArtifact is string artifact
            ? ReadArtifact(artifact)
            : data.ReturnValue as Dictionary<string, object?>;
        var omissions = data.SkippedCount.GetValueOrDefault();
        if (result?.TryGetValue("value", out var wrapped) == true && wrapped is Dictionary<string, object?> inner)
        {
            if (result.TryGetValue("skippedCount", out var count) && int.TryParse(Text(count), out var wrappedOmissions))
                omissions = Math.Max(omissions, wrappedOmissions);
            result = inner;
        }
        var committed = data.Committed == true;
        var canUndo = committed && data.UndoName is not null;
        var publication = preview ? new PackRunPublication([], null, 0) : arguments.Artifacts.Publish(arguments.Form, cancellationToken);
        if (result is null || !result.ContainsKey("checkedCount") || !result.ContainsKey("appliedCount") || !result.ContainsKey("skippedCount"))
        {
            if (preview) throw new InvalidDataException(Loc.Source("The tool did not return a preview receipt with checked, applied and skipped counts."));
            return new PackRunReceipt(0, 0, 0, Loc.T("Run tool"), committed ? Loc.T("Model changes applied") : Loc.T("Tool finished"), [], publication.Files,
                publication.Error, Loc.T("The tool did not provide row counts."), committed, canUndo, CountsAvailable: false,
                Omitted: (int)Math.Min(int.MaxValue, (long)omissions + publication.Omitted));
        }

        var checkedCount = Count("checkedCount");
        var applied = Count("appliedCount");
        var skipped = Count("skippedCount");
        if (applied > checkedCount || skipped > checkedCount - applied) throw new InvalidDataException(Loc.Source("The tool returned inconsistent row counts."));
        var columns = ReadColumns(result);
        var rows = result.TryGetValue("rows", out var values) && values is List<object?> sequence
            ? sequence.Select(value =>
            {
                if (value is not List<object?> cells || cells.Count != (columns?.Length ?? 4))
                    throw new InvalidDataException(Loc.Source("The tool returned an invalid receipt row."));
                if (columns is null) return new PackRunRow(Text(cells[0]), Text(cells[1]), Text(cells[2]), Text(cells[3]));
                var texts = cells.Select(Text).ToArray();
                var element = Array.FindIndex(columns, name => name.Equals("Element ID", StringComparison.OrdinalIgnoreCase));
                var status = Array.FindIndex(columns, name => name.Equals("Status", StringComparison.OrdinalIgnoreCase));
                if (status < 0 && texts.Length > 2) status = 2;
                var shown = texts.Select((text, index) =>
                    columns[index].Equals("Status", StringComparison.OrdinalIgnoreCase) ? PackRunRow.ShownStatus(text) : text).ToArray();
                return new PackRunRow(texts[0], element < 0 ? "" : texts[element], status < 0 ? "" : texts[status], texts[^1], shown);
            }).ToArray()
            : [];
        var omittedRows = Math.Max(0, checkedCount - rows.Length);
        if (result.TryGetValue("omittedCount", out var declaredOmissions) &&
            int.TryParse(Text(declaredOmissions), NumberStyles.None, CultureInfo.InvariantCulture, out var declaredCount))
            omittedRows = Math.Max(omittedRows, declaredCount);
        var omitted = (int)Math.Min(int.MaxValue, (long)omissions + omittedRows + publication.Omitted);
        var detail = omitted == 0 ? null : Loc.N("{0:N0} details or files omitted from this receipt.",
            "{0:N0} details or files omitted from this receipt.", omitted);
        return new PackRunReceipt(checkedCount, applied, skipped, Value("actionLabel") ?? Loc.T("Run tool"), Value("heading") ??
            (committed ? Loc.T("Model changes applied") : Loc.T("Tool finished")), rows, publication.Files, publication.Error, detail, committed, canUndo,
            Omitted: omitted, Columns: columns);

        int Count(string key)
        {
            if (!int.TryParse(Text(result[key]), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                throw new InvalidDataException(Loc.Source("The tool returned an invalid row count."));
            return count;
        }

        string? Value(string key) => result.TryGetValue(key, out var value) ? value as string : null;
    }

    private static string[]? ReadColumns(Dictionary<string, object?> result)
    {
        if (!result.TryGetValue("columns", out var value) || value is null) return null;
        if (value is not List<object?> { Count: >= 2 and <= 6 } names ||
            names.Any(name => name is not string text || string.IsNullOrWhiteSpace(text)))
            throw new InvalidDataException(Loc.Source("The tool returned invalid table columns."));
        return names.Select(name => (string)name!).ToArray();
    }

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    private static Dictionary<string, object?>? ReadArtifact(string artifact)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(artifact));
        using var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(stream,
            new System.Xml.XmlDictionaryReaderQuotas { MaxDepth = 10, MaxArrayLength = Spreadsheet.MaxRows, MaxStringContentLength = Spreadsheet.MaxCellLength * 4 });
        var root = System.Xml.Linq.XElement.Load(reader);
        return ReadValue(root) as Dictionary<string, object?>;
    }

    private static object? ReadValue(System.Xml.Linq.XElement node) => (string?)node.Attribute("type") switch
    {
        "object" => node.Elements().ToDictionary(element => (string?)element.Attribute("item") ?? element.Name.LocalName,
            ReadValue, StringComparer.Ordinal),
        "array" => node.Elements().Select(ReadValue).ToList(),
        "number" => long.TryParse(node.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)
            ? (object)integer : double.Parse(node.Value, NumberStyles.Float, CultureInfo.InvariantCulture),
        "boolean" => node.Value == "true",
        "null" => null,
        _ => node.Value
    };
}
