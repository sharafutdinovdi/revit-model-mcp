using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tools;

[DataContract]
internal sealed record PackManifest
{
    private static readonly Regex PackId = new(@"\A[a-z0-9]+(?:-[a-z0-9]+)*\.[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex SemVer = new(
        @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-((?:[0-9A-Za-z-]+\.)*[0-9A-Za-z-]+))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant);

    [DataMember(Name = "id")] public string Id { get; init; } = "";
    [DataMember(Name = "name")] public string Name { get; init; } = "";
    [DataMember(Name = "version")] public string Version { get; init; } = "";
    [DataMember(Name = "publisher")] public string Publisher { get; init; } = "";
    [DataMember(Name = "description", EmitDefaultValue = false)] public string? Description { get; init; }
    [DataMember(Name = "homepage", EmitDefaultValue = false)] public string? Homepage { get; init; }
    [DataMember(Name = "support", EmitDefaultValue = false)] public string? Support { get; init; }
    [DataMember(Name = "icon", EmitDefaultValue = false)] public string? Icon { get; init; }
    [DataMember(Name = "minProductVersion", EmitDefaultValue = false)] public string? MinProductVersion { get; init; }
    [DataMember(Name = "publisherUrl", EmitDefaultValue = false)] public string? PublisherUrl { get; init; }
    [DataMember(Name = "licence", EmitDefaultValue = false)] public string? Licence { get; init; }
    [DataMember(Name = "revitYears", EmitDefaultValue = false)] public int[]? RevitYears { get; init; }
    [DataMember(Name = "aiInstruction", EmitDefaultValue = false)] public string? AiInstruction { get; init; }
    [DataMember(Name = "capabilities", EmitDefaultValue = false)] public string[]? Capabilities { get; init; }
    [DataMember(Name = "source", EmitDefaultValue = false)] public PackManifestSource? Source { get; init; }
    [DataMember(Name = "icon16", EmitDefaultValue = false)] public string? Icon16 { get; init; }
    [DataMember(Name = "icon32", EmitDefaultValue = false)] public string? Icon32 { get; init; }

    internal static readonly string[] AllowedCapabilities = ["read", "action", "file-io", "csharp-code"];

    internal void Validate()
    {
        ValidateText(Id, 80);
        ValidateText(Name, 160);
        ValidateText(Version, 80);
        ValidateText(Publisher, 160);
        if (Description is not null) ValidateText(Description, 4000);
        if (Homepage is not null) ValidateText(Homepage, 2048);
        if (Support is not null) ValidateText(Support, 2048);
        if (Icon is not null) ValidateText(Icon, 65536);
    }

    internal void ValidateV2()
    {
        if (Id is null || Id.Length is < 3 or > 80 || !PackId.IsMatch(Id))
            throw new ArgumentException(Loc.Source("Pack id must use the lowercase publisher.pack-name format."));
        ValidateVersion(Version);
        ValidateVersion(MinProductVersion);
        ValidateText(Name, 160);
        ValidateText(Publisher, 160);
        ValidateText(Description, 4000, multiline: true);
        ValidateUrl(PublisherUrl);
        ValidateUrl(Homepage);
        ValidateUrl(Support);
        if (Licence is not null) ValidateText(Licence, 160);
        if (RevitYears is null) throw new ArgumentException(Loc.Source("Pack revitYears is required."));
        var previousYear = 999;
        foreach (var year in RevitYears)
        {
            if (year <= previousYear || year > 9999)
                throw new ArgumentException(Loc.Source("Pack revitYears must contain ascending, distinct four-digit years."));
            previousYear = year;
        }
        if (AiInstruction is not null)
        {
            ValidateText(AiInstruction, 512, multiline: true);
            if (AiInstruction.Replace("\r\n", "\n").Count(character => character is '\r' or '\n') >= 8)
                throw new ArgumentException(Loc.Source("Pack AI instructions can contain at most eight lines."));
        }
        ValidateCapabilities(Capabilities);
        Source?.Validate();
        if (Icon is not null) throw new ArgumentException(Loc.Source("Pack v2 accepts only icon16 and icon32."));
    }

    internal static void ValidateCapabilities(string[]? capabilities)
    {
        if (capabilities is null) return;
        if (capabilities.Length is < 1 or > 4 || capabilities.Any(item => item is null || Array.IndexOf(AllowedCapabilities, item) < 0) ||
            capabilities.Distinct(StringComparer.Ordinal).Count() != capabilities.Length)
            throw new ArgumentException(Loc.Source("Pack capabilities must be a distinct, non-empty list of read, action, file-io or csharp-code."));
    }

    internal static void ValidateHttpsUrl(string? url) => ValidateUrl(url);

    internal static int CompareVersions(string left, string right)
    {
        ValidateVersion(left);
        ValidateVersion(right);
        var leftParts = left.Split('+')[0].Split(['-'], 2);
        var rightParts = right.Split('+')[0].Split(['-'], 2);
        var leftCore = leftParts[0].Split('.');
        var rightCore = rightParts[0].Split('.');
        for (var index = 0; index < leftCore.Length; index++)
        {
            var comparison = CompareNumeric(leftCore[index], rightCore[index]);
            if (comparison != 0) return comparison;
        }
        if (leftParts.Length == 1 || rightParts.Length == 1) return rightParts.Length.CompareTo(leftParts.Length);
        var leftPrerelease = leftParts[1].Split('.');
        var rightPrerelease = rightParts[1].Split('.');
        for (var index = 0; index < Math.Min(leftPrerelease.Length, rightPrerelease.Length); index++)
        {
            var leftIdentifier = leftPrerelease[index];
            var rightIdentifier = rightPrerelease[index];
            var leftNumeric = IsNumeric(leftIdentifier);
            var rightNumeric = IsNumeric(rightIdentifier);
            var comparison = leftNumeric != rightNumeric ? rightNumeric.CompareTo(leftNumeric) :
                leftNumeric ? CompareNumeric(leftIdentifier, rightIdentifier) : string.CompareOrdinal(leftIdentifier, rightIdentifier);
            if (comparison != 0) return comparison;
        }
        return leftPrerelease.Length.CompareTo(rightPrerelease.Length);

        static bool IsNumeric(string identifier) => identifier.All(character => character is >= '0' and <= '9');
        static int CompareNumeric(string leftNumber, string rightNumber) => leftNumber.Length == rightNumber.Length
            ? string.CompareOrdinal(leftNumber, rightNumber) : leftNumber.Length.CompareTo(rightNumber.Length);
    }

    private static void ValidateVersion(string? version)
    {
        if (version is null || version.Length > 80)
            throw new ArgumentException(Loc.Source("Pack versions must contain a SemVer 2 version of at most 80 characters."));
        var match = SemVer.Match(version);
        if (!match.Success || match.Groups[1].Value.Split('.').Any(identifier =>
                identifier.Length > 1 && identifier[0] == '0' && identifier.All(character => character is >= '0' and <= '9')))
            throw new ArgumentException(Loc.Source("Pack versions must contain a SemVer 2 version."));
    }

    private static void ValidateUrl(string? url)
    {
        if (url is null) return;
        ValidateText(url, 2048);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host.Length == 0 || !uri.IsWellFormedOriginalString())
            throw new ArgumentException(Loc.Source("Pack URLs must be absolute HTTPS URLs without credentials."));
        const int authorityStart = 8;
        var authorityEnd = url.IndexOfAny(['/', '?', '#'], authorityStart);
        var at = url.IndexOf('@', authorityStart);
        if (at >= 0 && (authorityEnd < 0 || at < authorityEnd))
            throw new ArgumentException(Loc.Source("Pack URLs must be absolute HTTPS URLs without credentials."));
    }

    internal static void ValidateText(string? text, int limit, bool multiline = false)
    {
        PackCanonicalJson.ValidateDisplayText(text);
        if (text is null || string.IsNullOrWhiteSpace(text) || text.Length > limit ||
            text.Any(character => char.IsControl(character) && !(multiline && character is '\r' or '\n' or '\t')))
            throw new ArgumentException(Loc.Source("Pack metadata must contain 1 to {0} printable characters.", limit));
    }
}

[DataContract]
internal sealed record PackManifestSource
{
    private static readonly Regex CommitHash = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);

    [DataMember(Name = "repository")] public string Repository { get; init; } = "";
    [DataMember(Name = "path")] public string Path { get; init; } = "";
    [DataMember(Name = "commit")] public string Commit { get; init; } = "";

    internal void Validate()
    {
        PackManifest.ValidateHttpsUrl(Repository);
        PackManifest.ValidateText(Path, 512);
        if (Path.StartsWith("/", StringComparison.Ordinal) || Path.Split('/', '\\').Any(segment => segment == ".."))
            throw new ArgumentException(Loc.Source("Pack source path must be relative and must not contain '..' segments."));
        if (Commit is null || !CommitHash.IsMatch(Commit))
            throw new ArgumentException(Loc.Source("Pack source commit must be 40 lowercase hexadecimal characters."));
    }
}

[DataContract]
internal sealed record ToolFormBlock
{
    [DataMember(Name = "kind")] public string Kind { get; init; } = "";
    [DataMember(Name = "name")] public string Name { get; init; } = "";
    [DataMember(Name = "label")] public string Label { get; init; } = "";
    [DataMember(Name = "extensions", EmitDefaultValue = false)] public string[]? Extensions { get; init; }
    [DataMember(Name = "direction", EmitDefaultValue = false)] public string? Direction { get; init; }
    [DataMember(Name = "category", EmitDefaultValue = false)] public string? Category { get; init; }
    [DataMember(Name = "choices", EmitDefaultValue = false)] public object[]? Choices { get; init; }
    [DataMember(Name = "default", EmitDefaultValue = false)] public object? Default { get; init; }
    [DataMember(Name = "preview", EmitDefaultValue = false)] public bool? Preview { get; init; }
    [DataMember(Name = "required", EmitDefaultValue = false)] public bool? Required { get; init; }
    [DataMember(Name = "file", EmitDefaultValue = false)] public string? File { get; init; }
    [DataMember(Name = "sheet", EmitDefaultValue = false)] public string? Sheet { get; init; }
    [DataMember(Name = "columns", EmitDefaultValue = false)] public ToolFormColumn[]? Columns { get; init; }
    [DataMember(Name = "uniqueKey", EmitDefaultValue = false)] public string? UniqueKey { get; init; }

    internal static void Validate(ToolFormBlock[]? blocks)
    {
        if (blocks is null) return;
        if (blocks.Length > 32) throw new ArgumentException(Loc.Source("A tool form can contain at most 32 blocks."));
        foreach (var block in blocks)
        {
            if (block is null || block.Kind is not ("file" or "elements" or "options" or "preview"))
                throw new ArgumentException(Loc.Source("Unknown tool form block kind."));
            PackManifest.ValidateText(block.Name, 100);
            PackManifest.ValidateText(block.Label, 160);
            if (block.Direction is not (null or "in" or "out"))
                throw new ArgumentException(Loc.Source("File direction must be in or out."));
            if (block.Category is not null) PackManifest.ValidateText(block.Category, 160);
            if (block.Default is string value) PackManifest.ValidateText(value, 160);
            else if (block.Default is not (null or bool)) throw new ArgumentException(Loc.Source("Form defaults must be text or boolean."));
            ValidateEntries(block.Extensions);
            if (block.Choices is not null)
            {
                if (block.Choices.Length > 32)
                    throw new ArgumentException(Loc.Source("A form field can contain at most 32 choices."));
                foreach (var choice in block.Choices)
                    PackManifest.ValidateText(choice as string, 160);
            }
        }

        static void ValidateEntries(string[]? entries)
        {
            if (entries is null) return;
            if (entries.Length > 32) throw new ArgumentException(Loc.Source("A form field can contain at most 32 choices or extensions."));
            foreach (var entry in entries) PackManifest.ValidateText(entry, 160);
        }
    }

    internal static void ValidateV2(ToolFormBlock[]? blocks, string mode, IReadOnlyCollection<string> scalarNames)
    {
        if (blocks is null) return;
        if (blocks.Length > 32) throw new ArgumentException(Loc.Source("A tool form can contain at most 32 blocks."));
        var declared = new Dictionary<string, ToolFormBlock>(StringComparer.Ordinal);
        var managedInputs = false;
        var hasPreview = false;
        foreach (var block in blocks)
        {
            if (block is null) throw new ArgumentException(Loc.Source("Tool form blocks cannot be null."));
            PackManifest.ValidateText(block.Name, 100);
            PackManifest.ValidateText(block.Label, 160);
            if (declared.ContainsKey(block.Name)) throw new ArgumentException(Loc.Source("Tool form names must be unique."));
            declared.Add(block.Name, block);
            var file = block.Extensions is not null || block.Direction is not null || block.Required is not null;
            var table = block.File is not null || block.Sheet is not null || block.Columns is not null || block.UniqueKey is not null;
            var options = block.Choices is not null || block.Default is not null;
            if (block.Preview is not null || file && block.Kind != "file" || table && block.Kind != "table" ||
                options && block.Kind != "options" || block.Category is not null && block.Kind != "elements")
                throw new ArgumentException(Loc.Source("Tool form block contains fields for another kind."));
            if (scalarNames.Contains(block.Name) != (block.Kind == "options"))
                throw new ArgumentException(Loc.Source("Only options blocks can bind to scalar parameters, and they must name a declared parameter."));
            switch (block.Kind)
            {
                case "file":
                    if (block.Direction is not ("in" or "out") ||
                        block.Extensions is not { Length: > 0 and <= 2 } extensions ||
                        extensions.Any(extension => extension is not (".csv" or ".xlsx")) ||
                        extensions.Distinct(StringComparer.Ordinal).Count() != extensions.Length ||
                        (block.Direction == "in") != block.Required.HasValue)
                        throw new ArgumentException(Loc.Source("The file block needs a direction, allowed formats, and an input required flag."));
                    managedInputs |= block.Direction == "in";
                    break;
                case "elements":
                    if (block.Category is not null) PackManifest.ValidateText(block.Category, 160);
                    managedInputs = true;
                    break;
                case "options":
                    if (block.Choices is { Length: 0 or > 32 })
                        throw new ArgumentException(Loc.Source("An options block can declare 1 to 32 choices."));
                    if (block.Choices is not null)
                        foreach (var choice in block.Choices) ValidateScalar(choice);
                    if (block.Default is not null) ValidateScalar(block.Default);
                    break;
                case "table":
                    block.ValidateTable();
                    break;
                case "preview":
                    if (hasPreview) throw new ArgumentException(Loc.Source("A tool form can contain only one preview."));
                    hasPreview = true;
                    break;
                default:
                    throw new ArgumentException(Loc.Source("Unknown tool form block kind."));
            }
        }
        var boundFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks)
        {
            if (block.Kind != "table") continue;
            if (!declared.TryGetValue(block.File!, out var input) || input.Kind != "file" || input.Direction != "in")
                throw new ArgumentException(Loc.Source("A table must link to a declared input file."));
            if (!boundFiles.Add(input.Name)) throw new ArgumentException(Loc.Source("An input file can have only one table declaration."));
            if (block.Sheet is not null && !input.Extensions!.Contains(".xlsx"))
                throw new ArgumentException(Loc.Source("A named sheet requires an XLSX input."));
        }
        if (mode == "action" && managedInputs && !hasPreview)
            throw new ArgumentException(Loc.Source("An action with managed inputs requires a preview."));
    }

    private void ValidateTable()
    {
        PackManifest.ValidateText(File, 100);
        if (Sheet is not null) PackManifest.ValidateText(Sheet, 31);
        if (Columns is not { Length: > 0 and <= 200 } columns)
            throw new ArgumentException(Loc.Source("A table must declare 1 to 200 columns."));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in columns)
        {
            if (column is null) throw new ArgumentException(Loc.Source("Table columns cannot be null."));
            PackManifest.ValidateText(column.Name, 160);
            if (!names.Add(column.Name)) throw new ArgumentException(Loc.Source("Table column names must be unique."));
            if (column.Type is not ("text" or "number" or "integer" or "boolean"))
                throw new ArgumentException(Loc.Source("Unknown table column type."));
        }
        if (UniqueKey is not null && !names.Contains(UniqueKey))
            throw new ArgumentException(Loc.Source("A table unique key must name a declared column."));
    }

    private static void ValidateScalar(object? value)
    {
        if (value is string text)
        {
            ToolDefinition.RejectFormat(text);
            return;
        }
        if (value is bool or int or long or decimal || value is double number && !double.IsNaN(number) && !double.IsInfinity(number))
            return;
        throw new ArgumentException(Loc.Source("Options must contain JSON scalar values."));
    }
}

[DataContract]
internal sealed record ToolFormColumn(
    [property: DataMember(Name = "name", IsRequired = true)] string Name,
    [property: DataMember(Name = "type", IsRequired = true)] string Type,
    [property: DataMember(Name = "required", IsRequired = true)] bool Required);
