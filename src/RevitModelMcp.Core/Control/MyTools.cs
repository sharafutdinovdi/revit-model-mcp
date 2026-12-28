using System.Globalization;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Control;

[DataContract]
internal sealed record ToolDefinition
{
    [DataMember(Name = "name")] public string Name { get; init; } = "";
    [DataMember(Name = "description")] public string Description { get; init; } = "";
    [DataMember(Name = "parameters")] public string Parameters { get; init; } = "";
    [DataMember(Name = "code")] public string Code { get; init; } = "";
    [DataMember(Name = "mode")] public string Mode { get; init; } = "action";
    [DataMember(Name = "testedRevitYears")] public int[] TestedRevitYears { get; init; } = [];
    [DataMember(Name = "created")] public string Created { get; init; } = "";
    [DataMember(Name = "author")] public string Author { get; init; } = "";
    [DataMember(Name = "revision")] public string Revision { get; init; } = "";
    [DataMember(Name = "replacedRevision")] public string ReplacedRevision { get; init; } = "";
    [DataMember(Name = "pack", EmitDefaultValue = false)] public PackManifest? Pack { get; init; }
    [DataMember(Name = "form", EmitDefaultValue = false)] public ToolFormBlock[]? Form { get; init; }
    [DataMember(Name = "packTransaction", EmitDefaultValue = false)] public string? PackTransaction { get; init; }
    [DataMember(Name = "tests", EmitDefaultValue = false)] public string? Tests { get; init; }

    public static string Normalize(string source) => source.Replace("\r\n", "\n").Replace('\r', '\n').Trim() + "\n";
    public static string Hash(string source) => CodeSource.CodeHash(Normalize(source));

    public void Validate() => Validate(rejectTitleLineSeparators: true);

    internal void Validate(bool rejectTitleLineSeparators)
    {
        RejectFormat(Name);
        RejectFormat(Description);
        RejectFormat(Code);
        ToolStore.ValidateName(Name);
        if (string.IsNullOrWhiteSpace(Description) || Description.Length > 4000)
            throw new ArgumentException(Loc.Source("description must contain 1 to 4000 characters."));
        if (Mode is not ("read" or "action")) throw new ArgumentException(Loc.Source("mode must be read or action."));
        if (string.IsNullOrWhiteSpace(Code) || Encoding.UTF8.GetByteCount(Code) > ToolStore.MaxSourceBytes)
            throw new ArgumentException(Loc.Source("source must contain 1 to 256 KB of UTF-8 text."));
        if (TestedRevitYears is null || TestedRevitYears.Any(year => year is < 2022 or > 2027))
            throw new ArgumentException(Loc.Source("tested Revit years must be between 2022 and 2027."));
        ToolArguments.ValidateSchema(Parameters, rejectTitleLineSeparators);
        ToolTestCases.Validate(Tests);
        Pack?.Validate();
        if (PackTransaction is null) ToolFormBlock.Validate(Form);
        else
        {
            if (PackTransaction is not ("auto" or "group")) throw new ArgumentException(Loc.Source("Invalid tool transaction."));
            ToolFormBlock.ValidateV2(Form, Mode, ToolArguments.ScalarNames(Parameters));
        }
    }

    internal static void RejectFormat(string? text)
    {
        if (text is null) throw new ArgumentException(Loc.Source("Tool definition text is required."));
        if (Enumerable.Range(0, text.Length).Any(index => CharUnicodeInfo.GetUnicodeCategory(text, index) == UnicodeCategory.Format))
            throw new ArgumentException(Loc.Source("Unicode Format characters are not allowed in tool definitions."));
    }

    public string ApprovalBinding() => CodeSource.CodeHash((this with { Created = "", Author = "" }).ApprovalPayload());

    /// <summary>Refuses a run when the caller tested another definition than the stored one.</summary>
    internal void RequireBinding(string? expected)
    {
        if (expected is not null && expected != ApprovalBinding())
            throw new InvalidOperationException(Loc.Source("The saved tool changed after it was read. Nothing ran. Read it again."));
    }

    internal string ExecutionApprovalBinding(string transactionMode) =>
        CodeSource.CodeHash(ApprovalBinding() + ":" + transactionMode);

    public string ApprovalPayload()
    {
        var builder = new StringBuilder();
        builder.Append('{');
        WriteMember("author", Author);
        WriteMember("code", Code);
        WriteMember("created", Created);
        WriteMember("description", Description);
        if (Form is not null) WriteRawMember("form", ToolJson.Serialize(Form));
        WriteMember("mode", Mode);
        WriteMember("name", Name);
        if (Pack is not null) WriteRawMember("pack", ToolJson.Serialize(Pack));
        if (PackTransaction is not null) WriteMember("packTransaction", PackTransaction);
        WriteMember("parameters", Parameters);
        WriteMember("replacedRevision", ReplacedRevision);
        WriteMember("revision", Revision);
        WriteMember("testedRevitYears", TestedRevitYears);
        if (Tests is not null) WriteMember("tests", Tests);
        return builder.Append('}').ToString();

        void WriteMember(string name, object value)
        {
            if (builder.Length > 1) builder.Append(',');
            CodeResultLimiter.WriteJson(builder, name);
            builder.Append(':');
            CodeResultLimiter.WriteJson(builder, value);
        }

        void WriteRawMember(string name, string json)
        {
            builder.Append(',');
            CodeResultLimiter.WriteJson(builder, name);
            builder.Append(':').Append(json);
        }
    }
}

public static class ToolArguments
{
    private const int MaxJsonDepth = 8;

    public static string ExecutionBinding(ActionJobContract action) =>
        DocumentConfirmationBinding.CodeArguments(action.Code!, action.TransactionMode) +
        $":dry_run={action.DryRun}" +
        (action.MaxSeconds.HasValue ? $":max_seconds={action.MaxSeconds.Value}" : "") +
        (action.Profile ? ":profile=True" : "") +
        (action.ToolName is null ? "" : $":{action.ToolName}:{action.ToolRevision}:{action.ToolApprovalBinding}:{action.ToolArgs}");

    private static XElement Parse(string json, string field)
    {
        if (Encoding.UTF8.GetByteCount(json) > 65536) throw new ArgumentException(Loc.Source("parameters or args exceed 64 KB."));
        try
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json),
                new XmlDictionaryReaderQuotas { MaxDepth = MaxJsonDepth, MaxStringContentLength = 65536, MaxArrayLength = 65536 });
            return XElement.Load(reader);
        }
        catch (Exception exception) when (exception is XmlException or SerializationException && ExceedsMaxDepth(json))
        {
            throw new ArgumentException(Loc.Source("{0}: The value is nested deeper than {1} levels.", field, MaxJsonDepth));
        }
    }

    private static bool ExceedsMaxDepth(string json)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        foreach (var character in json)
        {
            if (inString)
            {
                if (escaped) escaped = false;
                else if (character == '\\') escaped = true;
                else if (character == '"') inString = false;
                continue;
            }
            if (character == '"') inString = true;
            else if (character is '{' or '[')
            {
                if (++depth > MaxJsonDepth) return true;
            }
            else if (character is '}' or ']') depth--;
        }
        return false;
    }

    private static string Kind(XElement element) => (string?)element.Attribute("type") ?? "string";
    private static string Key(XElement element) => (string?)element.Attribute("item") ?? element.Name.LocalName;
    private static Dictionary<string, XElement> Members(XElement element)
    {
        if (Kind(element) != "object") throw new ArgumentException(Loc.Source("Expected a JSON object."));
        try { return element.Elements().ToDictionary(Key, StringComparer.Ordinal); }
        catch (ArgumentException) { throw new ArgumentException(Loc.Source("Duplicate JSON properties are not allowed.")); }
    }

    public static string? Title(string schemaJson) =>
        Members(Parse(schemaJson, "parameters")).TryGetValue("title", out var title) ? title.Value.Trim() : null;

    internal static string[] ScalarNames(string schemaJson) =>
        Members(Parse(schemaJson, "parameters")).TryGetValue("properties", out var properties)
            ? Members(properties).Keys.ToArray() : [];

    private static void ValidateTitle(Dictionary<string, XElement> rules, string path, bool rejectLineSeparators)
    {
        if (!rules.TryGetValue("title", out var title)) return;
        if (Kind(title) == "string" && title.Value.Any(character => char.IsControl(character) ||
                rejectLineSeparators && char.GetUnicodeCategory(character) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            throw new ArgumentException(Loc.Source("{0}.title must not contain line breaks or control characters.", path));
        var message = Loc.Source("{0}.title must be 1 to 80 characters of text.", path);
        if (Kind(title) != "string" || title.Value.Trim().Length is < 1 or > 80)
            throw new ArgumentException(message);
        try { ToolDefinition.RejectFormat(title.Value); }
        catch (ArgumentException) { throw new ArgumentException(message); }
    }

    private static void ValidateKeywords(Dictionary<string, XElement> rules, string path, string[] supported)
    {
        var unsupported = rules.Keys.Except(supported, StringComparer.Ordinal).OrderBy(keyword => keyword, StringComparer.Ordinal).ToArray();
        if (unsupported.Length == 0) return;
        static string SingleLine(string text) => string.Concat(text.Select(character =>
            char.IsControl(character) || char.GetUnicodeCategory(character) is UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? '?' : character));
        var keywords = unsupported.Take(5).Select(keyword =>
            CodeResultLimiter.ToJson(SingleLine(keyword.Length > 40 ? keyword[..40] : keyword)));
        throw new ArgumentException(Loc.Source("{0}: unsupported schema keyword {1}. Supported: {2}.", SingleLine(path),
            string.Join(", ", keywords) + (unsupported.Length > 5 ? ", ..." : ""), string.Join(", ", supported)));
    }

    public static void ValidateSchema(string json, bool rejectTitleLineSeparators = false)
    {
        var schema = Members(Parse(json, "parameters"));
        ValidateKeywords(schema, "parameters", ["type", "title", "properties", "required", "additionalProperties"]);
        ValidateTitle(schema, "parameters", rejectTitleLineSeparators);
        if (!schema.TryGetValue("type", out var type) || Kind(type) != "string" || type.Value != "object")
            throw new ArgumentException(Loc.Source("parameters.type must be object."));
        if (schema.TryGetValue("additionalProperties", out var additional) &&
            (Kind(additional) != "boolean" || additional.Value != "false"))
            throw new ArgumentException(Loc.Source("additionalProperties must be false."));
        var properties = schema.TryGetValue("properties", out var propertyNode) ? Members(propertyNode) : [];
        foreach (var property in properties)
        {
            ToolDefinition.RejectFormat(property.Key);
            var rules = Members(property.Value);
            ValidateKeywords(rules, $"parameters.{property.Key}", ["type", "title", "description", "enum", "minimum", "maximum", "maxLength"]);
            ValidateTitle(rules, $"parameters.{property.Key}", rejectTitleLineSeparators);
            if (!rules.TryGetValue("type", out var primitive) || Kind(primitive) != "string" ||
                primitive.Value is not ("string" or "number" or "integer" or "boolean"))
                throw new ArgumentException(Loc.Source("parameters.{0}: type must be string, number, integer or boolean.", property.Key));
            if (rules.TryGetValue("description", out var description) && Kind(description) != "string")
                throw new ArgumentException(Loc.Source("parameters.{0}.description must be text.", property.Key));
            foreach (var bound in new[] { "minimum", "maximum", "maxLength" })
                if (rules.TryGetValue(bound, out var value))
                {
                    if (Kind(value) != "number" || !double.TryParse(value.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                        double.IsNaN(number) || double.IsInfinity(number) ||
                        (bound == "maxLength" ? primitive.Value != "string" || number < 0 || number != Math.Truncate(number) : primitive.Value is not ("number" or "integer")))
                        throw new ArgumentException(Loc.Source("parameters.{0}.{1} is invalid for its type.", property.Key, bound));
                }
            if (rules.TryGetValue("minimum", out var minimum) && rules.TryGetValue("maximum", out var maximum) && CompareNumeric(minimum, maximum) > 0)
                throw new ArgumentException(Loc.Source("parameters.{0}: minimum exceeds maximum.", property.Key));
            if (rules.TryGetValue("enum", out var enumeration))
            {
                if (Kind(enumeration) != "array" || !enumeration.HasElements)
                    throw new ArgumentException(Loc.Source("parameters.{0}.enum must be a nonempty array.", property.Key));
                foreach (var value in enumeration.Elements()) ValidateValue(property.Key, value, rules, false);
            }
        }
        if (schema.TryGetValue("required", out var required) &&
            (Kind(required) != "array" || required.Elements().Any(item => Kind(item) != "string" || !properties.ContainsKey(item.Value)) ||
             required.Elements().Select(item => item.Value).Distinct().Count() != required.Elements().Count()))
            throw new ArgumentException(Loc.Source("required must contain distinct declared parameter names."));
    }

    private static double Numeric(XElement value) => double.Parse(value.Value, CultureInfo.InvariantCulture);

    private static int CompareNumeric(XElement left, XElement right) =>
        decimal.TryParse(left.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var leftDecimal) &&
        decimal.TryParse(right.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rightDecimal)
            ? leftDecimal.CompareTo(rightDecimal)
            : Numeric(left).CompareTo(Numeric(right));

    private static object ValidateValue(string name, XElement value, Dictionary<string, XElement> rules, bool checkEnum)
    {
        var type = rules["type"].Value;
        object typed;
        if (type == "string" && Kind(value) == "string") typed = value.Value;
        else if (type == "boolean" && Kind(value) == "boolean") typed = value.Value == "true";
        else if (type is "number" or "integer" && Kind(value) == "number" &&
                 double.TryParse(value.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                 !double.IsNaN(number) && !double.IsInfinity(number) && (type != "integer" || number == Math.Truncate(number)))
        {
            if (type == "integer")
            {
                if (!decimal.TryParse(value.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var integer) || integer < long.MinValue || integer > long.MaxValue || integer != decimal.Truncate(integer))
                    throw new ArgumentException(Loc.Source("{0}: integer must fit Int64.", "args." + name));
                typed = (long)integer;
            }
            else typed = number;
            if (rules.TryGetValue("minimum", out var minimum) && CompareNumeric(value, minimum) < 0) throw new ArgumentException(Loc.Source("{0}: below minimum.", "args." + name));
            if (rules.TryGetValue("maximum", out var maximum) && CompareNumeric(value, maximum) > 0) throw new ArgumentException(Loc.Source("{0}: above maximum.", "args." + name));
        }
        else throw new ArgumentException(ExpectedType(name, type));
        if (typed is string text && rules.TryGetValue("maxLength", out var length) && text.Where((character, index) => !char.IsLowSurrogate(character) || index == 0 || !char.IsHighSurrogate(text[index - 1])).Count() > Numeric(length))
            throw new ArgumentException(Loc.Source("{0}: exceeds maxLength.", "args." + name));
        if (checkEnum && rules.TryGetValue("enum", out var enumeration) && !enumeration.Elements().Any(item =>
                Kind(item) == Kind(value) && (Kind(value) == "number" ? CompareNumeric(item, value) == 0 : item.Value == value.Value)))
            throw new ArgumentException(Loc.Source("{0}: value is not in enum.", "args." + name));
        return typed;
    }

    /// <summary>The refusal for a value of the wrong type. The forms show it without the "args." prefix, so the prefix is a part of the name.</summary>
    internal static string ExpectedType(string name, string type) => type switch
    {
        "string" => Loc.Source("{0}: expected string.", "args." + name),
        "number" => Loc.Source("{0}: expected number.", "args." + name),
        "integer" => Loc.Source("{0}: expected integer.", "args." + name),
        _ => Loc.Source("{0}: expected boolean.", "args." + name)
    };

    public static IReadOnlyDictionary<string, object> Validate(string schemaJson, string argsJson) =>
        Validate(schemaJson, argsJson, useFieldLabels: false);

    internal static IReadOnlyDictionary<string, object> Validate(string schemaJson, string argsJson, bool useFieldLabels)
    {
        ValidateSchema(schemaJson);
        var schema = Members(Parse(schemaJson, "parameters"));
        var properties = schema.TryGetValue("properties", out var propertyNode) ? Members(propertyNode) : [];
        var args = Members(Parse(argsJson, "args"));
        if (schema.TryGetValue("required", out var required))
            foreach (var item in required.Elements())
                if (!args.ContainsKey(item.Value))
                {
                    var label = item.Value;
                    if (useFieldLabels)
                    {
                        var rules = Members(properties[item.Value]);
                        if (rules.TryGetValue("title", out var title)) label = title.Value.Trim();
                    }
                    throw new ArgumentException(Loc.Source("{0}: required parameter is missing.", "args." + label));
                }
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var argument in args)
        {
            if (!properties.TryGetValue(argument.Key, out var rules)) throw new ArgumentException(Loc.Source("{0}: unknown parameter.", "args." + argument.Key));
            var parameterRules = Members(rules);
            var label = useFieldLabels && parameterRules.TryGetValue("title", out var title) ? title.Value.Trim() : argument.Key;
            result[argument.Key] = ValidateValue(label, argument.Value, parameterRules, true);
        }
        return result;
    }

    internal static string KeepCompatible(string schemaJson, string argumentsJson)
    {
        var schema = Members(Parse(schemaJson, "parameters"));
        var properties = schema.TryGetValue("properties", out var propertyNode) ? Members(propertyNode) : [];
        Dictionary<string, XElement> arguments;
        try { arguments = Members(Parse(argumentsJson, "args")); }
        catch (Exception exception) when (exception is ArgumentException or SerializationException or XmlException) { return "{}"; }
        var compatible = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var argument in arguments)
        {
            if (!properties.TryGetValue(argument.Key, out var rules)) continue;
            try { compatible.Add(argument.Key, ValidateValue(argument.Key, argument.Value, Members(rules), true)); }
            catch (ArgumentException) { }
        }
        return compatible.Count == arguments.Count ? argumentsJson : CodeResultLimiter.ToJson(compatible);
    }
}

internal sealed class ToolStore
{
    public const int MaxSourceBytes = 256 * 1024;
    public const int MaxTools = 200;
    private const int LockWaitMilliseconds = 2000;
    private readonly string _directory;
    private readonly ToolStore? _legacy;
    private readonly string? _legacyPresentationDirectory;

    internal ToolStore(string directory) : this(directory,
        SamePath(directory, DefaultDirectory) ? LegacyDirectory : null,
        SamePath(directory, DefaultDirectory) ? LegacyPresentationDirectory : null)
    { }

    internal ToolStore(string directory, string? legacyDirectory, string? legacyPresentationDirectory)
    {
        _directory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (legacyDirectory is not null)
        {
            if (PathsOverlap(directory, legacyDirectory) || legacyPresentationDirectory is null ||
                PathsOverlap(directory, legacyPresentationDirectory) || PathsOverlap(legacyDirectory, legacyPresentationDirectory))
                throw new ArgumentException("The tool storage epochs must be separate.");
            _legacy = new ToolStore(legacyDirectory, null, null);
            _legacyPresentationDirectory = Path.GetFullPath(legacyPresentationDirectory);
        }
    }

    private static string ProductDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitModelMcp");
    private static string LegacyDirectory => Path.Combine(ProductDirectory, "tools");
    private static string LegacyPresentationDirectory => Path.Combine(ProductDirectory, "tool-presentation");
    public static string DefaultDirectory => Path.Combine(ProductDirectory, "tools-v2");
    internal static string DefaultPresentationDirectory => Path.Combine(DefaultDirectory, ".presentation");
    internal string DirectoryPath => _directory;
    internal string PresentationDirectory => Path.Combine(_directory, ".presentation");
    internal bool HasLegacyEpoch => _legacy is not null && File.Exists(Path.Combine(_legacy._directory, ".approval-key"));

    private static bool SamePath(string left, string right) => string.Equals(
        Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
        StringComparison.OrdinalIgnoreCase);

    private static bool PathsOverlap(string left, string right)
    {
        var leftPath = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var rightPath = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return leftPath.StartsWith(rightPath, StringComparison.OrdinalIgnoreCase) ||
            rightPath.StartsWith(leftPath, StringComparison.OrdinalIgnoreCase);
    }

    internal static IDisposable? AcquirePresentationLock(string directory)
    {
        var path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        return Path.GetFileName(path) == ".presentation" && Path.GetDirectoryName(path) is string root
            ? new ToolStore(root).AcquireStoreLock()
            : null;
    }

    internal (ToolDefinition Definition, ToolPresentation Presentation) GetWithPresentation(string name)
    {
        using var storeLock = AcquireStoreLock();
        var definition = Get(name);
        return (definition, PresentationFor(definition));
    }

    internal ToolPresentation PresentationFor(ToolDefinition definition) =>
        new ToolPresentationStore(PresentationDirectory).Get(definition.Name, ToolArguments.Title(definition.Parameters));

    public static void ValidateName(string name)
    {
        if (name is null || !Regex.IsMatch(name, @"\A[a-z][a-z0-9_]{2,47}\z"))
            throw new ArgumentException(Loc.Source("name must match ^[a-z][a-z0-9_]{2,47}$."));
        if (name is "con" or "prn" or "aux" or "nul" ||
            Regex.IsMatch(name, @"\A(?:com|lpt)[1-9]\z"))
            throw new ArgumentException(Loc.Source("Tool name must not be a reserved Windows device name."));
    }

    public IReadOnlyList<ToolDefinition> List() => List(out _);

    public IReadOnlyList<ToolDefinition> List(out List<InvalidTool> invalid) => List(out invalid, null);

    /// <summary>Reuses definitions that the caller already read while holding the store lock.</summary>
    internal IReadOnlyList<ToolDefinition> List(out List<InvalidTool> invalid, IReadOnlyDictionary<string, SavedTool>? known)
    {
        using var storeLock = AcquireStoreLock();
        invalid = [];
        var tools = new List<ToolDefinition>();
        foreach (var folder in ToolDirectories().OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(folder);
            if (known is not null && known.TryGetValue(name, out var saved))
            {
                tools.Add(saved.Definition);
                continue;
            }
            try { tools.Add(Get(name)); }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                invalid.Add(new InvalidTool { Name = name, Reason = Loc.Source("revision not approved") });
            }
        }
        return tools;
    }

    public string DeletionBinding(string name)
    {
        ValidateName(name);
        using var storeLock = AcquireStoreLock();
        if (!Directory.Exists(Path.Combine(_directory, name))) throw new InvalidOperationException(Loc.Source("Tool not found."));
        try { return Get(name).ApprovalBinding(); }
        catch (InvalidOperationException) { return "not approved"; }
    }

    public ToolDefinition Get(string name)
    {
        ValidateName(name);
        using var storeLock = AcquireStoreLock();
        try { return ReadApproved(name); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SerializationException or XmlException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException(Loc.Source("revision not approved"));
        }
    }

    internal ToolDefinition ReadApproved(string name)
    {
        var folder = Path.Combine(_directory, name);
        RefuseLink(folder);
        var activePath = Path.Combine(folder, "active");
        RefuseLink(activePath);
        if (new FileInfo(activePath).Length > 128) throw new InvalidOperationException(Loc.Source("revision not approved"));
        var revision = File.ReadAllText(activePath).Trim();
        if (!Regex.IsMatch(revision, @"\A[a-f0-9]{64}\z")) throw new InvalidOperationException(Loc.Source("revision not approved"));
        return ReadRevision(name, revision, out _, out _);
    }

    private ToolDefinition ReadRevision(string name, string revision, out string payload, out string approval)
    {
        if (!Regex.IsMatch(revision, @"\A[a-f0-9]{64}\z")) throw new InvalidOperationException(Loc.Source("revision not approved"));
        var folder = Path.Combine(_directory, name);
        var path = Path.Combine(folder, revision + ".json");
        RefuseLink(path);
        if (new FileInfo(path).Length > MaxSourceBytes * 8) throw new InvalidOperationException(Loc.Source("revision not approved"));
        payload = File.ReadAllText(path);
        var definition = ToolJson.Deserialize<ToolDefinition>(payload);
        if (definition is null || definition.Code is null || definition.Name != name || definition.Revision != revision || ToolDefinition.Hash(definition.Code) != revision)
            throw new InvalidOperationException(Loc.Source("revision not approved"));
        var approvalPath = Path.Combine(folder, revision + ".approved");
        RefuseLink(approvalPath);
        if (new FileInfo(approvalPath).Length != 44) throw new InvalidOperationException(Loc.Source("revision not approved"));
        approval = File.ReadAllText(approvalPath);
        // The original JSON text binds legacy approvals independently of runtime escaping policies.
        if (approval != ApprovalSignature(payload)) throw new InvalidOperationException(Loc.Source("revision not approved"));
        definition.Validate(rejectTitleLineSeparators: false);
        return definition;
    }

    public void Save(ToolDefinition definition, Action? boundaryCheck = null)
    {
        definition.Validate();
        if (definition.Revision != ToolDefinition.Hash(definition.Code)) throw new InvalidOperationException(Loc.Source("revision not approved"));
        using var storeLock = AcquireStoreLock();
        var folder = Path.Combine(_directory, definition.Name);
        if (!File.Exists(Path.Combine(folder, "active")) && ActiveCount() >= MaxTools)
            throw new InvalidOperationException(Loc.Source("The saved tool limit is 200."));
        RefuseLink(folder);
        boundaryCheck?.Invoke();
        Directory.CreateDirectory(folder);
        EnsureKey();
        var payload = definition.ApprovalPayload();
        AtomicWrite(Path.Combine(folder, definition.Revision + ".json"), payload);
        AtomicWrite(Path.Combine(folder, definition.Revision + ".approved"), ApprovalSignature(payload));
        AtomicWrite(Path.Combine(folder, "active"), definition.Revision);
        PruneHistory(definition.Name, definition.Revision);
    }

    internal void PruneHistory(string name, string revision)
    {
        var folder = Path.Combine(_directory, name);
        foreach (var old in Directory.GetFiles(folder, "*.json")
                     .Where(path => Path.GetFileNameWithoutExtension(path) != revision)
                     .OrderByDescending(File.GetLastWriteTimeUtc).ThenBy(path => path, StringComparer.Ordinal).Skip(19))
        {
            File.Delete(old);
            File.Delete(Path.ChangeExtension(old, ".approved"));
        }
    }

    internal IEnumerable<string> ToolDirectories() =>
        Directory.GetDirectories(_directory).Where(path => !Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal));

    internal int ActiveCount() => ToolDirectories().Count(path => File.Exists(Path.Combine(path, "active")));

    internal void EnsureKey()
    {
        var path = Path.Combine(_directory, ".approval-key");
        if (File.Exists(path)) return;
        var key = new byte[32];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(key);
        using var keyFile = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        keyFile.Write(key, 0, key.Length);
        keyFile.Flush(true);
    }

    internal string ApprovalSignature(string payload)
    {
        var keyPath = Path.Combine(_directory, ".approval-key");
        RefuseLink(keyPath);
        if (new FileInfo(keyPath).Length != 32) throw new InvalidOperationException(Loc.Source("revision not approved"));
        var key = File.ReadAllBytes(keyPath);
        if (key.Length != 32) throw new InvalidOperationException(Loc.Source("revision not approved"));
        using var signature = new HMACSHA256(key);
        return Convert.ToBase64String(signature.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    public void Delete(string name, string? expectedApprovalBinding = null)
    {
        ValidateName(name);
        using var storeLock = AcquireStoreLock();
        RefuseLink(Path.Combine(_directory, name));
        if (expectedApprovalBinding is not null && DeletionBinding(name) != expectedApprovalBinding)
            throw new InvalidOperationException(Loc.Source("The tool changed. Review it again before deleting."));
        Directory.Delete(Path.Combine(_directory, name), true);
    }

    [ThreadStatic] private static Dictionary<string, StoreLease>? _leases;

    internal IDisposable AcquireStoreLock() =>
        AcquireStoreLock(LockWaitMilliseconds) ?? throw new InvalidOperationException(Loc.Source("My tools store is busy"));

    /// <summary>Returns null at once when another process holds the store.</summary>
    internal IDisposable? TryAcquireStoreLock() => AcquireStoreLock(0);

    private StoreLease? AcquireStoreLock(int waitMilliseconds)
    {
        var leases = _leases ??= new Dictionary<string, StoreLease>(StringComparer.OrdinalIgnoreCase);
        if (leases.TryGetValue(_directory, out var existing))
        {
            existing.Count++;
            return existing;
        }
        RefuseLink(_directory);
        if (_legacy is not null) RefuseLink(Path.GetDirectoryName(_directory)!);
        Directory.CreateDirectory(_directory);
        if (AcquireFileLock(waitMilliseconds) is not { } file) return null;
        var lease = new StoreLease(_directory, file);
        leases.Add(_directory, lease);
        try
        {
            if (_legacy is not null && !EnsureMigrated(waitMilliseconds))
            {
                lease.Dispose();
                return null;
            }
            PackJournal.Recover(this);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private sealed class StoreLease(string path, FileStream stream) : IDisposable
    {
        internal int Count = 1;

        public void Dispose()
        {
            if (--Count != 0) return;
            _leases!.Remove(path);
            stream.Dispose();
        }
    }

    internal static void RefuseLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(Loc.Source("The tool store cannot use linked files or directories."));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { }
    }

    private FileStream? AcquireFileLock(int waitMilliseconds)
    {
        RefuseLink(Path.Combine(_directory, ".lock"));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(_directory, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException exception) when (IsLockConflict(exception))
            {
                if (timer.ElapsedMilliseconds >= waitMilliseconds) return null;
                Thread.Sleep(25);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The original message contains the path.
                throw new InvalidOperationException(Loc.Source("My tools store cannot be opened. Check its folder permissions. ({0})", exception.GetType().Name));
            }
        }
    }

    // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION, then EWOULDBLOCK on Linux and macOS.
    private static bool IsLockConflict(IOException exception) =>
        exception.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) or 11 or 35;

    /// <summary>Returns false when the legacy store stays locked.</summary>
    private bool EnsureMigrated(int waitMilliseconds)
    {
        var marker = Path.Combine(_directory, ".migration");
        if (File.Exists(marker))
        {
            if (PackJournal.ReadSigned(this, ".migration") != "tools-v2")
                throw new InvalidOperationException(Loc.Source("Tool store migration cannot be verified."));
            return true;
        }

        if (Directory.EnumerateFileSystemEntries(_directory).Any(path => Path.GetFileName(path) != ".lock"))
            throw new InvalidOperationException(Loc.Source("Tool store migration cannot be verified."));
        var legacy = _legacy!;
        RefuseLink(Path.GetDirectoryName(_directory)!);
        RefuseLink(legacy._directory);
        RefuseLink(_legacyPresentationDirectory!);
        Directory.CreateDirectory(legacy._directory);
        using var legacyLock = legacy.AcquireFileLock(waitMilliseconds);
        if (legacyLock is null) return false;
        var key = Path.Combine(legacy._directory, ".approval-key");
        if (File.Exists(key))
        {
            RefuseLink(key);
            if (new FileInfo(key).Length != 32)
                throw new InvalidOperationException(Loc.Source("Legacy tool store integrity cannot be verified."));
            CopyDurably(key, Path.Combine(_directory, ".approval-key"));
        }
        else if (legacy.ToolDirectories().Any(path => File.Exists(Path.Combine(path, "active"))))
            throw new InvalidOperationException(Loc.Source("Legacy tool store integrity cannot be verified."));
        else EnsureKey();

        foreach (var folder in legacy.ToolDirectories())
        {
            var name = Path.GetFileName(folder);
            ToolDefinition active;
            try
            {
                ValidateName(name);
                active = legacy.ReadApproved(name);
            }
            catch (Exception exception) when (IsInvalidTool(exception)) { continue; }
            if (active.Pack is not null || active.Form is not null || active.PackTransaction is not null) continue;
            var destination = Path.Combine(_directory, name);
            Directory.CreateDirectory(destination);
            foreach (var revisionFile in Directory.EnumerateFiles(folder, "*.json"))
            {
                var revision = Path.GetFileNameWithoutExtension(revisionFile);
                ToolDefinition definition;
                string payload;
                string approval;
                try { definition = legacy.ReadRevision(name, revision, out payload, out approval); }
                catch (Exception exception) when (IsInvalidTool(exception)) { continue; }
                if (definition.Pack is not null || definition.Form is not null || definition.PackTransaction is not null) continue;
                AtomicWrite(Path.Combine(destination, revision + ".json"), payload);
                AtomicWrite(Path.Combine(destination, revision + ".approved"), approval);
            }
            if (!File.Exists(Path.Combine(destination, active.Revision + ".approved")))
                throw new InvalidOperationException(Loc.Source("The legacy active revision changed during migration."));
            AtomicWrite(Path.Combine(destination, "active"), active.Revision);
            CopyLegacyPresentation(name);
        }
        PackJournal.WriteSigned(this, PackStore.RegistryFile, PackStore.EmptyRegistry);
        PackJournal.WriteSigned(this, ".migration", "tools-v2");
        return true;
    }

    internal static bool IsInvalidTool(Exception exception) => exception is IOException or UnauthorizedAccessException
        or SerializationException or XmlException or ArgumentException or InvalidOperationException or FormatException;

    private void CopyLegacyPresentation(string name)
    {
        var presentation = ReadPresentation(_legacyPresentationDirectory!, name);
        if (presentation is null) return;
        Directory.CreateDirectory(PresentationDirectory);
        AtomicWrite(Path.Combine(PresentationDirectory, name + ".json"), ToolJson.Serialize(presentation));
    }

    internal static ToolPresentation? ReadPresentation(string directory, string name)
    {
        var path = Path.Combine(directory, name + ".json");
        RefuseLink(directory);
        RefuseLink(path);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return null;
            var presentation = ToolJson.Deserialize<ToolPresentation>(File.ReadAllText(path));
            if (presentation is null) return null;
            if (string.IsNullOrEmpty(presentation.TransactionMode)) presentation = presentation with { TransactionMode = "auto" };
            ToolPresentationStore.Validate(presentation);
            return presentation;
        }
        catch (Exception exception) when (IsInvalidTool(exception)) { return null; }
    }

    private static void CopyDurably(string source, string destination)
    {
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
    }
    internal static void AtomicWrite(string path, string text) => AtomicWrite(path, Encoding.UTF8.GetBytes(text));

    internal static void AtomicWrite(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public static class ToolJson
{
    public static string Serialize<T>(T value)
    {
        using var stream = new MemoryStream();
        new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
    public static T Deserialize<T>(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream)!;
    }
}

[DataContract]
internal sealed record InvalidTool
{
    [DataMember(Name = "name")] public string Name { get; init; } = "";
    [DataMember(Name = "reason")] public string Reason { get; init; } = "";
}

internal sealed class ToolSession
{
    private readonly HashSet<string> _confirmed = new(StringComparer.Ordinal);

    public bool RequiresConfirmation(string name, string revision, string mode, bool dryRun) =>
        !_confirmed.Contains(name + ":" + revision) || mode == "action" && !dryRun;

    public void Confirm(string name, string revision) => _confirmed.Add(name + ":" + revision);

    public static string CacheKey(string revision) => "tool:" + revision;

    public static string AuditText(string name, string revision, IEnumerable<string> argumentNames) =>
        $"Tool run: name={name}; revision={revision}; arg names={ToolJson.Serialize(argumentNames.ToArray())}";

    public static string RunText(ToolDefinition tool, IReadOnlyDictionary<string, object> args, bool redactPaths = false)
    {
        var validated = CodeResultLimiter.ToJson(args);
        if (redactPaths) validated = Serialization.CommandResponseJsonSerializer.RedactJson(validated);
        validated = DisplayText.Json(validated);
        if (validated.Length > 300)
        {
            var shown = char.IsHighSurrogate(validated[299]) ? 299 : 300;
            validated = $"{validated[..shown]}… {validated.Length - shown} more characters not shown";
        }
        var replaced = string.IsNullOrEmpty(tool.ReplacedRevision) ? "no earlier revision" : "replaced " + tool.ReplacedRevision[..12];
        return $"Run {tool.Name}, mode {tool.Mode}, revision {tool.Revision[..12]}, saved {tool.Created}, {replaced}. Validated args: {validated}. C# has the user's file, network and Revit API rights.";
    }

    public static string SaveText(ToolDefinition tool, ToolDefinition? previous) => string.Join(" ", SaveSentences(tool, previous));

    /// <summary>The save review as separate sentences, so a window can translate each of them.</summary>
    internal static IReadOnlyList<string> SaveSentences(ToolDefinition tool, ToolDefinition? previous)
    {
        var sentences = new List<string>
        {
            previous is null
                ? Loc.Source("Save {0}, mode {1}, revision {2}.", tool.Name, tool.Mode, tool.Revision[..12])
                : Loc.Source("Save {0}, mode {1}, revision {2}, replaces {3}, mode {4} -> {1}.",
                    tool.Name, tool.Mode, tool.Revision[..12], previous.Revision[..12], previous.Mode)
        };
        var tests = ToolTestCases.ReviewText(tool, previous).Trim();
        if (tests.Length != 0) sentences.Add(tests);
        sentences.Add(Loc.Source("Review the full source and parameters. Saved C# has the user's file, network and Revit API rights."));
        return sentences;
    }
}
