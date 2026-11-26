using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Tests.Tools;

public sealed class PackExchangeTests
{
    private static string Vector(string name) => Path.Combine(AppContext.BaseDirectory, "Tools", "ExchangeVectors", name);

    private static PackExchange ManagedVector() => ToolShare.ParsePack(File.ReadAllBytes(Vector("valid-v2.mcptools.json")));
    private static JsonObject WireVector() => JsonNode.Parse(File.ReadAllText(Vector("valid-v2.mcptools.json")))!.AsObject();
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Test]
    public async Task LegacyVectorImportsAsLooseTools()
    {
        var bytes = File.ReadAllBytes(Vector("valid-v1.mcptools.json"));
        var entries = ToolShare.ParseFile(bytes, out var manifest);
        var entry = entries.Single();

        await Assert.That(manifest is null && entry.Refusal is null && entry.Share?.Pack is null).IsTrue();
        await Assert.That(entry.Share!.Name).IsEqualTo("read_schedule");
        var written = ToolShare.ToPackText([entry.Share]);
        await Assert.That(ToolShare.ParseFile(Bytes(written)).Single().Share!.Fingerprint()).IsEqualTo(entry.Share.Fingerprint());
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(bytes), JsonNode.Parse(written))).IsTrue();
    }

    [Test]
    public async Task V2VectorMatchesFrozenWireModelsAndCanonicalInputs()
    {
        var exchange = ManagedVector();
        var update = exchange.Tools[0];

        await Assert.That(exchange.Format).IsEqualTo(PackExchange.FormatName);
        await Assert.That(exchange.FormatVersion).IsEqualTo(PackExchange.Version);
        await Assert.That(exchange.Pack.Name).IsEqualTo("Cafe\u0301 🧰");
        await Assert.That(update.Form![3].Default).IsEqualTo(9007199254740993L);
        await Assert.That(exchange.Tools[1].Name).IsEqualTo("read_schedule");
        await Assert.That(ToolShare.StoredPng(exchange.Pack.Icon16!, 16).Length > 0).IsTrue();
        await Assert.That(ToolShare.StoredPng(exchange.Pack.Icon32!, 32).Length > 0).IsTrue();

        using var canonical = JsonDocument.Parse(File.ReadAllBytes(Vector("valid-v2.canonical.json")));
        var canonicalPack = canonical.RootElement.GetProperty("pack").GetString()!;
        await Assert.That(CodeSource.CodeHash(canonicalPack)).IsEqualTo(exchange.Fingerprint);
        var canonicalMembers = canonical.RootElement.GetProperty("members");
        await Assert.That(canonicalMembers.GetArrayLength()).IsEqualTo(exchange.Tools.Length);
        for (var index = 0; index < exchange.Tools.Length; index++)
            await Assert.That(CodeSource.CodeHash(canonicalMembers[index].GetString()!)).IsEqualTo(exchange.Tools[index].Fingerprint);
        var written = ToolShare.ToPackText(exchange);
        await Assert.That(written.Contains('\r') || written.EndsWith("\n\n", StringComparison.Ordinal)).IsFalse();
        await Assert.That(written.EndsWith('\n')).IsTrue();
        var roundTrip = ToolShare.ParsePack([0xef, 0xbb, 0xbf, .. Bytes(written)]);
        await Assert.That(ToolShare.ToPackText(roundTrip)).IsEqualTo(written);
        await Assert.That(ToolShare.CreatePack(exchange.Pack, exchange.Tools.Select(member => ToolShare.FromMember(member)).ToArray()).Fingerprint)
            .IsEqualTo(exchange.Fingerprint);
        var looseRefusal = Assert.Throws<ArgumentException>(() => ToolShare.ParseFile(Bytes(written)));
        await Assert.That(looseRefusal.Message).Contains("Install pack");
    }

    [Test]
    public async Task ForgedMemberRetainsOldFingerprintsAfterItsSourceChanges()
    {
        var valid = ToolJson.Deserialize<PackExchange>(File.ReadAllText(Vector("valid-v2.mcptools.json")));
        var forged = ToolJson.Deserialize<PackExchange>(File.ReadAllText(Vector("forged.mcptools.json")));
        var original = valid.Tools[0];
        var changed = forged.Tools[0];
        using var canonical = JsonDocument.Parse(File.ReadAllBytes(Vector("valid-v2.canonical.json")));
        var canonicalMember = canonical.RootElement.GetProperty("members")[0].GetString()!;
        var originalCode = CodeResultLimiter.ToJson(ToolDefinition.Normalize(original.Code));
        var changedCode = CodeResultLimiter.ToJson(ToolDefinition.Normalize(changed.Code));
        var forgedCanonicalMember = canonicalMember.Replace(originalCode, changedCode, StringComparison.Ordinal);

        await Assert.That(forged.Fingerprint).IsEqualTo(valid.Fingerprint);
        await Assert.That(changed.Fingerprint).IsEqualTo(original.Fingerprint);
        await Assert.That(canonicalMember).Contains(originalCode);
        await Assert.That(CodeSource.CodeHash(forgedCanonicalMember)).IsNotEqualTo(changed.Fingerprint);
        var refusal = Assert.Throws<ArgumentException>(() => ToolShare.ParsePack(File.ReadAllBytes(Vector("forged.mcptools.json"))));
        await Assert.That(refusal.Message).Contains("fingerprint");
    }

    [Test]
    public async Task OversizedVectorExceedsTheCollectionLimitByOneByte()
    {
        using var descriptor = JsonDocument.Parse(File.ReadAllBytes(Vector("oversized.json")));
        var baseFile = File.ReadAllBytes(Vector(descriptor.RootElement.GetProperty("base").GetString()!));
        var spaces = descriptor.RootElement.GetProperty("trailingSpaces").GetInt32();
        var bytes = new byte[checked(baseFile.Length + spaces)];
        baseFile.CopyTo(bytes, 0);
        bytes.AsSpan(baseFile.Length).Fill((byte)' ');

        await Assert.That(bytes.Length).IsEqualTo(descriptor.RootElement.GetProperty("bytes").GetInt32());
        await Assert.That(bytes.Length).IsEqualTo(ToolShare.MaxPackBytes + 1);
        var error = Assert.Throws<ArgumentException>(() => ToolShare.ParseFile(bytes));
        await Assert.That(error.Message).Contains("exceeds 16 MB");
        var managedError = Assert.Throws<ArgumentException>(() => ToolShare.ParsePack(bytes));
        await Assert.That(managedError.Message).Contains("exceeds 16 MB");
    }

    [Test]
    public async Task BridgeSerializesFalseSeparatelyFromAbsentFields()
    {
        var request = new PackReviewRequest("install", new PackSource(Sha256: new string('a', 64)), AllowDowngrade: false);
        var wire = ToolJson.Serialize(request);
        using var json = JsonDocument.Parse(wire);
        var root = json.RootElement;

        await Assert.That(root.GetProperty("allowDowngrade").GetBoolean()).IsFalse();
        await Assert.That(root.TryGetProperty("replaceModified", out _)).IsFalse();
        await Assert.That(root.GetProperty("source").GetProperty("sha256").GetString()).IsEqualTo(request.Source!.Sha256);
        await Assert.That(ToolJson.Deserialize<PackReviewRequest>(wire)).IsEqualTo(request);
    }

    [Test]
    [Arguments("envelope", "signature")]
    [Arguments("manifest", "icon")]
    [Arguments("member", "approval")]
    [Arguments("member", "lastArguments")]
    [Arguments("member", "localPath")]
    [Arguments("block", "preview")]
    [Arguments("column", "callback")]
    public async Task EveryObjectBoundaryRefusesExtraFields(string target, string property)
    {
        var wire = WireVector();
        var member = wire["tools"]![0]!;
        var node = target switch
        {
            "manifest" => wire["pack"]!,
            "member" => member,
            "block" => member["form"]![0]!,
            "column" => member["form"]![1]!["columns"]![0]!,
            _ => wire
        };
        node[property] = "untrusted";
        var refusal = Assert.Throws<ArgumentException>(() => ToolShare.ParsePack(Bytes(wire.ToJsonString())));
        await Assert.That(refusal.Message).Contains("unknown");
        await Assert.That(refusal.Message).DoesNotContain("untrusted");
    }

    [Test]
    [Arguments("\"formatVersion\": 2", "\"formatVersion\": 1, \"f\\u006frmatVersion\": 2")]
    [Arguments("\"publisher\": \"Studio\"", "\"publisher\": \"Other\", \"publisher\": \"Studio\"")]
    [Arguments("\"type\": \"integer\"", "\"type\": \"text\", \"type\": \"integer\"")]
    [Arguments("\"required\": true", "\"required\": null")]
    [Arguments("\"direction\": \"in\"", "\"direction\": \"in\", \"direction\": \"in\"")]
    [Arguments("\"sheet\": \"Doors\",", "\"sheet\": null,")]
    [Arguments("\"formatVersion\": 2", "\"formatVersion\": 02")]
    public async Task StrictReaderRejectsDuplicateNullAndMalformedTokens(string before, string after)
    {
        var wire = File.ReadAllText(Vector("valid-v2.mcptools.json"));
        var changed = wire.Replace(before, after, StringComparison.Ordinal);
        await Assert.That(changed).IsNotEqualTo(wire);
        Assert.Throws<ArgumentException>(() => ToolShare.ParsePack(Bytes(changed)));
    }

    [Test]
    public async Task ReaderEnforcesByteDepthAndSingleValueBoundaries()
    {
        var bytes = File.ReadAllBytes(Vector("valid-v2.mcptools.json"));
        var wire = Encoding.UTF8.GetString(bytes);
        Assert.Throws<ArgumentException>(() => ToolShare.ParsePack([.. bytes, 0xff]));
        Assert.Throws<ArgumentException>(() => ToolShare.ParsePack([.. bytes, .. Bytes("{}")]));
        Assert.Throws<ArgumentException>(() => ToolShare.ParsePack(Bytes(
            wire.Replace("\"pack\": {", "\"pack\": " + new string('[', 40) + "{}", StringComparison.Ordinal))));
        var padded = wire.Replace("\"name\": \"write_schedule\"", new string(' ', ToolShare.MaxFileBytes) + "\"name\": \"write_schedule\"", StringComparison.Ordinal);
        var refusal = Assert.Throws<ArgumentException>(() => ToolShare.ParsePack(Bytes(padded)));
        await Assert.That(refusal.Message).Contains("4 MB");
    }

    [Test]
    public async Task WhitespaceAndEscapingNormalizeButOrderAndUnicodeIdentityDoNot()
    {
        var original = ManagedVector();
        var equivalent = WireVector();
        equivalent["pack"]!["description"] = original.Pack.Description;
        equivalent["tools"]![0]!["code"] = original.Tools[0].Code;
        equivalent["tools"]![0]!["parameters"] = original.Tools[0].Parameters.Replace("9007199254740993", "9.007199254740993e15", StringComparison.Ordinal);
        var read = ToolShare.ParsePack(Bytes(equivalent.ToJsonString()));
        await Assert.That(read.Fingerprint).IsEqualTo(original.Fingerprint);
        var shares = original.Tools.Select(member => ToolShare.FromMember(member)).ToArray();
        await Assert.That(ToolShare.CreatePack(original.Pack, shares.AsEnumerable().Reverse().ToArray()).Fingerprint).IsNotEqualTo(original.Fingerprint);
        await Assert.That(ToolShare.CreatePack(original.Pack with { Name = original.Pack.Name.Normalize() }, shares).Fingerprint)
            .IsNotEqualTo(original.Fingerprint);
        var members = equivalent["tools"]!.AsArray();
        var moved = members[0];
        members.RemoveAt(0);
        members.Add(moved);
        Assert.Throws<ArgumentException>(() => ToolShare.ParsePack(Bytes(equivalent.ToJsonString())));
    }

    [Test]
    public async Task CanonicalJsonUsesOrdinalKeysAndEcmaScriptFloatFormatting()
    {
        var parsed = PackCanonicalJson.Parse("""
            {"\uE000":"last","\ud83e\uddf0":"second","ascii":[333333333.33333329,1E30,4.50,2e-3,1e-27,1e-6,1e-7,-0,5e-324]}
            """);
        await Assert.That(PackCanonicalJson.Write(parsed))
            .IsEqualTo("""{"ascii":[333333333.3333333,1e+30,4.5,0.002,1e-27,0.000001,1e-7,0,5e-324],"🧰":"second","":"last"}""");
    }

    [Test]
    [Arguments("\u0000")]
    [Arguments("\u000b")]
    [Arguments("\u0085")]
    [Arguments("\u2028")]
    [Arguments("\u2029")]
    [Arguments("\u202e")]
    [Arguments("\u200b")]
    [Arguments("\U000e0001")]
    public async Task DisplayFilterRunsBeforeSourceTrimmingAndInspectsNestedText(string character)
    {
        var original = ManagedVector();
        var share = ToolShare.FromMember(original.Tools[0]);
        var unsafeSchema = "{\"type\":\"object\",\"properties\":{\"limit\":{\"type\":\"string\",\"description\":" +
            JsonSerializer.Serialize(character) + "}}}";
        foreach (var unsafeShare in new[]
        {
            share with { Code = character + share.Code },
            share with { Label = "Label" + character },
            share with { Description = "Description" + character },
            share with { Parameters = unsafeSchema },
            share with { Form = [share.Form![0] with { Label = "Label" + character }] }
        })
            Assert.Throws<ArgumentException>(() => ToolShare.CreateMember(unsafeShare));
        Assert.Throws<ArgumentException>(() => ToolShare.CreatePack(original.Pack with { AiInstruction = "AI " + character }, [share]));
        await Assert.That(ToolShare.CreateMember(share with { Code = "\t\r\n" + share.Code }).Fingerprint)
            .IsEqualTo(original.Tools[0].Fingerprint);
    }

    [Test]
    public async Task RawEscapesCannotIntroduceUnpairedSurrogates()
    {
        var wire = File.ReadAllText(Vector("valid-v2.mcptools.json"))
            .Replace("Update café", "Bad\\ud800label", StringComparison.Ordinal);
        var refusal = Assert.Throws<ArgumentException>(() => ToolShare.ParsePack(Bytes(wire)));
        await Assert.That(refusal.Message).Contains("invalid Unicode");
    }

    [Test]
    [Arguments("missing_preview")]
    [Arguments("duplicate_name")]
    [Arguments("output_required")]
    [Arguments("wrong_role")]
    [Arguments("extension")]
    [Arguments("missing_input")]
    [Arguments("duplicate_binding")]
    [Arguments("sheet_on_csv")]
    [Arguments("duplicate_column")]
    [Arguments("wrong_unique_key")]
    [Arguments("wrong_choice_type")]
    [Arguments("below_minimum")]
    [Arguments("default_not_in_choices")]
    [Arguments("unknown_option")]
    [Arguments("out_of_range_integer")]
    [Arguments("legacy_preview_field")]
    public async Task WriterDoesNotSealInvalidFormModels(string scenario)
    {
        var share = ToolShare.FromMember(ManagedVector().Tools[0]);
        var form = share.Form!;
        switch (scenario)
        {
            case "missing_preview": share = share with { Form = form.Where(block => block.Kind != "preview").ToArray() }; break;
            case "duplicate_name": form[2] = form[2] with { Name = form[0].Name }; break;
            case "output_required": form[5] = form[5] with { Required = false }; break;
            case "wrong_role": form[2] = form[2] with { Required = true }; break;
            case "extension": form[0] = form[0] with { Extensions = [".xlsx", ".zip"] }; break;
            case "missing_input": form[1] = form[1] with { File = form[5].Name }; break;
            case "duplicate_binding": share = share with { Form = [.. form, form[1] with { Name = "other_rows" }] }; break;
            case "sheet_on_csv": form[0] = form[0] with { Extensions = [".csv"] }; break;
            case "duplicate_column": form[1] = form[1] with { Columns = [form[1].Columns![0], form[1].Columns![0]] }; break;
            case "wrong_unique_key": form[1] = form[1] with { UniqueKey = "other" }; break;
            case "wrong_choice_type": form[3] = form[3] with { Choices = ["9007199254740993"] }; break;
            case "below_minimum": form[3] = form[3] with { Choices = [9007199254740992L] }; break;
            case "default_not_in_choices": form[3] = form[3] with { Choices = [long.MaxValue] }; break;
            case "unknown_option": form[3] = form[3] with { Name = "unknown" }; break;
            case "out_of_range_integer": share = share with { Parameters = share.Parameters.Replace("9223372036854775807", "9223372036854775808", StringComparison.Ordinal) }; break;
            case "legacy_preview_field": form[4] = form[4] with { Preview = true }; break;
        }
        var refusal = Assert.Throws<ArgumentException>(() => ToolShare.CreateMember(share));
        await Assert.That(refusal.Message).DoesNotContain("fingerprint");
    }

    [Test]
    public async Task IconValidationChecksCanonicalBase64SizeAndCompletePng()
    {
        var exchange = ManagedVector();
        var member = ToolShare.FromMember(exchange.Tools[0]);
        var png = Convert.FromBase64String(member.Icon16);
        var crcCorrupt = png.ToArray();
        crcCorrupt[^1] ^= 1;
        foreach (var invalid in new[]
        {
            member.Icon32, "    " + member.Icon16, "data:image/png;base64," + member.Icon16,
            Convert.ToBase64String(png[..33]), Convert.ToBase64String(crcCorrupt), Convert.ToBase64String([.. png, 0]),
            Convert.ToBase64String(new byte[64 * 1024 + 1])
        })
            Assert.Throws<ArgumentException>(() => ToolShare.CreateMember(member with { Icon16 = invalid }));
        var single = ToolShare.CreateMember(member with { Icon32 = "" });
        await Assert.That(single.Icon16).IsEqualTo(member.Icon16);
        await Assert.That(single.Icon32).IsNull();
    }

    [Test]
    public async Task SmallPngRejectsAnOversizedInflatedMetadataChunk()
    {
        using var vector = JsonDocument.Parse(File.ReadAllBytes(Vector("oversized-png.json")));
        var root = vector.RootElement;
        var icon = root.GetProperty("icon16").GetString()!;
        await Assert.That(root.GetProperty("inflatedTextBytes").GetInt32()).IsEqualTo(65537);
        await Assert.That(Convert.FromBase64String(icon).Length).IsLessThan(1024);
        Assert.Throws<ArgumentException>(() => ToolPresentationStore.ValidatePackPng(icon, 16));
    }

    [Test]
    public async Task ReviewCarriesNormalizedSourceSchemaFormAndOriginalIdentity()
    {
        var exchange = ManagedVector();
        var member = exchange.Tools[0];
        var identity = new PackIdentity(exchange.Pack.Id, exchange.Pack.Version, exchange.Fingerprint);
        var review = new PackReview("install", "review", [new PackReviewMember(member.Name, "local_name", false, "install", After: member)],
            [], false, [], 0, identity, exchange.Pack, PublisherTrust: "unverified", Compatible: true);
        using var document = JsonDocument.Parse(ToolJson.Serialize(review));
        var row = document.RootElement.GetProperty("members")[0];
        var definition = row.GetProperty("after");
        await Assert.That(row.GetProperty("originalName").GetString()).IsEqualTo(member.Name);
        await Assert.That(row.GetProperty("finalName").GetString()).IsEqualTo("local_name");
        await Assert.That(row.TryGetProperty("before", out _)).IsFalse();
        await Assert.That(definition.GetProperty("code").GetString()).IsEqualTo(member.Code);
        await Assert.That(definition.GetProperty("parameters").GetString()).IsEqualTo(member.Parameters);
        await Assert.That(definition.GetProperty("form")[3].GetProperty("default").GetInt64()).IsEqualTo(9007199254740993L);
    }

    [Test]
    public async Task ProductVersionAndPinsAreHardGatesAndUntestedYearIsOnlyAWarning()
    {
        var exchange = ManagedVector();
        var shares = exchange.Tools.Select(member => ToolShare.FromMember(member)).ToArray();
        Assert.Throws<ArgumentException>(() => ToolShare.CheckPackCompatibility(exchange, "2.2.0-rc.1", 2026));
        await Assert.That(ToolShare.CheckPackCompatibility(exchange, "2.2.0+now", 2026).Length).IsEqualTo(0);
        await Assert.That(ToolShare.CheckPackCompatibility(exchange, "2.2.1", 2025).Single()).Contains("2025");
        var reserved = ToolShare.CreatePack(exchange.Pack with { Id = "modelmcp.schedules", RevitYears = [] }, shares);
        Assert.Throws<ArgumentException>(() => ToolShare.CheckPackCompatibility(reserved, "2.2.1", 2025, exchange.Fingerprint));
        await Assert.That(ToolShare.CheckPackCompatibility(reserved, "2.2.1", 2025, reserved.Fingerprint).Length).IsEqualTo(0);
        await Assert.That(PackManifest.CompareVersions("1.2.3-alpha.2", "1.2.3-alpha.10")).IsLessThan(0);
        await Assert.That(PackManifest.CompareVersions("1.2.3-9", "1.2.3-a")).IsLessThan(0);
        await Assert.That(PackManifest.CompareVersions("1.2.3", "1.2.3-beta")).IsGreaterThan(0);
        await Assert.That(PackManifest.CompareVersions("1.2.3+one", "1.2.3+two")).IsEqualTo(0);
    }

    [Test]
    [Arguments("version")]
    [Arguments("minimum")]
    [Arguments("id")]
    [Arguments("credentials")]
    [Arguments("insecure")]
    [Arguments("bad_years")]
    [Arguments("duplicate_years")]
    [Arguments("too_many_lines")]
    [Arguments("too_many_characters")]
    public async Task ManifestRejectsInvalidContentBeforeFingerprinting(string scenario)
    {
        var exchange = ManagedVector();
        var manifest = scenario switch
        {
            "version" => exchange.Pack with { Version = "2.2.0-01" },
            "minimum" => exchange.Pack with { MinProductVersion = null },
            "id" => exchange.Pack with { Id = "Office.Schedules" },
            "credentials" => exchange.Pack with { Homepage = "https://@example.org" },
            "insecure" => exchange.Pack with { PublisherUrl = "http://example.org" },
            "bad_years" => exchange.Pack with { RevitYears = [999, 2026] },
            "duplicate_years" => exchange.Pack with { RevitYears = [2026, 2026] },
            "too_many_lines" => exchange.Pack with { AiInstruction = "A" + string.Concat(Enumerable.Repeat("\r\nA", 8)) },
            _ => exchange.Pack with { AiInstruction = new string('a', 513) }
        };
        var refusal = Assert.Throws<ArgumentException>(() => ToolShare.CreatePack(manifest, [ToolShare.FromMember(exchange.Tools[0])]));
        await Assert.That(refusal.Message).DoesNotContain("fingerprint");
    }
}
