using System.Globalization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Control;

internal sealed record ToolShare
{
    internal const string Format = "revit-model-mcp/tool";
    internal const int FormatVersion = 1;
    internal const int MaxFileBytes = 4 * 1024 * 1024;
    internal const string PackFormat = "revit-model-mcp/tool-pack";
    internal const int PackFormatVersion = 1;
    internal const int MaxPackBytes = 16 * 1024 * 1024;
    internal const int MaxPackTools = 100;
    internal string Name { get; init; } = "";
    internal string Label { get; init; } = "";
    internal string Description { get; init; } = "";
    internal string Mode { get; init; } = "read";
    internal int[] TestedRevitYears { get; init; } = [];
    internal string Transaction { get; init; } = "auto";
    internal string Parameters { get; init; } = "";
    internal string Code { get; init; } = "";
    internal string Icon16 { get; init; } = "";
    internal string Icon32 { get; init; } = "";
    internal PackManifest? Pack { get; init; }
    internal ToolFormBlock[]? Form { get; init; }
    internal string? Tests { get; init; }

    internal static ToolShare From(ToolDefinition definition, ToolPresentation presentation)
    {
        PackCanonicalJson.ValidateDisplayText(definition.Code);
        return new ToolShare
        {
            Name = definition.Name,
            Label = presentation.Label,
            Description = definition.Description,
            Mode = definition.Mode,
            TestedRevitYears = definition.TestedRevitYears.Distinct().OrderBy(year => year).ToArray(),
            Transaction = presentation.TransactionMode,
            Parameters = definition.Parameters,
            Code = ToolDefinition.Normalize(definition.Code),
            Icon16 = presentation.SmallPng,
            Icon32 = presentation.LargePng,
            Pack = definition.Pack,
            Form = definition.Form,
            Tests = definition.Tests
        };
    }

    internal static ToolShare FromMember(PackExchangeMember member, PackManifest? manifest = null) => new()
    {
        Name = member.Name,
        Label = member.Label,
        Description = member.Description,
        Mode = member.Mode,
        TestedRevitYears = member.TestedRevitYears.ToArray(),
        Transaction = member.Transaction,
        Parameters = member.Parameters,
        Code = member.Code,
        Icon16 = member.Icon16 ?? "",
        Icon32 = member.Icon32 ?? "",
        Pack = manifest,
        Form = member.Form,
        Tests = member.Tests
    };

    internal static PackExchangeMember CreateMember(ToolShare share) => SealMember(new PackExchangeMember(
        Format, PackExchange.Version, share.Name, share.Label, share.Description, share.Mode, share.TestedRevitYears,
        share.Transaction, share.Parameters, share.Code, "", share.Form,
        share.Icon16.Length == 0 ? null : share.Icon16, share.Icon32.Length == 0 ? null : share.Icon32, share.Tests), false);

    internal static PackExchange CreatePack(PackManifest manifest, IReadOnlyList<ToolShare> tools)
    {
        ValidateCount(tools.Count);
        var exchange = SealPack(manifest, tools.Select(CreateMember).ToArray());
        _ = WritePack(exchange);
        return exchange;
    }

    internal static PackExchange ParsePack(byte[] bytes)
    {
        var text = PackCanonicalJson.Decode(bytes, MaxPackBytes);
        var root = ReadObject(PackCanonicalJson.Parse(text, packMemberLimit: MaxFileBytes), ["format", "formatVersion", "pack", "tools", "fingerprint"]);
        VerifyEnvelope(Read<string>(root, "format"), ReadInteger(root, "formatVersion"));
        var tools = Read<List<object?>>(root, "tools");
        ValidateCount(tools.Count);
        var manifest = ReadManifest(root["pack"]);
        var exchange = SealPack(manifest, tools.Select(ReadMember).ToArray());
        VerifyFingerprint(Read<string>(root, "fingerprint"), exchange.Fingerprint);
        return exchange;
    }

    internal static string ToPackText(PackExchange exchange)
    {
        VerifyEnvelope(exchange.Format, exchange.FormatVersion);
        ValidateCount(exchange.Tools.Length);
        var validated = SealPack(exchange.Pack, exchange.Tools.Select(member => SealMember(member, true)).ToArray());
        VerifyFingerprint(exchange.Fingerprint, validated.Fingerprint);
        return WritePack(validated);
    }

    internal static string[] CheckPackCompatibility(PackExchange exchange, string productVersion, int revitYear, string? pinnedFingerprint = null)
    {
        if (PackManifest.CompareVersions(productVersion, exchange.Pack.MinProductVersion!) < 0)
            throw new ArgumentException(Loc.Source("This pack requires Model MCP {0} or newer.", exchange.Pack.MinProductVersion));
        if (exchange.Pack.Id.StartsWith("modelmcp.", StringComparison.Ordinal) &&
            !string.Equals(pinnedFingerprint, exchange.Fingerprint, StringComparison.Ordinal))
            throw new ArgumentException(Loc.Source("This pack uses a reserved id without the release's pinned fingerprint."));
        return exchange.Pack.RevitYears is { Length: > 0 } years && !years.Contains(revitYear)
            ? [Loc.Source("The pack does not list Revit {0} among its tested years.", revitYear)]
            : [];
    }

    private static void VerifyEnvelope(string format, int version)
    {
        if (format != PackExchange.FormatName || version != PackExchange.Version)
            throw new ArgumentException(Loc.Source("Install pack requires a managed v2 tool pack. Review and re-export named prototype drafts as v2."));
    }

    private static void ValidateCount(int count)
    {
        if (count is 0 or > MaxPackTools) throw new ArgumentException(Loc.Source("A tool pack must contain 1 to 100 tools."));
    }

    private static void VerifyFingerprint(string supplied, string expected)
    {
        if (!string.Equals(supplied, expected, StringComparison.Ordinal))
            throw new ArgumentException(Loc.Source("The file does not match its fingerprint and should be exported again."));
    }

    private static PackExchange SealPack(PackManifest manifest, PackExchangeMember[] members)
    {
        manifest.ValidateV2();
        var normalized = manifest with
        {
            Description = PackCanonicalJson.NormalizeText(manifest.Description),
            AiInstruction = manifest.AiInstruction is null ? null : PackCanonicalJson.NormalizeText(manifest.AiInstruction),
            RevitYears = manifest.RevitYears!.ToArray()
        };
        ValidateIcon(normalized.Icon16, 16);
        ValidateIcon(normalized.Icon32, 32);
        if (members.Select(member => member.Name).Distinct(StringComparer.Ordinal).Count() != members.Length)
            throw new ArgumentException(Loc.Source("Duplicate tool name in the file."));
        var fingerprint = CodeSource.CodeHash(PackCanonicalJson.Write(PackObject(normalized, members.Select(member => member.Fingerprint))));
        return new PackExchange(PackFormat, PackExchange.Version, normalized, members, fingerprint);
    }

    private static PackExchangeMember SealMember(PackExchangeMember member, bool verify)
    {
        if (member.Format != Format || member.FormatVersion != PackExchange.Version)
            throw new ArgumentException(Loc.Source("Invalid managed tool format or version."));
        ToolStore.ValidateName(member.Name);
        PackManifest.ValidateText(member.Label, 80);
        PackManifest.ValidateText(member.Description, 4000, multiline: true);
        if (member.Mode is not ("read" or "action")) throw new ArgumentException(Loc.Source("Mode must be read or action."));
        if (member.Transaction is not ("auto" or "group")) throw new ArgumentException(Loc.Source("Transaction mode must be auto or group."));
        if (member.TestedRevitYears is null) throw new ArgumentException(Loc.Source("testedRevitYears is required."));
        var previousYear = 2021;
        foreach (var year in member.TestedRevitYears)
        {
            if (year <= previousYear || year > 2027)
                throw new ArgumentException(Loc.Source("testedRevitYears must contain distinct ascending supported years."));
            previousYear = year;
        }
        ValidateRawSource(member.Code);
        var code = ToolDefinition.Normalize(member.Code);
        if (Encoding.UTF8.GetByteCount(code) > ToolStore.MaxSourceBytes)
            throw new ArgumentException(Loc.Source("Normalized source exceeds 256 KB."));
        var parameters = NormalizeSchema(member.Parameters, out var properties);
        if (member.Form is { Length: > 32 }) throw new ArgumentException(Loc.Source("A tool form can contain at most 32 blocks."));
        var form = member.Form?.Select(block => NormalizeBlock(block, properties)).ToArray();
        ToolFormBlock.ValidateV2(form, member.Mode, properties.Keys);
        if (form is not null)
            foreach (var block in form)
                if (block.Kind == "options")
                    ValidateOptions(block, properties[block.Name]);
        ToolTestCases.Validate(member.Tests);
        ValidateIcon(member.Icon16, 16);
        ValidateIcon(member.Icon32, 32);
        var normalized = member with
        {
            Code = code,
            Description = PackCanonicalJson.NormalizeText(member.Description),
            Parameters = parameters,
            TestedRevitYears = member.TestedRevitYears.ToArray(),
            Form = form
        };
        var fingerprint = CodeSource.CodeHash(PackCanonicalJson.Write(MemberObject(normalized, includeFingerprint: false)));
        if (verify) VerifyFingerprint(member.Fingerprint, fingerprint);
        return normalized with { Fingerprint = fingerprint };
    }

    private static void ValidateRawSource(string code)
    {
        PackCanonicalJson.ValidateDisplayText(code);
        if (string.IsNullOrWhiteSpace(code) || Encoding.UTF8.GetByteCount(code) > ToolStore.MaxSourceBytes)
            throw new ArgumentException(Loc.Source("Source must contain 1 to 256 KB of UTF-8 text."));
    }

    private static void ValidateIcon(string? value, int size)
    {
        if (value is not null) ToolPresentationStore.ValidatePackPng(value, size);
    }

    private static string NormalizeSchema(string schema, out Dictionary<string, object?> properties)
    {
        if (schema is null || Encoding.UTF8.GetByteCount(schema) > 65536)
            throw new ArgumentException(Loc.Source("Parameters exceed 64 KB."));
        var root = ReadObject(NormalizeSchemaValue(PackCanonicalJson.Parse(schema, 8)), ["type"], "title", "properties", "required", "additionalProperties");
        properties = root.TryGetValue("properties", out var fields) && fields is Dictionary<string, object?> dictionary
            ? dictionary : new Dictionary<string, object?>(StringComparer.Ordinal);
        try { ToolArguments.ValidateSchema(schema, true); }
        catch (Exception exception) when (exception is ArgumentException or XmlException or InvalidOperationException or System.Runtime.Serialization.SerializationException)
        { throw new ArgumentException(Loc.Source("Tool parameters do not match the closed scalar schema."), exception); }
        foreach (var field in properties.Values)
        {
            if (field is not Dictionary<string, object?> rules || !rules.TryGetValue("type", out var type) || type as string != "integer") continue;
            foreach (var bound in new[] { "minimum", "maximum" })
                if (rules.TryGetValue(bound, out var value) && value is PackCanonicalJson.JsonNumber number)
                    rules[bound] = PackCanonicalJson.Int64Bound(number);
            if (rules.TryGetValue("enum", out var enumeration) && enumeration is object?[] values)
                rules["enum"] = values.Select(PackCanonicalJson.IntegerScalar).ToArray();
        }
        var parameters = PackCanonicalJson.Write(root);
        if (Encoding.UTF8.GetByteCount(parameters) > 65536) throw new ArgumentException(Loc.Source("Canonical parameters exceed 64 KB."));
        try
        {
            ToolArguments.ValidateSchema(parameters, true);
        }
        catch (Exception exception) when (exception is ArgumentException or XmlException or InvalidOperationException or System.Runtime.Serialization.SerializationException)
        {
            throw new ArgumentException(Loc.Source("Tool parameters do not match the closed scalar schema."), exception);
        }
        return parameters;
    }

    private static object? NormalizeSchemaValue(object? value) => value switch
    {
        string text => PackCanonicalJson.NormalizeText(text),
        List<object?> items => items.Select(NormalizeSchemaValue).ToArray(),
        Dictionary<string, object?> fields => fields.ToDictionary(field => PackCanonicalJson.NormalizeText(field.Key),
            field => NormalizeSchemaValue(field.Value), StringComparer.Ordinal),
        _ => value
    };

    private static ToolFormBlock NormalizeBlock(ToolFormBlock block, Dictionary<string, object?> properties)
    {
        if (block is null) throw new ArgumentException(Loc.Source("Tool form blocks cannot be null."));
        if (block.Choices is { Length: > 32 }) throw new ArgumentException(Loc.Source("An options block can declare at most 32 choices."));
        var parameterType = block.Kind == "options" && block.Name is not null &&
            properties.TryGetValue(block.Name, out var field) && field is Dictionary<string, object?> rules &&
            rules.TryGetValue("type", out var type) ? type as string : null;
        return block with
        {
            Extensions = block.Extensions?.ToArray(),
            Columns = block.Columns?.ToArray(),
            Choices = block.Choices?.Select(Scalar).ToArray(),
            Default = block.Default is null ? null : Scalar(block.Default)
        };

        object Scalar(object? value) => parameterType switch
        {
            "integer" => PackCanonicalJson.IntegerScalar(value),
            "number" => PackCanonicalJson.NumberScalar(value),
            _ => PackCanonicalJson.Scalar(value)
        };
    }

    private static void ValidateOptions(ToolFormBlock block, object? rules)
    {
        var schema = PackCanonicalJson.Write(new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?> { [block.Name] = rules }
        });
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        var choices = new HashSet<object>();
        foreach (var choice in block.Choices ?? [])
            if (!choices.Add(Validate(choice))) throw new ArgumentException(Loc.Source("Form choices must be distinct."));
        if (block.Default is not null && !choices.Contains(Validate(block.Default)) && block.Choices is not null)
            throw new ArgumentException(Loc.Source("The options default must be one of the declared choices."));

        object Validate(object value)
        {
            arguments[block.Name] = value;
            try { return ToolArguments.Validate(schema, PackCanonicalJson.Write(arguments))[block.Name]; }
            catch (Exception exception) when (exception is ArgumentException or XmlException or InvalidOperationException or System.Runtime.Serialization.SerializationException)
            { throw new ArgumentException(Loc.Source("A form choice or default violates its scalar parameter schema."), exception); }
        }
    }

    private static Dictionary<string, object?> ReadObject(object? value, string[] required, params string[] optional)
    {
        if (value is not Dictionary<string, object?> fields || required.Any(key => !fields.ContainsKey(key)) ||
            fields.Any(field => field.Value is null || Array.IndexOf(required, field.Key) < 0 && Array.IndexOf(optional, field.Key) < 0))
            throw new ArgumentException(Loc.Source("Tool exchange object has missing, unknown or null fields."));
        return fields;
    }

    private static T Read<T>(Dictionary<string, object?> fields, string name) =>
        fields.TryGetValue(name, out var value) && value is T typed ? typed : throw new ArgumentException(Loc.Source("Invalid {0} field.", name));

    private static T? Optional<T>(Dictionary<string, object?> fields, string name) where T : class =>
        fields.ContainsKey(name) ? Read<T>(fields, name) : null;

    private static int ReadInteger(Dictionary<string, object?> fields, string name) => ReadInteger(Read<PackCanonicalJson.JsonNumber>(fields, name));

    private static int ReadInteger(object? value) =>
        value is PackCanonicalJson.JsonNumber number && int.TryParse(number.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var integer)
            ? integer : throw new ArgumentException(Loc.Source("Expected a nonnegative integer."));

    private static PackManifest ReadManifest(object? value)
    {
        var fields = ReadObject(value, ["id", "name", "version", "publisher", "description", "minProductVersion", "revitYears"],
            "publisherUrl", "homepage", "support", "licence", "aiInstruction", "capabilities", "source", "icon16", "icon32");
        return new PackManifest
        {
            Id = Read<string>(fields, "id"),
            Name = Read<string>(fields, "name"),
            Version = Read<string>(fields, "version"),
            Publisher = Read<string>(fields, "publisher"),
            Description = Read<string>(fields, "description"),
            MinProductVersion = Read<string>(fields, "minProductVersion"),
            RevitYears = Read<List<object?>>(fields, "revitYears").Select(ReadInteger).ToArray(),
            PublisherUrl = Optional<string>(fields, "publisherUrl"),
            Homepage = Optional<string>(fields, "homepage"),
            Support = Optional<string>(fields, "support"),
            Licence = Optional<string>(fields, "licence"),
            AiInstruction = Optional<string>(fields, "aiInstruction"),
            Capabilities = Optional<List<object?>>(fields, "capabilities")?.Select(item => item as string ??
                throw new ArgumentException(Loc.Source("Pack capabilities must be strings."))).ToArray(),
            Source = fields.ContainsKey("source") ? ReadSource(fields["source"]) : null,
            Icon16 = Optional<string>(fields, "icon16"),
            Icon32 = Optional<string>(fields, "icon32")
        };
    }

    private static PackManifestSource ReadSource(object? value)
    {
        var fields = ReadObject(value, ["repository", "path", "commit"]);
        return new PackManifestSource
        {
            Repository = Read<string>(fields, "repository"),
            Path = Read<string>(fields, "path"),
            Commit = Read<string>(fields, "commit")
        };
    }

    private static PackExchangeMember ReadMember(object? value)
    {
        var fields = ReadObject(value, ["format", "formatVersion", "name", "label", "description", "mode", "testedRevitYears",
            "transaction", "parameters", "code", "fingerprint"], "form", "icon16", "icon32", "tests");
        var blocks = Optional<List<object?>>(fields, "form");
        if (blocks is { Count: > 32 }) throw new ArgumentException(Loc.Source("A tool form can contain at most 32 blocks."));
        return SealMember(new PackExchangeMember(
            Read<string>(fields, "format"), ReadInteger(fields, "formatVersion"), Read<string>(fields, "name"),
            Read<string>(fields, "label"), Read<string>(fields, "description"), Read<string>(fields, "mode"),
            Read<List<object?>>(fields, "testedRevitYears").Select(ReadInteger).ToArray(), Read<string>(fields, "transaction"),
            Read<string>(fields, "parameters"), Read<string>(fields, "code"), Read<string>(fields, "fingerprint"),
            blocks?.Select(ReadBlock).ToArray(), Optional<string>(fields, "icon16"), Optional<string>(fields, "icon32"),
            Optional<string>(fields, "tests")), true);
    }

    private static ToolFormBlock ReadBlock(object? value)
    {
        var fields = ReadObject(value, ["kind", "name", "label"],
            "extensions", "direction", "required", "file", "columns", "sheet", "uniqueKey", "category", "choices", "default");
        return new ToolFormBlock
        {
            Kind = Read<string>(fields, "kind"),
            Name = Read<string>(fields, "name"),
            Label = Read<string>(fields, "label"),
            Direction = Optional<string>(fields, "direction"),
            Required = fields.ContainsKey("required") ? Read<bool>(fields, "required") : null,
            Extensions = Optional<List<object?>>(fields, "extensions")?.Select(extension => extension as string ??
                throw new ArgumentException(Loc.Source("File extensions must be strings."))).ToArray(),
            File = Optional<string>(fields, "file"),
            Sheet = Optional<string>(fields, "sheet"),
            UniqueKey = Optional<string>(fields, "uniqueKey"),
            Columns = Optional<List<object?>>(fields, "columns")?.Select(ReadColumn).ToArray(),
            Category = Optional<string>(fields, "category"),
            Choices = Optional<List<object?>>(fields, "choices")?.ToArray()!,
            Default = fields.TryGetValue("default", out var option) ? option : null
        };
    }

    private static ToolFormColumn ReadColumn(object? value)
    {
        var fields = ReadObject(value, ["name", "type", "required"]);
        return new ToolFormColumn(Read<string>(fields, "name"), Read<string>(fields, "type"), Read<bool>(fields, "required"));
    }

    private static Dictionary<string, object?> PackObject(PackManifest manifest, object tools) => new()
    {
        ["format"] = PackFormat,
        ["formatVersion"] = PackExchange.Version,
        ["pack"] = PresentFields(
            ("id", manifest.Id), ("name", manifest.Name), ("version", manifest.Version), ("publisher", manifest.Publisher),
            ("description", manifest.Description), ("minProductVersion", manifest.MinProductVersion), ("revitYears", manifest.RevitYears),
            ("publisherUrl", manifest.PublisherUrl), ("homepage", manifest.Homepage), ("support", manifest.Support), ("licence", manifest.Licence),
            ("aiInstruction", manifest.AiInstruction), ("capabilities", manifest.Capabilities),
            ("source", manifest.Source is null ? null : PresentFields(("repository", manifest.Source.Repository),
                ("path", manifest.Source.Path), ("commit", manifest.Source.Commit))), ("icon16", manifest.Icon16), ("icon32", manifest.Icon32)),
        ["tools"] = tools
    };

    private static Dictionary<string, object?> MemberObject(PackExchangeMember member, bool includeFingerprint) => PresentFields(
        ("format", Format), ("formatVersion", PackExchange.Version), ("name", member.Name), ("label", member.Label),
        ("description", member.Description), ("mode", member.Mode), ("testedRevitYears", member.TestedRevitYears), ("transaction", member.Transaction),
        ("parameters", member.Parameters), ("code", member.Code), ("fingerprint", includeFingerprint ? member.Fingerprint : null),
        ("form", member.Form?.Select(BlockObject)), ("icon16", member.Icon16), ("icon32", member.Icon32), ("tests", member.Tests));

    private static Dictionary<string, object?> BlockObject(ToolFormBlock block) => PresentFields(
        ("kind", block.Kind), ("name", block.Name), ("label", block.Label), ("direction", block.Direction),
        ("extensions", block.Extensions), ("required", block.Required), ("file", block.File), ("sheet", block.Sheet),
        ("columns", block.Columns?.Select(column => PresentFields(("name", column.Name), ("type", column.Type), ("required", column.Required)))),
        ("uniqueKey", block.UniqueKey), ("category", block.Category), ("choices", block.Choices), ("default", block.Default));

    private static Dictionary<string, object?> PresentFields(params (string Name, object? Value)[] fields)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in fields)
            if (field.Value is not null) result.Add(field.Name, field.Value);
        return result;
    }

    private static string WritePack(PackExchange exchange)
    {
        var tools = exchange.Tools.Select(member =>
        {
            var fields = MemberObject(member, includeFingerprint: true);
            var memberText = PackCanonicalJson.Write(fields, indented: true, indentationDepth: 2);
            if (Encoding.UTF8.GetByteCount(memberText) > MaxFileBytes) throw new ArgumentException(Loc.Source("Tool file exceeds 4 MB."));
            return new PackCanonicalJson.EncodedObject(memberText);
        }).ToArray();
        var root = PackObject(exchange.Pack, tools);
        root.Add("fingerprint", exchange.Fingerprint);
        var text = PackCanonicalJson.Write(root, indented: true);
        if (Encoding.UTF8.GetByteCount(text) > MaxPackBytes) throw new ArgumentException(Loc.Source("Tool pack exceeds 16 MB."));
        return text;
    }

    private KeyValuePair<string, object>[] Members() =>
    [
        new("format", Format), new("formatVersion", FormatVersion), new("name", Name), new("label", Label),
        new("description", Description), new("mode", Mode), new("testedRevitYears", TestedRevitYears),
        new("transaction", Transaction), new("parameters", Parameters), new("code", Code),
        new("icon16", Icon16), new("icon32", Icon32)
    ];

    internal string Fingerprint()
    {
        var builder = new StringBuilder("{");
        foreach (var member in Members().OrderBy(member => member.Key, StringComparer.Ordinal))
        {
            if (builder.Length > 1) builder.Append(',');
            CodeResultLimiter.WriteJson(builder, member.Key);
            builder.Append(':');
            CodeResultLimiter.WriteJson(builder, member.Value);
        }
        if (Form is not null)
        {
            builder.Append(",\"form\":").Append(ToolJson.Serialize(Form));
        }
        if (Tests is not null)
        {
            builder.Append(",\"tests\":");
            CodeResultLimiter.WriteJson(builder, Tests);
        }
        return CodeSource.CodeHash(builder.Append('}').ToString());
    }

    internal string ToFileText()
    {
        var builder = new StringBuilder("{\n");
        foreach (var member in Members().Concat([new KeyValuePair<string, object>("fingerprint", Fingerprint())]))
        {
            if (builder.Length > 2) builder.Append(",\n");
            builder.Append("  ");
            CodeResultLimiter.WriteJson(builder, member.Key);
            builder.Append(": ");
            CodeResultLimiter.WriteJson(builder, member.Value);
        }
        if (Form is not null) builder.Append(",\n  \"form\": ").Append(ToolJson.Serialize(Form));
        if (Tests is not null)
        {
            builder.Append(",\n  \"tests\": ");
            CodeResultLimiter.WriteJson(builder, Tests);
        }
        return builder.Append("\n}\n").ToString();
    }

    internal static string ToPackText(IReadOnlyList<ToolShare> tools, PackManifest? pack = null)
    {
        ValidateCount(tools.Count);
        if (pack is not null) return WritePack(SealPack(pack, tools.Select(CreateMember).ToArray()));
        if (tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count() != tools.Count)
            throw new ArgumentException(Loc.Source("Duplicate tool name in the file."));
        var text = "{\n  \"format\": \"" + PackFormat + "\",\n  \"formatVersion\": " + PackFormatVersion.ToString(CultureInfo.InvariantCulture) + ",\n  \"tools\": [\n" +
            string.Join(",\n", tools.Select(tool => string.Join("\n", tool.ToFileText().TrimEnd('\n').Split('\n').Select(line => "    " + line)))) +
            "\n  ]\n}\n";
        if (Encoding.UTF8.GetByteCount(text) > MaxPackBytes) throw new ArgumentException(Loc.Source("The pack is larger than 16 MB. Export fewer tools at once."));
        return text;
    }

    /// <param name="Share">The tool; null when it cannot be imported.</param>
    /// <param name="Name">The tool name, or the number of the entry in English.</param>
    /// <param name="Refusal">Why the tool cannot be imported.</param>
    /// <param name="ShownName">The number of an entry without a valid name, in the interface language.</param>
    internal sealed record ShareEntry(ToolShare? Share, string Name, string? Refusal, string? ShownName = null);

    internal static string? ImportCountRefusal(int count) => count > ToolStore.MaxTools
        ? Loc.Source("Too many tools in one import. Select fewer files.")
        : null;

    internal string ImportState(ToolDefinition? installed, ToolPresentation? presentation, bool invalid) =>
        installed is null ? invalid ? Loc.Source("Replaces existing") : Loc.Source("New") :
        installed.Pack == Pack && From(installed, presentation!).Fingerprint() == Fingerprint() ? Loc.Source("Already installed") : Loc.Source("Replaces existing");

    internal static IReadOnlyList<ShareEntry> ParseFile(byte[] bytes) => ParseFile(bytes, out _);

    internal static IReadOnlyList<ShareEntry> ParseFile(byte[] bytes, out PackManifest? pack)
    {
        pack = null;
        if (bytes.Length > MaxPackBytes) throw new ArgumentException(Loc.Source("Tool pack exceeds 16 MB."));
        if (!StrictUtf8.TryDecode(Utf8Bom.Strip(bytes), out var text)) throw new ArgumentException(Loc.Source("Tool file must contain valid UTF-8."));
        XElement root;
        Dictionary<string, XElement> members;
        try
        {
            var quotas = new XmlDictionaryReaderQuotas { MaxDepth = 10, MaxStringContentLength = MaxPackBytes, MaxArrayLength = MaxPackBytes };
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(text), quotas);
            root = XElement.Load(reader);
            if (Kind(root) != "object") throw new ArgumentException();
            members = root.Elements().ToDictionary(Key, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is XmlException or ArgumentException or InvalidOperationException)
        {
            throw new ArgumentException(Loc.Source("Tool file must contain a JSON object with unique members."));
        }
        if (members.TryGetValue("format", out var format) && Kind(format) == "string" && format.Value == Format)
        {
            var share = Parse(bytes);
            return [new ShareEntry(share, share.Name, null)];
        }
        if (format is null || Kind(format) != "string" || format.Value != PackFormat)
            throw new ArgumentException(Loc.Source("This is not a Model MCP tool file."));
        if (members.TryGetValue("formatVersion", out var version) && Kind(version) == "number" && version.Value == "2")
            throw new ArgumentException(Loc.Source("Use Install pack for managed v2 tool packs."));
        if (members.ContainsKey("pack"))
            throw new ArgumentException(Loc.Source("Review and re-export named prototype drafts as v2, then use Install pack."));
        if (members.Keys.Except(["format", "formatVersion", "tools"], StringComparer.Ordinal).Any())
            throw new ArgumentException(Loc.Source("Tool pack contains an unknown member."));
        if (version is null || Kind(version) != "number" || version.Value != PackFormatVersion.ToString(CultureInfo.InvariantCulture))
            throw new ArgumentException(Loc.Source("Unsupported tool pack formatVersion."));
        if (!members.TryGetValue("tools", out var tools) || Kind(tools) != "array")
            throw new ArgumentException(Loc.Source("Tool pack tools must be an array."));
        var entries = tools.Elements().ToArray();
        if (entries.Length is 0 or > MaxPackTools) throw new ArgumentException(Loc.Source("A tool pack must contain 1 to 100 tools."));
        var result = new List<ShareEntry>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var name = entry.Elements().FirstOrDefault(member => Key(member) == "name" && Kind(member) == "string")?.Value;
            var displayName = Loc.Source("entry {0}", result.Count + 1);
            var shownName = Loc.F("entry {0}", result.Count + 1);
            try
            {
                ToolStore.ValidateName(name!);
                displayName = name!;
                shownName = null;
            }
            catch (ArgumentException) { }
            if (name is not null && !names.Add(name))
            {
                result.Add(new ShareEntry(null, displayName, Loc.Source("Duplicate tool name in the file."), shownName));
                continue;
            }
            try
            {
                using var stream = new MemoryStream();
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false))
                {
                    var element = new XElement(entry) { Name = "root" };
                    element.WriteTo(writer);
                    writer.Flush();
                }
                var share = Parse(stream.ToArray());
                result.Add(new ShareEntry(share, share.Name, null));
            }
            catch (Exception exception) when (exception is ArgumentException or XmlException or InvalidOperationException)
            {
                result.Add(new ShareEntry(null, displayName, exception is ArgumentException ? exception.Message : Loc.Source("Invalid tool entry."), shownName));
            }
        }
        return result;
    }

    internal ToolDefinition ToDefinition(string name, string author, string created, string replacedRevision) => new()
    {
        Name = name,
        Description = Description,
        Parameters = Parameters,
        Code = ToolDefinition.Normalize(Code),
        Mode = Mode,
        TestedRevitYears = TestedRevitYears.ToArray(),
        Author = author,
        Created = created,
        ReplacedRevision = replacedRevision,
        Revision = ToolDefinition.Hash(Code),
        Pack = Pack,
        Form = Form,
        Tests = Tests
    };

    internal ToolPresentation ApplyTo(ToolPresentation existing) => existing with
    {
        Label = Label,
        SmallPng = Icon16,
        LargePng = Icon32,
        TransactionMode = Transaction
    };

    internal static ToolShare Parse(byte[] bytes)
    {
        if (bytes.Length > MaxFileBytes) throw new ArgumentException(Loc.Source("Tool file exceeds 4 MB."));
        if (!StrictUtf8.TryDecode(Utf8Bom.Strip(bytes), out var text)) throw new ArgumentException(Loc.Source("Tool file must contain valid UTF-8."));
        Dictionary<string, XElement> members;
        try
        {
            var quotas = new XmlDictionaryReaderQuotas { MaxDepth = 8, MaxStringContentLength = MaxFileBytes, MaxArrayLength = MaxFileBytes };
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(text), quotas);
            var root = XElement.Load(reader);
            if (Kind(root) != "object") throw new ArgumentException();
            members = root.Elements().ToDictionary(Key, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is XmlException or ArgumentException or InvalidOperationException)
        {
            throw new ArgumentException(Loc.Source("Tool file must contain one JSON object with unique members."));
        }
        var expected = new ToolShare().Members().Select(member => member.Key).Concat(["fingerprint"]).ToArray();
        if (members.Keys.Except(expected.Concat(["form", "tests"]), StringComparer.Ordinal).Any()) throw new ArgumentException(Loc.Source("Tool file contains an unknown member."));
        foreach (var name in expected)
            if (!members.ContainsKey(name)) throw new ArgumentException(Loc.Source("Tool file is missing {0}.", name));
        string ReadString(string name)
        {
            var member = members[name];
            if (Kind(member) != "string" || member.HasElements) throw new ArgumentException(Loc.Source("Invalid {0} member.", name));
            return member.Value;
        }
        if (ReadString("format") != Format) throw new ArgumentException(Loc.Source("This is not a Model MCP tool file."));
        var version = members["formatVersion"];
        if (Kind(version) != "number" || !int.TryParse(version.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new ArgumentException(Loc.Source("Invalid formatVersion member."));
        if (number > FormatVersion) throw new ArgumentException(Loc.Source("A newer Model MCP version is needed to import this file."));
        if (number != FormatVersion) throw new ArgumentException(Loc.Source("Unsupported formatVersion."));
        var yearsMember = members["testedRevitYears"];
        if (Kind(yearsMember) != "array") throw new ArgumentException(Loc.Source("Invalid testedRevitYears member."));
        var years = new List<int>();
        foreach (var item in yearsMember.Elements())
        {
            if (Kind(item) != "number" || !int.TryParse(item.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var year) ||
                (years.Count != 0 && year <= years[years.Count - 1])) throw new ArgumentException(Loc.Source("testedRevitYears must contain distinct ascending integers."));
            years.Add(year);
        }
        ToolFormBlock[]? form = null;
        if (members.TryGetValue("form", out var blocks))
        {
            if (Kind(blocks) != "array") throw new ArgumentException(Loc.Source("Tool form must be an array."));
            foreach (var block in blocks.Elements())
                ValidateObject(block, ["kind", "name", "label", "extensions", "direction", "category", "choices", "default", "preview"], form: true);
            form = ReadMetadata<ToolFormBlock[]>(blocks);
        }
        var share = new ToolShare
        {
            Name = ReadString("name"),
            Label = ReadString("label"),
            Description = ReadString("description"),
            Mode = ReadString("mode"),
            TestedRevitYears = years.ToArray(),
            Transaction = ReadString("transaction"),
            Parameters = ReadString("parameters"),
            Code = ReadString("code"),
            Icon16 = ReadString("icon16"),
            Icon32 = ReadString("icon32"),
            Form = form,
            Tests = members.ContainsKey("tests") ? ReadString("tests") : null
        };
        ToolTestCases.Validate(share.Tests);
        try
        {
            ValidateRawSource(share.Code);
            PackCanonicalJson.ValidateDisplayText(share.Description);
            if (Encoding.UTF8.GetByteCount(share.Parameters) > 65536) throw new ArgumentException();
            NormalizeSchemaValue(PackCanonicalJson.Parse(share.Parameters, 8));
            share.ToDefinition(share.Name, "", "", "").Validate();
        }
        catch (Exception exception) when (exception is ArgumentException or XmlException or InvalidOperationException)
        {
            throw new ArgumentException(Loc.Source("Tool definition is invalid. Check name, description, mode, code, parameters and testedRevitYears."));
        }
        try { ToolPresentationStore.Validate(share.ApplyTo(new ToolPresentation())); }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new ArgumentException(Loc.Source("Tool presentation is invalid. Check label, transaction, icon16 and icon32."));
        }
        if ((share.Icon16.Length == 0) != (share.Icon32.Length == 0)) throw new ArgumentException(Loc.Source("Both icon16 and icon32 must be present or empty."));
        if (share.Icon16.Length != 0)
        {
            StoredPng(share.Icon16, 16);
            StoredPng(share.Icon32, 32);
        }
        if (share.Code != ToolDefinition.Normalize(share.Code)) throw new ArgumentException(Loc.Source("Tool code must be normalized before export."));
        if (ReadString("fingerprint") != share.Fingerprint()) throw new ArgumentException(Loc.Source("The file does not match its fingerprint and should be exported again."));
        return share;
    }

    private static void ValidateObject(XElement element, string[] allowed, bool form = false)
    {
        if (Kind(element) != "object") throw new ArgumentException(Loc.Source("Pack metadata must be a JSON object."));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.Elements())
        {
            var key = Key(property);
            if (!keys.Add(key) || Array.IndexOf(allowed, key) < 0)
                throw new ArgumentException(Loc.Source("Pack metadata contains an unknown or duplicate member."));
            var valid = form ? key switch
            {
                "extensions" or "choices" => Kind(property) == "array" && property.Elements().All(item => Kind(item) == "string"),
                "preview" => Kind(property) == "boolean",
                "default" => Kind(property) is "string" or "boolean",
                _ => Kind(property) == "string"
            } : Kind(property) == "string";
            if (!valid) throw new ArgumentException(Loc.Source("Invalid {0} in pack metadata.", key));
        }
    }

    private static T ReadMetadata<T>(XElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false))
        {
            new XElement(element) { Name = "root" }.WriteTo(writer);
            writer.Flush();
        }
        try { return ToolJson.Deserialize<T>(Encoding.UTF8.GetString(stream.ToArray())); }
        catch (System.Runtime.Serialization.SerializationException exception)
        {
            throw new ArgumentException(Loc.Source("Invalid pack metadata."), exception);
        }
    }

    private static string Kind(XElement element) => (string?)element.Attribute("type") ?? "string";
    private static string Key(XElement element) => (string?)element.Attribute("item") ?? element.Name.LocalName;

    internal static byte[] StoredPng(string png, int size)
    {
        if (png.Length > 400000) throw new ArgumentException(Loc.Source("Stored icon is too large."));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(png); }
        catch (FormatException) { throw new ArgumentException(Loc.Source("Stored icon is not valid base64.")); }
        byte[] signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length < 33 || !bytes.Take(8).SequenceEqual(signature) ||
            bytes[8] != 0 || bytes[9] != 0 || bytes[10] != 0 || bytes[11] != 13 ||
            bytes[12] != 'I' || bytes[13] != 'H' || bytes[14] != 'D' || bytes[15] != 'R' ||
            !Dimension(16) || !Dimension(20)) throw new ArgumentException(Loc.Source("Stored PNG dimensions are invalid."));
        return bytes;

        bool Dimension(int offset) => bytes[offset] == 0 && bytes[offset + 1] == 0 && bytes[offset + 2] == 0 && bytes[offset + 3] == size;
    }

    internal sealed record Finding(string Kind, string Field, string Excerpt);
    internal sealed record PrivateData(IReadOnlyList<Finding> Findings, int TotalCount, bool Incomplete = false);

    internal PrivateData FindPrivateData(IEnumerable<(string Kind, string Term)>? localTerms = null) =>
        FindPrivateData(localTerms, TimeSpan.FromSeconds(1));

    internal sealed record BatchPrivateData(ToolShare Share, PrivateData? Data)
    {
        internal bool NotScanned => Data is null;
        internal bool Incomplete => Data is null || Data.Incomplete;
    }

    internal static IReadOnlyList<BatchPrivateData> FindPrivateDataBatch(
        IReadOnlyList<ToolShare> tools, IEnumerable<(string Kind, string Term)>? localTerms = null,
        Func<TimeSpan>? elapsed = null)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        elapsed ??= () => stopwatch.Elapsed;
        var terms = localTerms?.ToArray();
        var result = new List<BatchPrivateData>();
        foreach (var tool in tools)
        {
            var remaining = TimeSpan.FromSeconds(3) - elapsed();
            result.Add(new BatchPrivateData(tool, remaining <= TimeSpan.Zero ? null :
                tool.FindPrivateData(terms, remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1))));
        }
        return result;
    }

    private PrivateData FindPrivateData(IEnumerable<(string Kind, string Term)>? localTerms, TimeSpan budget)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var findings = new List<Finding>();
        var total = 0;
        var patterns = new List<(string Kind, string Pattern)>
        {
            (Loc.Source("file path"), @"(?<![\w])[a-z]:[\\/]{1,16}[^\s""<>]{1,2048}|(?<!\\)\\{2,16}[^\s\\""<>]{1,255}\\{1,16}[^\s""<>]{1,2048}|RSN://[^\s""<>]{1,2048}"),
            (Loc.Source("web address"), @"https?://[^\s""<>]{1,2048}"),
            (Loc.Source("email address"), @"(?<![a-z0-9.!#$%&'*+/=?^_`{|}~-])[a-z0-9.!#$%&'*+/=?^_`{|}~-]{1,64}@[a-z0-9-]{1,63}(?:\.[a-z0-9-]{1,63}){1,10}")
        };
        var distinctTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (kind, term) in localTerms ?? [])
        {
            if (stopwatch.Elapsed >= budget) return new PrivateData(findings, total, Incomplete: true);
            var trimmed = term.Trim();
            if (trimmed.Length >= 4 && distinctTerms.Add(trimmed))
                patterns.Add((kind, @"(?<![\p{L}\p{N}_])" + Regex.Escape(trimmed) + @"(?![\p{L}\p{N}_])"));
        }
        try
        {
            foreach (var (field, value) in new[] { ("name", Name), ("label", Label), ("description", Description), ("parameters", Parameters), ("code", Code), ("tests", Tests ?? "") })
                foreach (var (kind, pattern) in patterns)
                {
                    var remaining = budget - stopwatch.Elapsed;
                    if (remaining <= TimeSpan.Zero) return new PrivateData(findings, total, Incomplete: true);
                    foreach (Match match in Regex.Matches(value, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, remaining))
                    {
                        if (stopwatch.Elapsed >= budget) return new PrivateData(findings, total, Incomplete: true);
                        total++;
                        if (findings.Count < 50)
                            findings.Add(new Finding(kind, field, string.Concat(match.Value.Take(60).Select(character => char.IsControl(character) ? ' ' : character))));
                    }
                }
        }
        catch (RegexMatchTimeoutException)
        {
            return new PrivateData(findings, total, Incomplete: true);
        }
        return new PrivateData(findings, total);
    }
}
