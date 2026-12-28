using System.Text;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class MyToolsTests
{
    private const string Schema = """
        {"type":"object","properties":{"label":{"type":"string","maxLength":4,"enum":["test","ok"]},"count":{"type":"integer","minimum":1,"maximum":10},"size":{"type":"number","minimum":0},"enabled":{"type":"boolean"}},"required":["count"],"additionalProperties":false}
        """;

    private static ToolDefinition Definition(string name = "my_tool", string code = "return 1;") => new()
    {
        Name = name,
        Description = "Test tool",
        Parameters = Schema,
        Code = ToolDefinition.Normalize(code),
        Revision = ToolDefinition.Hash(code),
        Mode = "action",
        TestedRevitYears = [2022, 2027],
        Created = "2026-10-26T00:00:00Z",
        Author = "test"
    };

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task References_UseBoundIdentityAndExcludeOtherExtensionOwners(bool merged)
    {
        var owner = new CodeSource.AssemblyReference(
            merged ? "RevitModelMcp, Version=1.0.0.0" : "Nice3point.Revit.Extensions, Version=2027.0.0.0",
            "/ours/owner.dll", true);
        var foreign = new CodeSource.AssemblyReference("Nice3point.Revit.Extensions, Version=2026.0.0.0", "/foreign/extensions.dll", true);
        var otherMerged = new CodeSource.AssemblyReference("OtherAddin, Version=1.0.0.0", "/foreign/merged.dll", true);
        var duplicate = owner with { Location = "/foreign/same-identity.dll" };
        var framework = new CodeSource.AssemblyReference("System.Runtime, Version=8.0.0.0", "/framework/runtime.dll");
        var references = CodeSource.SelectReferences([foreign, otherMerged, duplicate, framework, owner,
            framework with { Location = "/duplicate/runtime.dll" }], [owner]);
        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references[0]).IsEqualTo(owner);
        await Assert.That(references[1]).IsEqualTo(framework);
    }

    [Test]
    public async Task References_DeduplicateSimpleNamesAcrossVersionsAndFileNames()
    {
        var owner = new CodeSource.AssemblyReference("RevitModelMcp, Version=1.0.0.0", "/ours/addin.dll", true);
        var bound = new CodeSource.AssemblyReference("RevitAPI, Version=27.0.0.0", "/ours/api.dll");
        var foreign = new CodeSource.AssemblyReference("RevitAPI, Version=26.0.0.0", "/foreign/RevitAPI.dll");
        var references = CodeSource.SelectReferences([foreign, bound, owner], [owner, bound]);
        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references[1]).IsEqualTo(bound);
    }

    [Test]
    [Arguments(true, "auto")]
    [Arguments(false, "auto")]
    [Arguments(true, "group")]
    [Arguments(false, "group")]
    public async Task ReadOnlyLock_RefusesSavedReadToolsAndExecuteCodeRegardlessOfDryRun(bool dryRun, string transaction)
    {
        var readTool = ActionJobParser.Parse("run-tool", new ControlJobContract
        {
            Name = "read_tool",
            ToolMode = "read",
            Transaction = transaction,
            DryRun = dryRun
        });
        var code = ActionJobParser.Parse("execute-code", new ControlJobContract
        {
            Code = "return 1;",
            Transaction = transaction,
            DryRun = dryRun
        });
        await Assert.That(readTool.Error).IsNull();
        await Assert.That(code.Error).IsNull();
        await Assert.That(ReadOnlyGatePolicy.RefusesSubmission(readTool.Command)).IsTrue();
        await Assert.That(ReadOnlyGatePolicy.RefusesSubmission(code.Command)).IsTrue();
    }

    [Test]
    public async Task Hash_NormalizesLineEndingsAndOuterWhitespace()
    {
        await Assert.That(ToolDefinition.Hash(" \r\nreturn 1;\r\n")).IsEqualTo(ToolDefinition.Hash("return 1;\n"));
        await Assert.That(ToolDefinition.Hash("return 2;")).IsNotEqualTo(ToolDefinition.Hash("return 1;"));
        await Assert.That(ToolDefinition.Hash("abc")).IsEqualTo(CodeSource.CodeHash("abc\n"));
    }

    [Test]
    public async Task Arguments_ReturnTypedValues()
    {
        var args = ToolArguments.Validate(Schema, """{"label":"ok","count":2,"size":1.5,"enabled":true}""");
        await Assert.That(args["label"]).IsEqualTo("ok");
        await Assert.That(args["count"]).IsEqualTo(2L);
        await Assert.That(args["size"]).IsEqualTo(1.5);
        await Assert.That((bool)args["enabled"]).IsTrue();
    }

    [Test]
    [Arguments("{}", "required")]
    [Arguments("{\"count\":0}", "minimum")]
    [Arguments("{\"count\":11}", "maximum")]
    [Arguments("{\"count\":1.5}", "integer")]
    [Arguments("{\"count\":true}", "integer")]
    [Arguments("{\"count\":1,\"label\":\"wrong\"}", "maxLength")]
    [Arguments("{\"count\":1,\"label\":\"no\"}", "enum")]
    [Arguments("{\"count\":1,\"other\":0}", "unknown")]
    [Arguments("{\"count\":1,\"enabled\":\"true\"}", "boolean")]
    [Arguments("{\"count\":1,\"size\":null}", "number")]
    [Arguments("{\"count\":1,\"count\":2}", "Duplicate")]
    public async Task Arguments_RejectInvalidValuesWithClearErrors(string json, string message)
    {
        var error = Capture(() => ToolArguments.Validate(Schema, json));
        await Assert.That(error).Contains(message);
    }

    [Test]
    [Arguments("{}", "required parameter is missing.")]
    [Arguments("{\"count\":\"wrong\"}", "expected integer.")]
    [Arguments("{\"count\":0}", "below minimum.")]
    [Arguments("{\"count\":11}", "above maximum.")]
    [Arguments("{\"count\":3}", "value is not in enum.")]
    [Arguments("{\"count\":9223372036854775808}", "integer must fit Int64.")]
    public async Task Arguments_ErrorsKeepPropertyKeysWhenTitlesArePresent(string json, string message)
    {
        var schema = """
            {"type":"object","properties":{"count":{"type":"integer","title":"Wall count","minimum":1,"maximum":10,"enum":[1,2]}},"required":["count"]}
            """;
        await Assert.That(Capture(() => ToolArguments.Validate(schema, json))).IsEqualTo("args.count: " + message);
    }

    [Test]
    public async Task Arguments_StringLengthErrorsKeepPropertyKeysWhenTitlesArePresent()
    {
        var schema = """
            {"type":"object","properties":{"label":{"type":"string","title":"Display text","maxLength":2}}}
            """;
        await Assert.That(Capture(() => ToolArguments.Validate(schema, """{"label":"long"}""")))
            .IsEqualTo("args.label: exceeds maxLength.");
    }

    [Test]
    [Arguments(6, false)]
    [Arguments(7, false)]
    [Arguments(8, false)]
    [Arguments(8, true)]
    public async Task Parsing_AcceptsExistingDepthQuota(int depth, bool objects)
    {
        var nested = objects ? "{}" : "[]";
        for (var level = 2; level < depth; level++)
            nested = objects ? "{\"value\":" + nested + "}" : "[" + nested + "]";
        var json = "{\"type\":" + nested + "}";
        await Assert.That(ToolArguments.Title(json)).IsNull();
        await Assert.That(() => ToolArguments.ValidateSchema(json))
            .Throws<ArgumentException>().WithMessage("parameters.type must be object.");
        await Assert.That(() => ToolArguments.Validate(
                """{"type":"object","properties":{"type":{"type":"string"}}}""", json))
            .Throws<ArgumentException>().WithMessage("args.type: expected string.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Parsing_RefusesOneLevelBeyondExistingDepthQuota(bool objects)
    {
        var nested = objects ? "{}" : "[]";
        for (var level = 2; level < 9; level++)
            nested = objects ? "{\"value\":" + nested + "}" : "[" + nested + "]";
        var json = "{\"type\":" + nested + "}";
        await Assert.That(() => ToolArguments.ValidateSchema(json))
            .Throws<ArgumentException>().WithMessage("parameters: The value is nested deeper than 8 levels.");
        await Assert.That(() => ToolArguments.Validate(Schema, json))
            .Throws<ArgumentException>().WithMessage("args: The value is nested deeper than 8 levels.");
        await Assert.That(() => ToolArguments.Title(json))
            .Throws<ArgumentException>().WithMessage("parameters: The value is nested deeper than 8 levels.");
    }

    [Test]
    public async Task Parsing_IgnoresBracketsInsideStrings()
    {
        const string json = """{"type":"object","description":"[[[[[[[[[[[[{{{{{{{{"}""";
        await Assert.That(() => ToolArguments.ValidateSchema(json))
            .Throws<ArgumentException>().WithMessage("parameters: unsupported schema keyword \"description\". Supported: type, title, properties, required, additionalProperties.");
        ToolArguments.ValidateSchema("""{"type":"object","properties":{"value":{"type":"string","description":"[[[[[[[[[[[[{{{{{{{{"}}}""");
    }

    [Test]
    [Arguments("{\"type\":}")]
    [Arguments("{\"description\":\"[[[[[[[[[[[[{{{{{{{{\",\"type\":}")]
    [Arguments("{\"description\":\"escaped \\\"[[[[[[[[[[[[{{{{{{{{\\\\\",\"type\":}")]
    public async Task Parsing_PreservesMalformedJsonRefusal(string json)
    {
        await Assert.That(() => ToolArguments.ValidateSchema(json))
            .Throws<System.Xml.XmlException>().WithMessage("Encountered unexpected character '}'.");
        await Assert.That(() => ToolArguments.Validate(Schema, json))
            .Throws<System.Xml.XmlException>().WithMessage("Encountered unexpected character '}'.");
    }

    [Test]
    public async Task Schema_RefusesExcessiveDepthWithinByteLimit()
    {
        var schema = "{\"type\":" + new string('[', 30000) + "0" + new string(']', 30000) + "}";
        await Assert.That(Encoding.UTF8.GetByteCount(schema) < 65536).IsTrue();
        await Assert.That(() => ToolArguments.ValidateSchema(schema))
            .Throws<ArgumentException>().WithMessage("parameters: The value is nested deeper than 8 levels.");
        await Assert.That(() => (Definition() with { Parameters = schema }).Validate())
            .Throws<ArgumentException>().WithMessage("parameters: The value is nested deeper than 8 levels.");
    }

    [Test]
    public async Task Arguments_RefuseExcessiveDepthWithinByteLimit()
    {
        var arguments = "{\"count\":" + new string('[', 30000) + "0" + new string(']', 30000) + "}";
        await Assert.That(Encoding.UTF8.GetByteCount(arguments) < 65536).IsTrue();
        await Assert.That(() => ToolArguments.Validate(Schema, arguments))
            .Throws<ArgumentException>().WithMessage("args: The value is nested deeper than 8 levels.");
    }

    [Test]
    public async Task Schema_AcceptsPrimitiveEnumsWithinDepthQuota()
    {
        ToolArguments.ValidateSchema(Schema);
        var arguments = ToolArguments.Validate(Schema, """{"count":1,"label":"test"}""");
        await Assert.That(arguments["label"]).IsEqualTo("test");
    }

    [Test]
    [Arguments("{\"type\":\"array\"}")]
    [Arguments("{\"type\":\"object\",\"additionalProperties\":true}")]
    [Arguments("{\"type\":\"object\",\"required\":[\"missing\"]}")]
    [Arguments("{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"object\"}}}")]
    [Arguments("{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\",\"pattern\":\".*\"}}}")]
    [Arguments("{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\",\"maxLength\":-1}}}")]
    [Arguments("{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"number\",\"minimum\":2,\"maximum\":1}}}")]
    [Arguments("{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"integer\",\"enum\":[true]}}}")]
    public async Task Schema_RejectsUnsupportedOrInconsistentRules(string schema)
    {
        await Assert.That(Capture(() => ToolArguments.ValidateSchema(schema)).Length > 0).IsTrue();
    }

    [Test]
    public async Task Schema_AcceptsTitlesAndTrimsRootTitle()
    {
        var schema = """{"type":"object","title":" Color by System parameter ","properties":{"count":{"type":"integer","title":" Wall count "}}}""";
        ToolArguments.ValidateSchema(schema);
        await Assert.That(ToolArguments.Title(schema)).IsEqualTo("Color by System parameter");
        await Assert.That(ToolArguments.Title(Schema)).IsNull();
        ToolArguments.ValidateSchema(CodeResultLimiter.ToJson(new Dictionary<string, object>
        {
            ["type"] = "object",
            ["title"] = " " + new string('x', 80) + " "
        }));
    }

    [Test]
    [Arguments("\"\"", "must be 1 to 80 characters of text.")]
    [Arguments("\"   \"", "must be 1 to 80 characters of text.")]
    [Arguments("\"bad\\nlabel\"", "must not contain line breaks or control characters.")]
    [Arguments("\"\\tlabel\"", "must not contain line breaks or control characters.")]
    [Arguments("\"bad\\rlabel\"", "must not contain line breaks or control characters.")]
    [Arguments("\"bad\\u2028label\"", "must not contain line breaks or control characters.")]
    [Arguments("\"bad\\u2029label\"", "must not contain line breaks or control characters.")]
    [Arguments("\"bad\\u200blabel\"", "must be 1 to 80 characters of text.")]
    [Arguments("42", "must be 1 to 80 characters of text.")]
    [Arguments("true", "must be 1 to 80 characters of text.")]
    [Arguments("null", "must be 1 to 80 characters of text.")]
    [Arguments("[]", "must be 1 to 80 characters of text.")]
    [Arguments("{}", "must be 1 to 80 characters of text.")]
    [Arguments("\"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\"", "must be 1 to 80 characters of text.")]
    public async Task Schema_RejectsInvalidTitlesAtBothLevels(string title, string message)
    {
        await Assert.That(Capture(() => ToolArguments.ValidateSchema(
            "{\"type\":\"object\",\"title\":" + title + "}", rejectTitleLineSeparators: true)))
            .IsEqualTo("parameters.title " + message);
        await Assert.That(Capture(() => ToolArguments.ValidateSchema(
            "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\",\"title\":" + title + "}}}", rejectTitleLineSeparators: true)))
            .IsEqualTo("parameters.count.title " + message);
    }

    [Test]
    [Arguments("{\"type\":\"object\",\"default\":{}}", "parameters: unsupported schema keyword \"default\". Supported: type, title, properties, required, additionalProperties.")]
    [Arguments("{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\",\"default\":1}}}", "parameters.count: unsupported schema keyword \"default\". Supported: type, title, description, enum, minimum, maximum, maxLength.")]
    [Arguments("{\"type\":\"object\",\"pattern\":\".*\",\"default\":{},\"$schema\":\"url\"}", "parameters: unsupported schema keyword \"$schema\", \"default\", \"pattern\". Supported: type, title, properties, required, additionalProperties.")]
    [Arguments("{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\",\"pattern\":\".*\",\"default\":1}}}", "parameters.count: unsupported schema keyword \"default\", \"pattern\". Supported: type, title, description, enum, minimum, maximum, maxLength.")]
    public async Task Schema_ListsUnsupportedAndSupportedKeywords(string schema, string expected)
    {
        await Assert.That(Capture(() => ToolArguments.ValidateSchema(schema))).IsEqualTo(expected);
    }

    [Test]
    public async Task Schema_BoundsAndSanitizesUnsupportedKeywordMessages()
    {
        var schema = new Dictionary<string, object> { ["type"] = "object" };
        for (var index = 0; index < 10; index++)
            schema[index + new string('x', 1000) + "\n\u200b"] = true;
        var error = Capture(() => ToolArguments.ValidateSchema(CodeResultLimiter.ToJson(schema)));
        await Assert.That(error.Length < 400).IsTrue();
        await Assert.That(error).Contains(", ...");
        await Assert.That(error.Any(char.IsControl)).IsFalse();
        await Assert.That(Capture(() => ToolArguments.ValidateSchema(
            "{\"type\":\"object\",\"bad\\n\\u200bkeyword\":true}")))
            .Contains("\"bad??keyword\"");
    }

    [Test]
    [Arguments("aa")]
    [Arguments("My_tool")]
    [Arguments("../tool")]
    [Arguments("tool\n")]
    [Arguments("a12345678901234567890123456789012345678901234567890")]
    public async Task Definition_RejectsUnsafeNames(string name)
    {
        await Assert.That(Capture(() => Definition(name).Validate())).Contains("name must match");
    }

    [Test]
    [Arguments("con")]
    [Arguments("prn")]
    [Arguments("aux")]
    [Arguments("nul")]
    [Arguments("com1")]
    [Arguments("com2")]
    [Arguments("com3")]
    [Arguments("com4")]
    [Arguments("com5")]
    [Arguments("com6")]
    [Arguments("com7")]
    [Arguments("com8")]
    [Arguments("com9")]
    [Arguments("lpt1")]
    [Arguments("lpt2")]
    [Arguments("lpt3")]
    [Arguments("lpt4")]
    [Arguments("lpt5")]
    [Arguments("lpt6")]
    [Arguments("lpt7")]
    [Arguments("lpt8")]
    [Arguments("lpt9")]
    public async Task Definition_RejectsReservedWindowsDeviceNames(string name)
    {
        await Assert.That(Capture(() => Definition(name).Validate())).Contains("reserved Windows device name");
    }

    [Test]
    [Arguments("console")]
    [Arguments("com0")]
    [Arguments("com10")]
    [Arguments("lpt0")]
    [Arguments("lpt10")]
    [Arguments("nul_tool")]
    public async Task Definition_AcceptsNamesSimilarToReservedDevices(string name)
    {
        Definition(name).Validate();
        await Assert.That(Definition(name).Name).IsEqualTo(name);
    }

    [Test]
    public async Task Definition_EnforcesUtf8ByteLimitAndModes()
    {
        var valid = Definition(code: new string('a', ToolStore.MaxSourceBytes - 1));
        valid.Validate();
        await Assert.That(Encoding.UTF8.GetByteCount(valid.Code)).IsEqualTo(ToolStore.MaxSourceBytes);
        await Assert.That(Capture(() => (valid with { Code = valid.Code + "a" }).Validate())).Contains("256 KB");
        await Assert.That(Capture(() => (valid with { Code = new string('é', ToolStore.MaxSourceBytes / 2 + 1) }).Validate())).Contains("256 KB");
        await Assert.That(Capture(() => (valid with { Mode = "unknown" }).Validate())).Contains("mode");
        await Assert.That(Capture(() => (valid with { TestedRevitYears = [2021] }).Validate())).Contains("years");
    }

    [Test]
    public async Task Store_PersistsRevisionsAndActivePointerAndDeletes()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolStore(folder);
            await Assert.That(store.List().Count).IsEqualTo(0);
            var initial = Definition();
            store.Save(initial);
            var updated = Definition(code: "return 2;");
            store.Save(updated);
            var reopened = new ToolStore(folder);
            await Assert.That(ToolJson.Serialize(reopened.Get(initial.Name))).IsEqualTo(ToolJson.Serialize(updated));
            await Assert.That(File.Exists(Path.Combine(folder, initial.Name, initial.Revision + ".json"))).IsTrue();
            await Assert.That(File.ReadAllText(Path.Combine(folder, initial.Name, "active"))).IsEqualTo(updated.Revision);
            await Assert.That(store.List().Count).IsEqualTo(1);
            await Assert.That(Directory.GetFiles(folder, "*.tmp", SearchOption.AllDirectories).Length).IsEqualTo(0);
            await Assert.That(Capture(() => reopened.Delete(initial.Name, initial.ApprovalBinding()))).Contains("The tool changed");
            reopened.Delete(initial.Name, updated.ApprovalBinding());
            await Assert.That(store.List().Count).IsEqualTo(0);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Test]
    [Arguments('\u2028')]
    [Arguments('\u2029')]
    public async Task Store_LoadsLegacyTitleLineSeparatorsButRefusesNewSaves(char separator)
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolStore(folder);
            var initial = Definition();
            store.Save(initial);
            var legacy = initial with
            {
                Parameters = CodeResultLimiter.ToJson(new Dictionary<string, object>
                {
                    ["type"] = "object",
                    ["title"] = $"Old{separator}title",
                    ["properties"] = new Dictionary<string, object>
                    {
                        ["count"] = new Dictionary<string, object>
                        {
                            ["type"] = "integer",
                            ["title"] = $"Old{separator}count"
                        }
                    }
                })
            };
            var payload = legacy.ApprovalPayload();
            using var signature = new System.Security.Cryptography.HMACSHA256(File.ReadAllBytes(Path.Combine(folder, ".approval-key")));
            File.WriteAllText(Path.Combine(folder, legacy.Name, legacy.Revision + ".json"), payload);
            File.WriteAllText(Path.Combine(folder, legacy.Name, legacy.Revision + ".approved"),
                Convert.ToBase64String(signature.ComputeHash(Encoding.UTF8.GetBytes(payload))));

            var loaded = store.Get(legacy.Name);
            await Assert.That(loaded.Parameters).IsEqualTo(legacy.Parameters);
            await Assert.That(store.List().Count).IsEqualTo(1);
            await Assert.That(new ToolParameterForm(loaded.Parameters).Fields.Single().Label).IsEqualTo($"Old{separator}count");
            await Assert.That(ToolArguments.Validate(loaded.Parameters, """{"count":1}""")["count"]).IsEqualTo(1L);
            await Assert.That(() => store.Save(legacy)).Throws<ArgumentException>()
                .WithMessage("parameters.title must not contain line breaks or control characters.");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Test]
    [Arguments("code")]
    [Arguments("mode")]
    [Arguments("parameters")]
    [Arguments("revision")]
    public async Task Store_RefusesTamperedDefinition(string field)
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolStore(folder);
            var definition = Definition();
            store.Save(definition);
            var changed = field switch
            {
                "code" => definition with { Code = "return 999;" },
                "mode" => definition with { Mode = "read" },
                "parameters" => definition with { Parameters = "{\"type\":\"object\"}" },
                _ => definition with { Revision = new string('0', 64) }
            };
            File.WriteAllText(Path.Combine(folder, definition.Name, definition.Revision + ".json"), ToolJson.Serialize(changed));
            await Assert.That(Capture(() => store.Get(definition.Name))).Contains("revision not approved");
        }
        finally { Directory.Delete(folder, true); }
    }

    [Test]
    public async Task Store_Enforces200ToolsButAllowsRevisionUpdate()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolStore(folder);
            for (var index = 0; index < ToolStore.MaxTools; index++) store.Save(Definition("tool_" + index));
            await Assert.That(Capture(() => store.Save(Definition("tool_extra")))).Contains("200");
            store.Save(Definition("tool_0", "return 2;"));
            await Assert.That(store.List().Count).IsEqualTo(200);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Test]
    public async Task Tests_RoundTripThroughTheStoreAndStayReadableForOlderVersions()
    {
        const string cases = """[{"name":"counts walls","args":{"count":1}}]""";
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolStore(folder);
            var tool = Definition() with { Tests = cases };
            store.Save(tool);
            await Assert.That(new ToolStore(folder).Get(tool.Name).Tests).IsEqualTo(cases);

            // An older version verifies the raw text and then reads a contract without the new field.
            var file = Path.Combine(folder, tool.Name, tool.Revision + ".json");
            var payload = File.ReadAllText(file);
            using var signature = new System.Security.Cryptography.HMACSHA256(File.ReadAllBytes(Path.Combine(folder, ".approval-key")));
            await Assert.That(Convert.ToBase64String(signature.ComputeHash(Encoding.UTF8.GetBytes(payload))))
                .IsEqualTo(File.ReadAllText(Path.ChangeExtension(file, ".approved")));
            var legacy = ToolJson.Deserialize<LegacyToolDefinition>(payload);
            await Assert.That(legacy.Name).IsEqualTo(tool.Name);
            await Assert.That(legacy.Code).IsEqualTo(tool.Code);

            File.WriteAllText(file, payload.Replace("counts walls", "counts doors", StringComparison.Ordinal));
            await Assert.That(Capture(() => store.Get(tool.Name))).Contains("not approved");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Test]
    public async Task Tests_AreAbsentFromPayloadsOfToolsWithoutCases()
    {
        await Assert.That(Definition().ApprovalPayload()).DoesNotContain("\"tests\"");
        await Assert.That(ToolJson.Deserialize<ToolDefinition>(Definition().ApprovalPayload()).Tests).IsNull();
    }

    [Test]
    public async Task Tests_NeedTheSameConfirmationAsTheTool()
    {
        var tool = Definition() with { Tests = """[{"name":"one"}]""" };
        var changed = tool with { Tests = """[{"name":"two"}]""" };
        await Assert.That(changed.ApprovalBinding()).IsNotEqualTo(tool.ApprovalBinding());
        await Assert.That((tool with { Tests = null }).ApprovalBinding()).IsNotEqualTo(tool.ApprovalBinding());
        await Assert.That(ToolSession.SaveText(changed, tool)).Contains("Test cases: 1 (changed).");
        await Assert.That(ToolSession.SaveText(tool, Definition())).Contains("Test cases: 1 (new).");
        await Assert.That(ToolSession.SaveText(tool, tool)).Contains("Test cases: 1 (unchanged).");
        await Assert.That(ToolSession.SaveText(Definition(), tool)).Contains("Removes the stored test cases.");
        await Assert.That(ToolSession.SaveText(Definition(), Definition())).DoesNotContain("est cases");
    }

    [Test]
    public async Task RunBinding_RefusesAnotherDefinitionThanTheOneThatWasRead()
    {
        var read = Definition() with { Tests = """[{"name":"one"}]""" };
        read.RequireBinding(null);
        (read with { Created = "later", Author = "other" }).RequireBinding(read.ApprovalBinding());
        foreach (var changed in new[] { Definition(code: "return 2;"), read with { Parameters = "{\"type\":\"object\"}" }, read with { Tests = null } })
            await Assert.That(Capture(() => changed.RequireBinding(read.ApprovalBinding()))).Contains("Nothing ran");
        var parsed = ControlJobParser.Parse("""{"command":"run-tool","name":"my_tool","toolArgs":"{}","toolBinding":"abc"}""");
        await Assert.That(parsed.Action!.ToolBinding).IsEqualTo("abc");
    }

    [Test]
    public async Task Tests_HashShowsThatPathRedactionRewroteTheCases()
    {
        const string cases = """[{"name":"case","args":{"file":"C:\\Clients\\Tower.rvt"}}]""";
        var response = CommandResponse<ActionResultData>.Ok("get-tool", new ActionResultData
        {
            Tool = Definition() with { Tests = cases },
            TestsHash = CodeSource.CodeHash(cases)
        }, 0);
        var plain = CommandResponseJsonSerializer.Serialize(response);
        await Assert.That(Received(plain)).IsTrue();
        await Assert.That(Received(CommandResponseJsonSerializer.RedactPaths(plain))).IsFalse();

        static bool Received(string json)
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var data = document.RootElement.GetProperty("data");
            return CodeSource.CodeHash(data.GetProperty("tool").GetProperty("tests").GetString()!) == data.GetProperty("testsHash").GetString();
        }
    }

    [Test]
    public async Task Tests_OmittedKeepsStoredCasesAndEmptyRemovesThem()
    {
        const string stored = """[{"name":"stored"}]""";
        const string incoming = """[{"name":"new"}]""";
        await Assert.That(ToolTestCases.Merge(null, stored)).IsEqualTo(stored);
        await Assert.That(ToolTestCases.Merge("[]", stored)).IsNull();
        await Assert.That(ToolTestCases.Merge(incoming, stored)).IsEqualTo(incoming);
        var parsed = ControlJobParser.Parse("""{"command":"save-tool","name":"my_tool","toolTests":"[{\"name\":\"new\"}]"}""");
        await Assert.That(parsed.Action!.ToolTests).IsEqualTo(incoming);
    }

    [Test]
    [Arguments("")]
    [Arguments("[]")]
    [Arguments("{}")]
    [Arguments("[1]")]
    [Arguments("""[{"args":{}}]""")]
    [Arguments("""[{"name":" "}]""")]
    [Arguments("""[{"name":"a"},{"name":"a"}]""")]
    [Arguments("""[{"name":"a\u202eb"}]""")]
    public async Task Tests_RefuseInvalidStoredCases(string cases)
    {
        await Assert.That(() => (Definition() with { Tests = cases }).Validate()).Throws<ArgumentException>();
    }

    [Test]
    public async Task Tests_AreLimitedTo50CasesAnd64Kilobytes()
    {
        static string Cases(int count) => "[" + string.Join(",", Enumerable.Range(0, count).Select(index => $$"""{"name":"case {{index}}"}""")) + "]";
        (Definition() with { Tests = Cases(50) }).Validate();
        await Assert.That(Capture(() => (Definition() with { Tests = Cases(51) }).Validate())).Contains("1 to 50");
        await Assert.That(Capture(() => (Definition() with { Tests = $$"""[{"name":"{{new string('x', 65536)}}"}]""" }).Validate())).Contains("64 KB");
    }

    [System.Runtime.Serialization.DataContract]
    private sealed record LegacyToolDefinition
    {
        [System.Runtime.Serialization.DataMember(Name = "name")] public string Name { get; init; } = "";
        [System.Runtime.Serialization.DataMember(Name = "code")] public string Code { get; init; } = "";
    }

    [Test]
    public async Task Approval_BindsNameRevisionSchemaModeAndCannotBeReused()
    {
        var tool = Definition();
        var tokens = new DocumentConfirmationTokens();
        foreach (var changed in new[] { tool with { Name = "other_tool" }, Definition(code: "return 2;"), tool with { Mode = "read" }, tool with { Parameters = "{\"type\":\"object\"}" } })
        {
            var token = tokens.Issue("save-tool", tool.Name, tool.ApprovalBinding(), "");
            await Assert.That(tokens.Consume(token, "save-tool", changed.Name, changed.ApprovalBinding(), "")).IsNotEqualTo(DocumentConfirmationResult.Valid);
            await Assert.That(tokens.Consume(token, "save-tool", tool.Name, tool.ApprovalBinding(), "")).IsEqualTo(DocumentConfirmationResult.Invalid);
        }
    }

    [Test]
    public async Task RunResult_SerializesReturnValueThroughCodePipeline()
    {
        var response = CommandResponse<ActionResultData>.Ok("run-tool", new ActionResultData { ReturnValue = new Dictionary<string, object> { ["count"] = 2 } }, 0);
        await Assert.That(CommandResponseJsonSerializer.Serialize(response)).Contains("\"returnValue\":{\"count\":2}");
    }

    [Test]
    [Arguments("save-tool", true)]
    [Arguments("run-tool", true)]
    [Arguments("delete-tool", true)]
    [Arguments("list-tools", false)]
    [Arguments("get-tool", false)]
    public async Task Commands_EnforceCodePolicyAndReadOnlyGate(string command, bool locked)
    {
        var policy = RevitModelMcp.Core.Policy.MachinePolicy.ParseJson("{\"ExecuteCode\":\"off\"}");
        await Assert.That(RevitModelMcp.Core.Policy.MachinePolicy.IsCodeCommand(command)).IsTrue();
        await Assert.That(policy.Refusal(command)).Contains("running C# code is disabled");
        await Assert.That(ReadOnlyGatePolicy.RefusesSubmission(command)).IsEqualTo(locked);
        var parsed = ControlJobParser.Parse("{\"command\":\"" + command + "\",\"name\":\"my_tool\",\"toolArgs\":\"{}\"}");
        await Assert.That(parsed.Error).IsNull();
        await Assert.That(parsed.Action!.Name).IsEqualTo("my_tool");
    }

    [Test]
    public async Task Arguments_AcceptJsonIntegerNotationAndCountUnicodeCharacters()
    {
        var args = ToolArguments.Validate(Schema, "{\"count\":2e0}");
        await Assert.That(args["count"]).IsEqualTo(2L);
        var unicode = ToolArguments.Validate("{\"type\":\"object\",\"properties\":{\"label\":{\"type\":\"string\",\"maxLength\":1}}}", "{\"label\":\"😀\"}");
        await Assert.That(unicode["label"]).IsEqualTo("😀");
        await Assert.That(Capture(() => ToolArguments.Validate(Schema, "{\"count\":9223372036854775808}"))).Contains("Int64");
    }

    [Test]
    public async Task Store_RefusesImportedRevisionsAndMissingOrMalformedApprovalFiles()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var imported = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var definition = Definition();
            var store = new ToolStore(folder);
            store.Save(definition);
            var destination = Path.Combine(imported, definition.Name);
            Directory.CreateDirectory(destination);
            foreach (var path in Directory.GetFiles(Path.Combine(folder, definition.Name)))
                File.Copy(path, Path.Combine(destination, Path.GetFileName(path)));
            await Assert.That(Capture(() => new ToolStore(imported).Get(definition.Name))).Contains("revision not approved");
            var pointer = Path.Combine(folder, definition.Name, "active");
            File.WriteAllText(pointer, "../untrusted");
            await Assert.That(Capture(() => store.Get(definition.Name))).Contains("revision not approved");
            File.WriteAllText(pointer, definition.Revision);
            var revision = Path.Combine(folder, definition.Name, definition.Revision + ".json");
            File.WriteAllText(revision, "{bad json");
            await Assert.That(Capture(() => store.Get(definition.Name))).Contains("revision not approved");
            store.Save(definition);
            File.Delete(Path.Combine(folder, definition.Name, definition.Revision + ".approved"));
            await Assert.That(Capture(() => store.Get(definition.Name))).Contains("revision not approved");
            store.Save(definition);
            File.WriteAllText(Path.Combine(folder, ".approval-key"), "invalid");
            await Assert.That(Capture(() => store.Get(definition.Name))).Contains("revision not approved");
        }
        finally
        {
            Directory.Delete(folder, true);
            Directory.Delete(imported, true);
        }
    }

    [Test]
    public async Task Arguments_PreserveLargeIntegerConstraintsAndEnums()
    {
        const string schema = """
            {"type":"object","properties":{"value":{"type":"integer","enum":[9007199254740992],"maximum":9007199254740992}}}
            """;
        await Assert.That(Capture(() => ToolArguments.Validate(schema, "{\"value\":9007199254740993}"))).Contains("maximum");
        var enumOnly = schema.Replace(",\"maximum\":9007199254740992", "");
        await Assert.That(Capture(() => ToolArguments.Validate(enumOnly, "{\"value\":9007199254740993}"))).Contains("enum");
    }


    [Test]
    [Arguments("read", false)]
    [Arguments("read", true)]
    [Arguments("action", true)]
    [Arguments("action", false)]
    public async Task Session_RequiresFirstRunConfirmationForEveryRevision(string mode, bool dryRun)
    {
        var session = new ToolSession();
        var tool = Definition() with { Mode = mode };
        await Assert.That(session.RequiresConfirmation(tool.Name, tool.Revision, mode, dryRun)).IsTrue();
        session.Confirm(tool.Name, tool.Revision);
        await Assert.That(session.RequiresConfirmation(tool.Name, tool.Revision, mode, dryRun)).IsEqualTo(mode == "action" && !dryRun);
        await Assert.That(session.RequiresConfirmation(tool.Name, ToolDefinition.Hash("return 2;"), mode, dryRun)).IsTrue();
        await Assert.That(session.RequiresConfirmation("other_tool", tool.Revision, mode, dryRun)).IsTrue();
        await Assert.That(new ToolSession().RequiresConfirmation(tool.Name, tool.Revision, mode, dryRun)).IsTrue();
    }

    [Test]
    public async Task Session_StoreSignatureDoesNotAuthorizeForgedRevision()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var session = new ToolSession();
            var store = new ToolStore(folder);
            var initial = Definition() with { Mode = "read" };
            store.Save(initial);
            session.Confirm(initial.Name, initial.Revision);
            var forged = Definition(code: "return 999;") with { Mode = "read" };
            store.Save(forged);
            var active = store.Get(forged.Name);
            await Assert.That(session.RequiresConfirmation(active.Name, active.Revision, active.Mode, false)).IsTrue();
            await Assert.That(typeof(ToolStore).IsPublic).IsFalse();
            await Assert.That(typeof(ToolDefinition).IsPublic).IsFalse();
        }
        finally { Directory.Delete(folder, true); }
    }

    [Test]
    public async Task ConfirmationText_ShowsValidatedArgsAndReplacement()
    {
        var previous = Definition() with { Mode = "read" };
        var tool = Definition(code: "return 2;") with { ReplacedRevision = previous.Revision };
        var args = ToolArguments.Validate(Schema, "{\"count\":2e0}");
        var text = ToolSession.RunText(tool, args);
        foreach (var expected in new[] { tool.Name, "mode action", tool.Revision[..12], tool.Created, "replaced " + previous.Revision[..12], "\"count\":2" })
            await Assert.That(text).Contains(expected);
        var save = ToolSession.SaveText(tool, previous);
        await Assert.That(save).Contains($"replaces {previous.Revision[..12]}, mode read -> action");
        var longText = ToolSession.RunText(tool, new Dictionary<string, object> { ["text"] = new string('x', 400) });
        var preview = longText.Split(["Validated args: "], StringSplitOptions.None)[1].Split([". C#"], StringSplitOptions.None)[0];
        // The arguments are {"text":"xxx"} with 400 letters, which is 411 characters.
        await Assert.That(preview).IsEqualTo("{\"text\":\"" + new string('x', 291) + "… 111 more characters not shown");
        var russian = new Dictionary<string, object> { ["text"] = "Стена" };
        await Assert.That(ToolSession.RunText(tool, russian)).Contains("Стена");
        var paths = new Dictionary<string, object> { ["file"] = @"C:\Clients, Inc\Secret\Tower.rvt" };
        await Assert.That(ToolSession.RunText(tool, paths)).Contains("Clients");
        var redactedText = ToolSession.RunText(tool, paths, redactPaths: true);
        await Assert.That(redactedText).Contains("{\"file\":\"Tower.rvt\"}");
        await Assert.That(redactedText).DoesNotContain("Clients");
        await Assert.That(ToolSession.CacheKey(tool.Revision)).IsEqualTo("tool:" + tool.Revision);
        var audit = ToolSession.AuditText(tool.Name, tool.Revision, args.Keys);
        await Assert.That(audit).Contains(tool.Name);
        await Assert.That(audit).Contains(tool.Revision);
        await Assert.That(audit).Contains("arg names=[\"count\"]");
        await Assert.That(audit).IsEqualTo($"Tool run: name={tool.Name}; revision={tool.Revision}; arg names=[\"count\"]");
    }

    [Test]
    [Arguments("\u200b")]
    [Arguments("\u202e")]
    [Arguments("\u2066")]
    [Arguments("\ufeff")]
    [Arguments("\U000e0001")]
    public async Task Validate_RejectsFormatCharacters(string character)
    {
        var tool = Definition();
        foreach (var changed in new[] { tool with { Name = "my" + character + "tool" }, tool with { Code = "//" + character }, tool with { Description = "test" + character }, tool with { Parameters = "{\"type\":\"object\",\"properties\":{\"a" + character + "\":{\"type\":\"string\"}}}" } })
            await Assert.That(Capture(changed.Validate)).Contains("Format characters");
    }

    [Test]
    public async Task Store_ListsValidAndInvalidAndDeletesBrokenFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolStore(folder);
            store.Save(Definition());
            Directory.CreateDirectory(Path.Combine(folder, "broken_tool"));
            File.WriteAllText(Path.Combine(folder, "broken_tool", "active"), "bad");
            var tools = store.List(out var invalid);
            await Assert.That(tools.Count).IsEqualTo(1);
            await Assert.That(invalid.Single().Name).IsEqualTo("broken_tool");
            await Assert.That(invalid.Single().Reason).IsEqualTo("revision not approved");
            await Assert.That(Capture(() => store.Get("broken_tool"))).Contains("revision not approved");
            var response = CommandResponse<ActionResultData>.Ok("list-tools", new ActionResultData { Tools = tools.ToList(), Invalid = invalid }, 0);
            await Assert.That(CommandResponseJsonSerializer.Serialize(response)).Contains("\"invalid\":[{\"name\":\"broken_tool\"");
            store.Delete("broken_tool", store.DeletionBinding("broken_tool"));
            store.List(out invalid);
            await Assert.That(invalid.Count).IsEqualTo(0);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Test]
    public async Task Store_CapsRevisionsAtTwentyAndKeepsActive()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolStore(folder);
            for (var index = 0; index < 25; index++) store.Save(Definition(code: $"return {index};"));
            var active = store.Get("my_tool");
            await Assert.That(active.Code).IsEqualTo("return 24;\n");
            await Assert.That(Directory.GetFiles(Path.Combine(folder, "my_tool"), "*.json").Length).IsEqualTo(20);
            await Assert.That(Directory.GetFiles(Path.Combine(folder, "my_tool"), "*.approved").Length).IsEqualTo(20);
            await Assert.That(File.Exists(Path.Combine(folder, "my_tool", Definition().Revision + ".json"))).IsFalse();
        }
        finally { Directory.Delete(folder, true); }
    }

    [Test]
    public async Task Store_LockBusyHasNoPathAndRetries()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ToolStore(folder);
            using (var held = new FileStream(Path.Combine(folder, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.That(Capture(() => store.Save(Definition()))).IsEqualTo("My tools store is busy");
                await Assert.That(Capture(() => store.Delete("my_tool"))).IsEqualTo("My tools store is busy");
            }
            using var retryLock = new FileStream(Path.Combine(folder, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var release = new Thread(() => { Thread.Sleep(100); retryLock.Dispose(); });
            release.Start();
            try
            {
                store.Save(Definition());
            }
            finally
            {
                release.Join();
            }
            await Assert.That(store.Get("my_tool").Name).IsEqualTo("my_tool");
        }
        finally { Directory.Delete(folder, true); }
    }

    [Test]
    [Arguments("get-tool")]
    [Arguments("save-tool")]
    public async Task Redaction_PreservesToolPreviewAndRedactsModelPath(string command)
    {
        const string source = "return @\"\\\\server\\share\\file.txt\";";
        var tool = Definition(code: source) with { Description = @"Review \\server\share\file.txt", Parameters = "{\"type\":\"object\",\"properties\":{\"label\":{\"type\":\"string\",\"description\":\"C:\\\\Private\\\\file.txt\"}}}" };
        var response = CommandResponse<ActionResultData>.Ok(command, new ActionResultData { Tool = tool, Summary = @"Model C:\Private\Model.rvt" }, 0);
        var json = CommandResponseJsonSerializer.RedactPaths(CommandResponseJsonSerializer.Serialize(response));
        var parsed = ToolJson.Deserialize<CommandResponse<ActionResultData>>(json);
        await Assert.That(parsed.Data!.Tool!.Code).IsEqualTo(tool.Code);
        await Assert.That(parsed.Data.Tool.Description).IsEqualTo(tool.Description);
        await Assert.That(parsed.Data.Tool.Parameters).IsEqualTo(tool.Parameters);
        await Assert.That(parsed.Data.Summary).IsEqualTo("Model Model.rvt");
    }

    private static string Capture(Action action)
    {
        try { action(); return ""; }
        catch (Exception exception) { return exception.Message; }
    }
}
