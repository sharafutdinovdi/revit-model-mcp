using RevitModelMcp.Core.Activity;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Policy;
using RevitModelMcp.Core.Updates;
using TUnit.Core.Enums;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ToolPresentationTests
{
    private const string Schema = """
        {"type":"object","properties":{"label":{"type":"string","description":"A label","maxLength":4},"count":{"type":"integer","minimum":1,"maximum":10},"size":{"type":"number"},"enabled":{"type":"boolean"},"choice":{"type":"string","enum":["one","two"]}},"required":["count"],"additionalProperties":false}
        """;

    [Test]
    public async Task Defaults_HaveReadableLabelsAutoTransactionModeAndNoStoredPng()
    {
        var presentation = ToolPresentationStore.Defaults("count_walls", null);
        await Assert.That(presentation.Label).IsEqualTo("Count walls");
        await Assert.That(presentation.TransactionMode).IsEqualTo("auto");
        await Assert.That(presentation.SmallPng).IsEqualTo("");
        await Assert.That(presentation.LargePng).IsEqualTo("");
    }

    [Test]
    public async Task Store_UsesSchemaTitleUntilPresentationOverridesIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolPresentationStore(directory);
            var title = ToolArguments.Title("""{"type":"object","title":" Color by System parameter "}""");
            await Assert.That(ToolPresentationStore.Defaults("color_by_system", title).Label).IsEqualTo("Color by System parameter");
            await Assert.That(store.Get("color_by_system", title).Label).IsEqualTo("Color by System parameter");
            store.Save("color_by_system", store.Get("color_by_system", title) with { Hidden = true });
            var saved = store.Get("color_by_system", "Changed schema title");
            await Assert.That(saved.Label).IsEqualTo("Color by System parameter");
            await Assert.That(saved.Hidden).IsTrue();
            store.Save("color_by_system", saved with { Label = "Renamed tool" });
            await Assert.That(store.Get("color_by_system", title).Label).IsEqualTo("Renamed tool");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    [Arguments(null, "required parameter is missing.")]
    [Arguments("wrong", "expected integer.")]
    [Arguments("0", "below minimum.")]
    [Arguments("11", "above maximum.")]
    [Arguments("3", "value is not in enum.")]
    public async Task Form_UsesPropertyTitleInLabelsAndValidation(string? value, string message)
    {
        var form = new ToolParameterForm("""
            {"type":"object","properties":{"count":{"type":"integer","title":" Wall count ","minimum":1,"maximum":10,"enum":[1,2]},"other":{"type":"string"}},"required":["count"]}
            """);
        await Assert.That(form.Fields[0].Label).IsEqualTo("Wall count");
        await Assert.That(form.Fields[0].Name).IsEqualTo("count");
        await Assert.That(form.Fields[1].Label).IsEqualTo("other");
        var error = "";
        try { form.Validate(new Dictionary<string, string?> { ["count"] = value }); }
        catch (ArgumentException exception) { error = exception.Message; }
        await Assert.That(error).IsEqualTo("args.Wall count: " + message);
        var json = form.Validate(new Dictionary<string, string?> { ["count"] = "2" });
        await Assert.That(json).IsEqualTo("{\"count\":2}");
    }

    [Test]
    public async Task Form_StringLengthErrorUsesPropertyTitle()
    {
        var form = new ToolParameterForm("""
            {"type":"object","properties":{"label":{"type":"string","title":"Display text","maxLength":2}}}
            """);
        var error = "";
        try { form.Validate(new Dictionary<string, string?> { ["label"] = "long" }); }
        catch (ArgumentException exception) { error = exception.Message; }
        await Assert.That(error).IsEqualTo("args.Display text: exceeds maxLength.");
    }

    [Test]
    public async Task Store_RoundTripsAllPresentationFieldsAndDeletes()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolPresentationStore(directory);
            var presentation = ToolPresentationStore.Defaults("my_tool", null) with
            {
                Label = "My renamed tool",
                Hidden = true,
                Order = 8,
                TransactionMode = "group",
                LastArguments = "{\"count\":2}",
                SmallPng = Convert.ToBase64String([1, 2, 3]),
                LargePng = Convert.ToBase64String([4, 5, 6])
            };
            store.Save("my_tool", presentation);
            await Assert.That(store.Get("my_tool", null)).IsEqualTo(presentation);
            await Assert.That(Directory.GetFiles(directory, "*.tmp").Length).IsEqualTo(0);
            store.Delete("my_tool");
            store.Delete("my_tool");
            await Assert.That(store.Get("my_tool", null)).IsEqualTo(ToolPresentationStore.Defaults("my_tool", null));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    public async Task Store_LoadsLegacyPresentationAndIgnoresIconMember()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "my_tool.json"), """
                {"Label":"Legacy label","Icon":"Help","Hidden":true,"Order":3,"LastArguments":"{}","SmallPng":"","LargePng":"","TransactionMode":"group"}
                """);
            var presentation = new ToolPresentationStore(directory).Get("my_tool", null);
            await Assert.That(presentation.Label).IsEqualTo("Legacy label");
            await Assert.That(presentation.Hidden).IsTrue();
            await Assert.That(presentation.Order).IsEqualTo(3);
            await Assert.That(presentation.TransactionMode).IsEqualTo("group");
            await Assert.That(presentation.LastArguments).IsEqualTo("{}");
            await Assert.That(presentation.SmallPng).IsEqualTo("");
            await Assert.That(presentation.LargePng).IsEqualTo("");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    [Arguments("not json")]
    [Arguments("null")]
    [Arguments("{}")]
    public async Task Store_MissingOrCorruptFilesUseDefaults(string corrupt)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolPresentationStore(directory);
            await Assert.That(store.Get("my_tool", null)).IsEqualTo(ToolPresentationStore.Defaults("my_tool", null));
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "my_tool.json"), corrupt);
            await Assert.That(store.Get("my_tool", null)).IsEqualTo(ToolPresentationStore.Defaults("my_tool", null));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("bad\u200blabel")]
    [Arguments("bad\nlabel")]
    public async Task Labels_RejectInvalidText(string label)
    {
        await Assert.That(() => ToolPresentationStore.Validate(ToolPresentationStore.Defaults("my_tool", null) with { Label = label })).Throws<ArgumentException>();
    }

    [Test]
    public async Task Presentation_RejectsInvalidPngArgumentsAndOversizeLabels()
    {
        var defaults = ToolPresentationStore.Defaults("my_tool", null);
        await Assert.That(() => ToolPresentationStore.Validate(defaults with { SmallPng = "not base64" })).Throws<FormatException>();
        await Assert.That(() => ToolPresentationStore.Validate(defaults with { Label = new string('x', 81) })).Throws<ArgumentException>();
        await Assert.That(() => ToolPresentationStore.Validate(defaults with { LastArguments = "[]" })).Throws<ArgumentException>();
    }


    [Test]
    public async Task Presentation_DoesNotChangeApprovedRevisionsOrCatalogValidation()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var tools = new ToolStore(Path.Combine(directory, "tools"));
            var presentation = new ToolPresentationStore(Path.Combine(directory, "tool-presentation"));
            var definition = new ToolDefinition
            {
                Name = "my_tool",
                Description = "A saved tool",
                Parameters = Schema,
                Code = ToolDefinition.Normalize("return 1;"),
                Revision = ToolDefinition.Hash("return 1;")
            };
            tools.Save(definition);
            var binding = tools.Get("my_tool").ApprovalBinding();
            presentation.Save("my_tool", ToolPresentationStore.Defaults("my_tool", null) with { Label = "Another label", Hidden = true });
            await Assert.That(tools.Get("my_tool").ApprovalBinding()).IsEqualTo(binding);
            await Assert.That(tools.Get("my_tool").Revision).IsEqualTo(definition.Revision);
            await Assert.That(tools.List(out var invalid).Count).IsEqualTo(1);
            await Assert.That(invalid.Count).IsEqualTo(0);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    public async Task Slots_AreStableOrderedHideToolsAndLimitOverflow()
    {
        var names = Enumerable.Range(0, 30).Select(index => "tool_" + index.ToString("D2")).ToArray();
        ToolPresentation Presentation(string name) => ToolPresentationStore.Defaults(name, null) with
        {
            Order = name == "tool_29" ? -1 : 0,
            Hidden = name == "tool_00"
        };
        var assigned = ToolRibbonSlots.Assign(names.AsEnumerable().Reverse(), Presentation);
        await Assert.That(string.Join(",", assigned)).IsEqualTo(string.Join(",", ToolRibbonSlots.Assign(names, Presentation)));
        await Assert.That(assigned.Count).IsEqualTo(24);
        await Assert.That(assigned[0]).IsEqualTo("tool_29");
        await Assert.That(assigned.Contains("tool_00")).IsFalse();
        await Assert.That(assigned.Contains("tool_28")).IsFalse();
        await Assert.That(ToolRibbonSlots.Assign([], Presentation).Count).IsEqualTo(0);
    }

    private static string[] Names(int count) => Enumerable.Range(0, count).Select(index => "tool_" + index.ToString("D2")).ToArray();

    [Test]
    [Arguments(0, 0, 0, 0, false)]
    [Arguments(8, 8, 0, 8, false)]
    [Arguments(9, 8, 1, 9, false)]
    [Arguments(24, 8, 16, 24, true)]
    [Arguments(30, 8, 16, 24, true)]
    public async Task Summarize_SplitsPanelAndMoreAndCapsAtCapacity(int count, int panel, int more, int total, bool full)
    {
        var summary = ToolRibbonSlots.Summarize(Names(count));
        await Assert.That(summary.PanelCount).IsEqualTo(panel);
        await Assert.That(summary.MoreCount).IsEqualTo(more);
        await Assert.That(summary.TotalCount).IsEqualTo(total);
        await Assert.That(summary.IsFull).IsEqualTo(full);
        await Assert.That(summary.Capacity).IsEqualTo(24);
    }

    [Test]
    [Arguments(7, null)]
    [Arguments(8, ToolRibbonSlots.PanelFullText)]
    [Arguments(23, ToolRibbonSlots.PanelFullText)]
    [Arguments(24, ToolRibbonSlots.FullBannerText)]
    public async Task CapacityNotice_AppearsWhenThePanelAndThenTheRibbonIsFull(int count, string? expected) =>
        await Assert.That(ToolRibbonSlots.CapacityNotice(ToolRibbonSlots.Summarize(Names(count)))).IsEqualTo(expected);

    [Test]
    public async Task CapacityNotice_DoesNotPromiseWhereANewToolGoes()
    {
        // A tool saved without a ribbon order sorts first and pushes the last panel tool into More.
        var existing = Names(8);
        var slots = ToolRibbonSlots.Assign([.. existing, "new_tool"],
            name => ToolPresentationStore.Defaults(name, null) with { Order = name == "new_tool" ? 0 : 1 });
        await Assert.That(ToolRibbonSlots.PlacementFor("new_tool", slots)).IsEqualTo(ToolRibbonPlacement.Panel);
        await Assert.That(ToolRibbonSlots.PanelFullText).DoesNotContain("New tools");
        await Assert.That(ToolRibbonSlots.FullBannerText).DoesNotContain("New tools");
    }

    [Test]
    public async Task PlacementFor_MapsSlotIndexToPanelMoreOrListOnly()
    {
        var slots = Names(24);
        await Assert.That(ToolRibbonSlots.PlacementFor("tool_00", slots)).IsEqualTo(ToolRibbonPlacement.Panel);
        await Assert.That(ToolRibbonSlots.PlacementFor("TOOL_07", slots)).IsEqualTo(ToolRibbonPlacement.Panel);
        await Assert.That(ToolRibbonSlots.PlacementFor("tool_08", slots)).IsEqualTo(ToolRibbonPlacement.MoreMenu);
        await Assert.That(ToolRibbonSlots.PlacementFor("tool_23", slots)).IsEqualTo(ToolRibbonPlacement.MoreMenu);
        await Assert.That(ToolRibbonSlots.PlacementFor("tool_24", slots)).IsEqualTo(ToolRibbonPlacement.ListOnly);
        await Assert.That(ToolRibbonSlots.PlacementFor("tool_00", [])).IsEqualTo(ToolRibbonPlacement.ListOnly);
    }

    [Test]
    public async Task RibbonSlotTexts_AreExplicitAboutCounts()
    {
        await Assert.That(ToolRibbonSlots.PlacementLabel(ToolRibbonPlacement.Panel)).IsEqualTo("Panel");
        await Assert.That(ToolRibbonSlots.PlacementLabel(ToolRibbonPlacement.MoreMenu)).IsEqualTo("More menu");
        await Assert.That(ToolRibbonSlots.PlacementLabel(ToolRibbonPlacement.ListOnly)).IsEqualTo("List only");
        await Assert.That(ToolRibbonSlots.HeaderText(ToolRibbonSlots.Summarize(Names(9))))
            .IsEqualTo("9 of 24 on ribbon (8/8 panel, 1/16 in More)");
        await Assert.That(ToolRibbonSlots.HeaderText(ToolRibbonSlots.Summarize(Names(0))))
            .IsEqualTo("0 of 24 on ribbon (0/8 panel, 0/16 in More)");
        await Assert.That(ToolRibbonSlots.MoreButtonText(0)).IsEqualTo("More");
        await Assert.That(ToolRibbonSlots.MoreButtonText(16)).IsEqualTo("More (+16)");
        await Assert.That(ToolRibbonSlots.LimitMessage).Contains("24 ribbon slots");
        await Assert.That(ToolRibbonSlots.FullBannerText).Contains("24/24");
        await Assert.That(ToolRibbonSlots.ImportOverflowNotice(1)).IsEqualTo("1 imported tool was saved as List only because all 24 ribbon slots are full.");
        await Assert.That(ToolRibbonSlots.ImportOverflowNotice(3)).IsEqualTo("3 imported tools were saved as List only because all 24 ribbon slots are full.");
    }

    [Test]
    public async Task Form_ExposesSchemaAndUsesSharedValidator()
    {
        var form = new ToolParameterForm(Schema);
        await Assert.That(form.Fields.Count).IsEqualTo(5);
        var count = form.Fields.Single(field => field.Name == "count");
        await Assert.That(count.Required).IsTrue();
        await Assert.That(count.Type).IsEqualTo("integer");
        await Assert.That(count.Minimum).IsEqualTo("1");
        await Assert.That(count.Maximum).IsEqualTo("10");
        await Assert.That(form.Fields[0].Description).IsEqualTo("A label");
        await Assert.That(form.Fields[0].MaxLength).IsEqualTo(4);
        await Assert.That(form.Fields.Single(field => field.Name == "choice").Choices.Count).IsEqualTo(2);
        var json = form.Validate(new Dictionary<string, string?>
        {
            ["count"] = "2",
            ["label"] = "test",
            ["size"] = "1.5",
            ["enabled"] = "true",
            ["choice"] = "two"
        });
        var args = ToolArguments.Validate(Schema, json);
        await Assert.That(args["count"]).IsEqualTo(2L);
        await Assert.That(args["size"]).IsEqualTo(1.5);
        await Assert.That((bool)args["enabled"]).IsTrue();
        await Assert.That(new ToolParameterForm("{\"type\":\"object\"}").Fields.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("count", "0")]
    [Arguments("count", "11")]
    [Arguments("count", "1.5")]
    [Arguments("count", "9223372036854775808")]
    [Arguments("label", "12345")]
    [Arguments("choice", "three")]
    [Arguments("size", "NaN")]
    [Arguments("enabled", "yes")]
    [Arguments("foreign", "value")]
    public async Task Form_ReportsParameterNames(string name, string value)
    {
        var form = new ToolParameterForm(Schema);
        var values = new Dictionary<string, string?>
        {
            ["count"] = "2",
            [name] = value
        };
        var error = "";
        try { form.Validate(values); }
        catch (ArgumentException exception) { error = exception.Message; }
        await Assert.That(error.Contains("args." + name)).IsTrue();
    }

    [Test]
    public async Task Form_MissingRequiredAndOptionalArguments()
    {
        var form = new ToolParameterForm(Schema);
        await Assert.That(() => form.Validate(new Dictionary<string, string?>())).Throws<ArgumentException>();
        var json = form.Validate(new Dictionary<string, string?>
        {
            ["count"] = "1",
            ["size"] = null
        });
        await Assert.That(ToolArguments.Validate(Schema, json).Count).IsEqualTo(1);
    }

    [Test]
    public async Task RibbonAndMcpConfirmationsRemainIndependent()
    {
        var ribbon = new ToolRibbonSession();
        var mcp = new ToolSession();
        ribbon.Confirm("binding1", "auto");
        await Assert.That(ribbon.RequiresReview("binding1", "auto")).IsFalse();
        await Assert.That(mcp.RequiresConfirmation("my_tool", "revision1", "read", true)).IsTrue();
        mcp.Confirm("my_tool", "revision2");
        await Assert.That(ribbon.RequiresReview("binding2", "auto")).IsTrue();
        await Assert.That(ribbon.RequiresReview("binding1", "group")).IsTrue();
    }

    [Test]
    [Arguments("mode")]
    [Arguments("parameters")]
    [Arguments("code")]
    public async Task RibbonSessionReviewsChangedApprovalBindings(string field)
    {
        var tool = new ToolDefinition
        {
            Name = "my_tool",
            Description = "Test tool",
            Code = "return 1;\n",
            Parameters = """{"type":"object"}""",
            Mode = "read"
        };
        var changed = field switch
        {
            "mode" => tool with { Mode = "action" },
            "parameters" => tool with { Parameters = """{"type":"object","properties":{"label":{"type":"string"}}}""" },
            _ => tool with { Code = "return 2;\n" }
        };
        var session = new ToolRibbonSession();
        await Assert.That(session.RequiresReview(tool.ApprovalBinding(), "auto")).IsTrue();
        session.Confirm(tool.ApprovalBinding(), "auto");
        await Assert.That(session.RequiresReview(tool.ApprovalBinding(), "auto")).IsFalse();
        await Assert.That(session.RequiresReview(changed.ApprovalBinding(), "auto")).IsTrue();
        await Assert.That(session.RequiresReview(tool.ApprovalBinding(), "group")).IsTrue();
        session.Confirm(tool.ApprovalBinding(), "group");
        await Assert.That(session.RequiresReview(tool.ApprovalBinding(), "group")).IsFalse();
    }

    [Test]
    public async Task Refusal_PreservesLockAndPolicyMessages()
    {
        var policy = new MachinePolicy { ExecuteCode = "off" };
        var refusal = CodeExecutionGate.Refusal("run-tool", UpdateChannel.Release, policy, null);
        await Assert.That(ToolRibbonSession.Refusal(false, "locked", refusal)).IsEqualTo(refusal);
        await Assert.That(ToolRibbonSession.Refusal(true, "locked", refusal)).IsEqualTo("locked");
        await Assert.That(ToolRibbonSession.Refusal(false, "locked", null)).IsNull();
        var storeRefusal = CodeExecutionGate.Refusal("run-tool", UpdateChannel.Store, MachinePolicy.Empty, null);
        await Assert.That(ToolRibbonSession.Refusal(false, "locked", storeRefusal)).IsEqualTo(CodeExecutionGate.StoreRefusal);
        var denied = new MachinePolicy { ToolDeny = ["run-tool"] }.Refusal("run-tool");
        await Assert.That(ToolRibbonSession.Refusal(false, "locked", denied)).IsEqualTo(denied);
    }

    [Test]
    public async Task SavedToolActivity_UsesIdentifierNotCommandOrLabel()
    {
        await Assert.That(ActivityTitleBuilder.Build(new ActivityEntry
        {
            Command = "run-tool",
            ToolName = "color_missing_parameter"
        })).IsEqualTo("Ran color_missing_parameter");
    }

    [Test]
    public async Task Delete_WithoutPresentationOrDirectorySucceeds()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var store = new ToolPresentationStore(directory);
        await Assert.That(store.Delete("my_tool")).IsNull();
        await Assert.That(Directory.Exists(directory)).IsFalse();
    }

    [Test]
    [RunOn(OS.Windows)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Delete_LockedOrReadOnlyPresentationDoesNotFailToolDeletion(bool locked)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var presentationDirectory = Path.Combine(directory, "tool-presentation");
        var path = Path.Combine(presentationDirectory, "my_tool.json");
        try
        {
            var tools = new ToolStore(Path.Combine(directory, "tools"));
            var presentation = new ToolPresentationStore(presentationDirectory);
            tools.Save(new ToolDefinition
            {
                Name = "my_tool",
                Description = "A saved tool",
                Parameters = Schema,
                Code = ToolDefinition.Normalize("return 1;"),
                Revision = ToolDefinition.Hash("return 1;")
            });
            presentation.Save("my_tool", ToolPresentationStore.Defaults("my_tool", null));
            if (!locked) File.SetAttributes(path, FileAttributes.ReadOnly);
            using (var handle = locked ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                tools.Delete("my_tool");
                var note = presentation.Delete("my_tool");
                await Assert.That(tools.List().Count).IsEqualTo(0);
                await Assert.That(note).IsEqualTo("Some local presentation data could not be removed.");
                await Assert.That(note!.Contains(directory)).IsFalse();
            }
        }
        finally
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task ExistingPresentation_WithoutTransactionModeDefaultsToAuto()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "my_tool.json"),
                """{"Label":"Legacy label","Icon":"Mytools","Hidden":false,"Order":0,"LastArguments":"{}","SmallPng":"","LargePng":""}""");
            var presentation = new ToolPresentationStore(directory).Get("my_tool", null);
            await Assert.That(presentation.Label).IsEqualTo("Legacy label");
            await Assert.That(presentation.TransactionMode).IsEqualTo("auto");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    public async Task Move_PersistsOrderAndPreservesOtherPresentationFields()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ToolPresentationStore(directory);
            var names = new[] { "tool_a", "tool_b", "tool_c" };
            var customized = ToolPresentationStore.Defaults("tool_b", null) with
            {
                Label = "Hidden tool",
                Hidden = true,
                TransactionMode = "group"
            };
            store.Save("tool_b", customized);
            await Assert.That(store.Move(names, "tool_c", -1, _ => "Schema label")).IsTrue();
            await Assert.That(store.Move(names, "tool_a", 1, _ => "Schema label")).IsTrue();
            await Assert.That(store.Move(names, "tool_c", -1, _ => "Schema label")).IsFalse();
            await Assert.That(store.Move(names, "tool_b", 1, _ => "Schema label")).IsFalse();
            await Assert.That(string.Join(",", ToolRibbonSlots.Assign(names, name => store.Get(name, "Schema label")))).IsEqualTo("tool_c,tool_a");
            var stored = store.Get("tool_b", "Schema label");
            await Assert.That(stored with { Order = 0 }).IsEqualTo(customized);
            store.Save("tool_b", stored with { Hidden = false });
            await Assert.That(string.Join(",", ToolRibbonSlots.Assign(names, name => store.Get(name, "Schema label")))).IsEqualTo("tool_c,tool_a,tool_b");
            await Assert.That(() => store.Save("tool_a", ToolPresentationStore.Defaults("tool_a", null) with { TransactionMode = "none" })).Throws<ArgumentException>();
            await Assert.That(store.Get("tool_a", null).Label).IsEqualTo("Schema label");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    [Arguments("string", "")]
    [Arguments("string", " \t ")]
    [Arguments("integer", "")]
    [Arguments("integer", " \t ")]
    [Arguments("number", "")]
    [Arguments("number", " \t ")]
    public async Task Form_BlankRequiredTextFieldsReportMissingParameter(string type, string text)
    {
        var schema = """{"type":"object","properties":{"value":{"type":"PRIMITIVE"}},"required":["value"]}""".Replace("PRIMITIVE", type);
        var form = new ToolParameterForm(schema);
        var error = "";
        try { form.Validate(new Dictionary<string, string?> { ["value"] = text }); }
        catch (ArgumentException exception) { error = exception.Message; }
        await Assert.That(error).IsEqualTo("args.value: required parameter is missing.");
    }

    [Test]
    [Arguments("")]
    [Arguments(" \t ")]
    public async Task Form_BlankOptionalTextFieldsAreOmitted(string text)
    {
        var form = new ToolParameterForm(Schema);
        var arguments = form.Validate(new Dictionary<string, string?>
        {
            ["count"] = "1",
            ["label"] = text,
            ["size"] = text,
            ["choice"] = null
        });
        var validated = ToolArguments.Validate(Schema, arguments);
        await Assert.That(validated.Count).IsEqualTo(1);
        await Assert.That(validated.ContainsKey("count")).IsTrue();
    }

    [Test]
    public async Task Form_UnselectedRequiredEnumReportsMissingParameter()
    {
        var schema = """{"type":"object","properties":{"choice":{"type":"string","enum":["one","two"]}},"required":["choice"]}""";
        var form = new ToolParameterForm(schema);
        var error = "";
        try { form.Validate(new Dictionary<string, string?> { ["choice"] = null }); }
        catch (ArgumentException exception) { error = exception.Message; }
        await Assert.That(error).IsEqualTo("args.choice: required parameter is missing.");
    }

    [Test]
    [Arguments("number")]
    [Arguments("integer")]
    public async Task Form_NonnumericTextReportsParameterBeforeExecution(string type)
    {
        var schema = """{"type":"object","properties":{"amount":{"type":"PRIMITIVE"}}}""".Replace("PRIMITIVE", type);
        var form = new ToolParameterForm(schema);
        var error = "";
        try { form.Validate(new Dictionary<string, string?> { ["amount"] = "not a number" }); }
        catch (ArgumentException exception) { error = exception.Message; }
        await Assert.That(error).IsEqualTo($"args.amount: expected {type}.");
    }

    [Test]
    [Arguments("string")]
    [Arguments("number")]
    [Arguments("integer")]
    public async Task Form_BlankOptionalPrimitiveTextFieldsAreOmitted(string type)
    {
        var schema = """{"type":"object","properties":{"value":{"type":"PRIMITIVE"}}}""".Replace("PRIMITIVE", type);
        var form = new ToolParameterForm(schema);
        foreach (var text in new[] { "", " \t " })
        {
            var arguments = form.Validate(new Dictionary<string, string?> { ["value"] = text });
            await Assert.That(ToolArguments.Validate(schema, arguments).Count).IsEqualTo(0);
        }
    }
}
