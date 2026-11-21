using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Spreadsheets;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.PackForms;

internal sealed class PackField(ToolFormBlock block)
{
    private readonly string _outputRunDirectory = "output-" + Guid.NewGuid().ToString("N");
    internal ToolFormBlock Block { get; } = block;
    internal PackInputFile? Input { get; set; }
    internal string? OutputFolder { get; set; }
    internal string OutputDirectory => Path.Combine(OutputFolder ?? PackRunArguments.RunRoot, _outputRunDirectory);
    internal string OutputName { get; } = block.Kind == "file" && block.Direction == "out"
        ? $"{SafeName(block.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}" + ExtensionsFor(block)[0] : "";
    internal long[]? Elements { get; set; }
    internal object? Option { get; set; } = block.Default ?? block.Choices?.FirstOrDefault();
    internal string Summary => Block.Kind switch
    {
        "file" when Block.Direction == "out" => OutputName,
        "file" => Input is null ? "No file selected" : Path.GetFileName(Input.Path),
        "elements" => Elements is null ? $"All {ScopeName(Block.Category)} in this model" : $"{Elements.Length:N0} selected",
        _ => Option is bool enabled ? enabled ? "On" : "Off" : Convert.ToString(Option, CultureInfo.CurrentCulture) ?? ""
    };

    internal static string[] ExtensionsFor(ToolFormBlock block)
    {
        var extensions = block.Extensions?.Select(extension => "." + extension.TrimStart('.').ToLowerInvariant())
            .Where(extension => extension is ".xlsx" or ".csv").Distinct().ToArray();
        return extensions is { Length: > 0 } ? extensions : block.Direction == "out" ? [".xlsx"] : [".xlsx", ".csv"];
    }

    private static string SafeName(string name) => new(name.Where(character => character is >= 'a' and <= 'z'
        or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-').Take(30).ToArray());

    private static string ScopeName(string? category) => category == "OST_Doors" ? "doors" :
        category is null ? "eligible elements" : category.StartsWith("OST_", StringComparison.Ordinal) ? category.Substring(4) : category;
}

internal sealed record PackInputFile(string Path, long Bytes, byte[] Digest, SpreadsheetTable Table)
{
    internal static PackInputFile Read(string path, CancellationToken cancellationToken)
    {
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var table = Spreadsheet.Read(input, System.IO.Path.GetExtension(path), cancellationToken);
        input.Position = 0;
        return new PackInputFile(path, input.Length, Hash(input, cancellationToken), table);
    }

    internal bool IsCurrent(CancellationToken cancellationToken)
    {
        using var input = File.Open(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return input.Length == Bytes && Hash(input, cancellationToken).SequenceEqual(Digest);
    }

    private static byte[] Hash(Stream input, CancellationToken cancellationToken)
    {
        using var hash = SHA256.Create();
        var buffer = new byte[32 * 1024];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.TransformBlock(buffer, 0, count, buffer, 0);
        }
        hash.TransformFinalBlock([], 0, 0);
        return hash.Hash!;
    }
}

internal sealed class PackRunArguments : IDisposable
{
    [ThreadStatic] internal static PackRunArguments? Active;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly string RunRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitModelMcp", "PackRuns");
    private readonly HashSet<string> _spillPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SpreadsheetTable> _inline = new(StringComparer.Ordinal);
    private string? _inputDirectory;
    internal string Json { get; private set; } = "{}";

    internal static PackRunArguments Prepare(IReadOnlyList<PackField> fields, string schema, CancellationToken cancellationToken)
    {
        var run = new PackRunArguments();
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        var files = new List<PackField>();
        try
        {
            long totalBytes = 0;
            long totalRows = 0;
            long totalCells = 0;
            long totalText = 0;
            foreach (var field in fields)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (field.Block.Kind == "elements" && field.Elements is not null)
                    arguments.Add(field.Block.Name, CodeResultLimiter.ToJson(field.Elements));
                else if (field.Block.Kind == "options" && field.Option is not null)
                    arguments.Add(field.Block.Name, field.Option);
                else if (field.Block.Kind == "file" && field.Block.Direction != "out")
                {
                    var input = field.Input ?? throw new InvalidOperationException("Choose each required spreadsheet first.");
                    if (!input.IsCurrent(cancellationToken))
                        throw new InvalidDataException("The spreadsheet changed. Choose it again and preview the changes.");
                    totalBytes += input.Bytes;
                    totalRows += input.Table.Rows.Count + 1;
                    Measure(input.Table.Columns);
                    foreach (var row in input.Table.Rows) Measure(row);
                    if (totalBytes > Spreadsheet.MaxFileBytes || totalRows > Spreadsheet.MaxRows || totalCells > Spreadsheet.MaxCells || totalText > Spreadsheet.MaxTextLength)
                        throw new InvalidDataException("The combined spreadsheets exceed the run's input limits.");
                    files.Add(field);
                }
            }

            // Reserve the spill argument for every input before substituting inline JSON.
            foreach (var field in files)
                arguments.Add(field.Block.Name + "Path", run.NewInputPath());
            foreach (var field in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = field.Block.Name;
                var path = (string)arguments[name + "Path"]!;
                var table = field.Input!.Table;
                var json = SpreadsheetJson.Write(table);
                if (Utf8.GetByteCount(json) < SpreadsheetJson.ArgumentBytes)
                {
                    arguments.Remove(name + "Path");
                    arguments.Add(name, json);
                    if (Utf8.GetByteCount(CodeResultLimiter.ToJson(arguments)) <= SpreadsheetJson.ArgumentBytes)
                    {
                        run._inline[json] = table;
                        continue;
                    }
                    arguments.Remove(name);
                    arguments.Add(name + "Path", path);
                }
                CreateManagedDirectory(run._inputDirectory!);
                using var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                run._spillPaths.Add(path);
                using var writer = new StreamWriter(stream, Utf8);
                writer.Write(json);
            }
            run.Json = CodeResultLimiter.ToJson(arguments);
            ToolArguments.Validate(schema, run.Json);
            return run;

            void Measure(object?[] row)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalCells += row.Length;
                foreach (var cell in row)
                    if (cell is string text) totalText += text.Length;
            }
        }
        catch
        {
            run.Dispose();
            throw;
        }
    }

    private string NewInputPath()
    {
        var directory = _inputDirectory ??= Path.Combine(RunRoot, "input-" + Guid.NewGuid().ToString("N"));
        return Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
    }

    internal static void CreateManagedDirectory(string directory)
    {
        var fullPath = Path.GetFullPath(directory);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType == DriveType.Network)
            throw new InvalidDataException("Use a local folder for this run.");
        var parts = new Stack<DirectoryInfo>();
        for (var part = new DirectoryInfo(fullPath); part is not null; part = part.Parent) parts.Push(part);
        foreach (var part in parts)
        {
            if (!part.Exists) part.Create();
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A run folder cannot use a link or junction.");
        }
    }

    internal static SpreadsheetTable ReadTable(string? inline, string? path)
    {
        if ((inline is null) == (path is null)) throw new ArgumentException("Supply exactly one run table argument.");
        var run = Active;
        if (inline is not null)
        {
            if (run is not null && run._inline.TryGetValue(inline, out var parsed)) return parsed;
            return SpreadsheetJson.Read(inline);
        }
        if (run is null || !run._spillPaths.Contains(path!) ||
            (File.GetAttributes(run._inputDirectory!) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(path!) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidOperationException("The table path is not an input file for this run.");
        using var stream = File.Open(path!, FileMode.Open, FileAccess.Read, FileShare.Read);
        return SpreadsheetJson.Read(stream);
    }

    public void Dispose()
    {
        foreach (var path in _spillPaths)
        {
            try { File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        if (_inputDirectory is null || !Directory.Exists(_inputDirectory)) return;
        try { Directory.Delete(_inputDirectory); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed record PackRunRow(string Row, string Element, string Status, string Detail);

internal sealed record PackRunReceipt(int Checked, int Applied, int Skipped, string Action, string Heading,
    IReadOnlyList<PackRunRow> Rows, IReadOnlyList<string> Files, string? OutputError, string? Detail, bool Committed, bool CanUndo, bool CountsAvailable = true)
{
    internal static PackRunReceipt Read(ActionResultData data, bool preview, IReadOnlyList<PackField> fields, CancellationToken cancellationToken)
    {
        var result = data.ResultArtifact is string artifact
            ? ReadArtifact(artifact)
            : data.ReturnValue as Dictionary<string, object?>;
        var warnings = data.SkippedCount is > 0 ? $"The script reported {data.SkippedCount:N0} additional omissions. See the activity pane for details." : null;
        if (result?.TryGetValue("value", out var wrapped) == true && wrapped is Dictionary<string, object?> inner)
        {
            if (result.TryGetValue("skippedCount", out var count)) warnings = $"The script reported {count} additional omissions.";
            result = inner;
        }
        var committed = data.Committed == true;
        var canUndo = committed && data.UndoName is not null;
        if (result is null || !result.ContainsKey("checkedCount") || !result.ContainsKey("appliedCount") || !result.ContainsKey("skippedCount"))
        {
            if (preview) throw new InvalidDataException("The tool did not return a preview receipt with checked, applied and skipped counts.");
            return new PackRunReceipt(0, 0, 0, "Run tool", committed ? "Model changes applied" : "Tool finished", [], [],
                fields.Any(field => field.Block is { Kind: "file", Direction: "out" }) ? "The tool did not return an output table." : null,
                "The tool did not provide row counts.", committed, canUndo, CountsAvailable: false);
        }

        var checkedCount = Count("checkedCount");
        var applied = Count("appliedCount");
        var skipped = Count("skippedCount");
        if (applied > checkedCount || skipped > checkedCount - applied) throw new InvalidDataException("The tool returned inconsistent row counts.");
        var rows = result.TryGetValue("rows", out var values) && values is List<object?> sequence
            ? sequence.Select(value =>
            {
                if (value is not List<object?> { Count: 4 } cells) throw new InvalidDataException("The tool returned an invalid receipt row.");
                return new PackRunRow(Text(cells[0]), Text(cells[1]), Text(cells[2]), Text(cells[3]));
            }).ToArray()
            : [];
        var files = new List<string>();
        string? outputError = null;
        if (!preview)
        {
            var output = result.TryGetValue("files", out var returned) ? returned as Dictionary<string, object?> : null;
            foreach (var field in fields.Where(field => field.Block is { Kind: "file", Direction: "out" }))
            {
                if (output is null || !output.TryGetValue(field.Block.Name, out var value))
                {
                    outputError = "The tool did not return a declared output table.";
                    continue;
                }
                if (value is null) continue;
                try
                {
                    if (value is not Dictionary<string, object?> table || !table.TryGetValue("columns", out var columns) ||
                        columns is not List<object?> headers || !table.TryGetValue("rows", out var dataRows) || dataRows is not List<object?> records)
                        throw new InvalidDataException("The tool returned an invalid output table.");
                    PackRunArguments.CreateManagedDirectory(field.OutputDirectory);
                    var path = Path.Combine(field.OutputDirectory, field.OutputName);
                    Spreadsheet.WriteNew(path, new SpreadsheetTable(headers.Select(Text).ToArray(), records.Select(record =>
                        record is List<object?> cells ? cells.ToArray() : throw new InvalidDataException("The tool returned an invalid output row.")).ToArray()), cancellationToken);
                    files.Add(path);
                }
                catch (OperationCanceledException)
                {
                    outputError = "File publication stopped. The model outcome above is unchanged.";
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    outputError = "The output file was not written. Check the destination, file format and size limits.";
                }
            }
        }
        return new PackRunReceipt(checkedCount, applied, skipped, Value("actionLabel") ?? "Run tool", Value("heading") ??
            (committed ? "Model changes applied" : "Tool finished"), rows, files, outputError, warnings, committed, canUndo);

        int Count(string key)
        {
            if (!int.TryParse(Text(result[key]), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                throw new InvalidDataException("The tool returned an invalid row count.");
            return count;
        }

        string? Value(string key) => result.TryGetValue(key, out var value) ? value as string : null;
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
