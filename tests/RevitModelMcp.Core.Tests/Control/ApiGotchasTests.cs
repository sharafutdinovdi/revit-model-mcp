using System.Text.Json;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ApiGotchasTests
{
    [Test]
    public async Task Registry_CoversTheKnownSilentPitfalls()
    {
        var members = ApiGotchas.All.SelectMany(rule => rule.Members).ToList();
        await Assert.That(ApiGotchas.All.Count).IsEqualTo(15);
        await Assert.That(ApiGotchas.All.Select(rule => rule.RuleId).Distinct().Count()).IsEqualTo(ApiGotchas.All.Count);
        foreach (var member in new[]
        {
            "BindingMap.ReInsert", "DefinitionBindingMap.ReInsert", "InternalDefinition.SetAllowVaryBetweenGroups", "Document.Delete",
            "Document.LoadFamily", "Document.Save", "Document.SaveAs", "Document.Close", "FamilyManager.Set", "FamilyManager.NewType",
            "ElementTransformUtils.MoveElement", "ElementTransformUtils.RotateElement", "SubTransaction.Commit",
            "TransactionGroup.Assimilate", "Document.Regenerate", "UIApplication.PostCommand"
        })
            await Assert.That(members).Contains(member);
        await Assert.That(ApiGotchas.ForMember("BindingMap", "ReInsert", null)!.Single().Message).Contains("VariesAcrossGroups");
        await Assert.That(ApiGotchas.ForMember("Wall", "Create", 2026)).IsNull();
    }

    [Test]
    public async Task Registry_EveryRuleFollowsTheSchema()
    {
        foreach (var rule in ApiGotchas.All)
        {
            await Assert.That(string.IsNullOrWhiteSpace(rule.RuleId)).IsFalse();
            await Assert.That(rule.Members.Length).IsGreaterThan(0);
            foreach (var member in rule.Members)
                await Assert.That(member.IndexOf('.') > 0 && member.IndexOf('.') < member.Length - 1).IsTrue();
            await Assert.That(new[] { "warning", "info" }).Contains(rule.Severity);
            await Assert.That(new[] { "high", "medium" }).Contains(rule.Confidence);
            await Assert.That(string.IsNullOrWhiteSpace(rule.Category)).IsFalse();
            await Assert.That(string.IsNullOrWhiteSpace(rule.Message)).IsFalse();
            await Assert.That(string.IsNullOrWhiteSpace(rule.SuggestedFix)).IsFalse();
        }
        var semanticOnly = ApiGotchas.All.Where(rule => rule.Pattern is null).Select(rule => rule.RuleId).ToList();
        await Assert.That(semanticOnly).Contains("collector-in-loop");
        await Assert.That(semanticOnly).Contains("regenerate-in-loop");
        await Assert.That(ApiGotchas.All.Single(rule => rule.RuleId == "collector-in-loop").Category).IsEqualTo("performance");
    }

    [Test]
    public async Task ForMember_LooksUpByMemberAndFiltersByRevitYear()
    {
        await Assert.That(ApiGotchas.ForMember("ElementId", "IntegerValue", 2023)).IsNull();
        var current = ApiGotchas.ForMember("ElementId", "IntegerValue", 2024)!.Single();
        await Assert.That(current.RuleId).IsEqualTo("element-id-integer-value");
        await Assert.That(current.Severity).IsEqualTo("warning");
        await Assert.That(current.Category).IsEqualTo("version-compat");
        await Assert.That(current.Confidence).IsEqualTo("high");
        await Assert.That(current.SuggestedFix).Contains("ElementId.Value");
        await Assert.That(ApiGotchas.ForMember("ElementId", "IntegerValue")!.Single().RuleId).IsEqualTo("element-id-integer-value");
        await Assert.That(ApiGotchas.ForMember("elementid", "integervalue", 2026)!.Single().RuleId).IsEqualTo("element-id-integer-value");
        await Assert.That(ApiGotchas.ForMember("FilteredElementCollector", ".ctor", 2026)!.Single().RuleId).IsEqualTo("collector-in-loop");
        var regenerate = ApiGotchas.ForMember("Document", "Regenerate", 2026)!.Select(item => item.RuleId).ToList();
        await Assert.That(regenerate).Contains("regenerate-before-geometry");
        await Assert.That(regenerate).Contains("regenerate-in-loop");
        await Assert.That(ApiGotchas.ForMember("Document", "Nothing", 2026)).IsNull();
        var bounded = new ApiGotcha { RuleId = "bounded", MinRevitYear = 2022, MaxRevitYear = 2023 };
        await Assert.That(bounded.AppliesTo(2021)).IsFalse();
        await Assert.That(bounded.AppliesTo(2022)).IsTrue();
        await Assert.That(bounded.AppliesTo(2023)).IsTrue();
        await Assert.That(bounded.AppliesTo(2024)).IsFalse();
        await Assert.That(bounded.AppliesTo(null)).IsTrue();
    }

    [Test]
    public async Task ScanScript_ReportsLineAndRuleMetadata()
    {
        var warning = ApiGotchas.ScanScript("var a = 1;\n// doc.Delete(x);\nvar removed = doc.Delete(ids);", "auto", 2026).Single();
        await Assert.That(warning.Line).IsEqualTo(3);
        await Assert.That(warning.Severity).IsEqualTo("warning");
        await Assert.That(warning.Category).IsEqualTo("api-behavior");
        await Assert.That(warning.Confidence).IsEqualTo("high");
        await Assert.That(warning.SuggestedFix).Contains("dry_run");
    }

    [Test]
    public async Task RollbackRefusal_NamesOnlyTheDeferredCall()
    {
        var posted = ApiGotchas.ScanScript("doc.Delete(ids);\nctx.UiApplication.PostCommand(id);", "auto", 2026);
        await Assert.That(ApiGotchas.RollbackRefusal(posted)!).Contains("UIApplication.PostCommand on line 2");
        var other = ApiGotchas.ScanScript("doc.Delete(ids);\nvar ok = ctx.UiApplication.CanPostCommand(id);", "auto", 2026);
        await Assert.That(other).IsNotEmpty();
        await Assert.That(ApiGotchas.RollbackRefusal(other)).IsNull();
    }

    [Test]
    public async Task MergeWarnings_AddsOnlyUnreportedContextRules()
    {
        const string code = "doc.Delete(ids);\nparameter.Set(1.5);\nvar box = wall.get_BoundingBox(null);";
        var semantic = new[] { new ScriptWarning { RuleId = "delete-cascade", Member = "Document.Delete", Message = "m", Line = 1 } };
        var merged = ApiGotchas.MergeWarnings(semantic, code, "auto", 2026);
        await Assert.That(merged.Select(item => item.RuleId).ToList()).IsEquivalentTo(new[] { "delete-cascade", "regenerate-before-geometry" });
        await Assert.That(merged[0]).IsSameReferenceAs(semantic[0]);
        await Assert.That(ApiGotchas.MergeWarnings([], "doc.Regenerate(); var box = wall.get_BoundingBox(null);", "auto", 2026)).IsEmpty();
    }

    [Test]
    [Arguments("var mgr = new MyManager();\nmgr.Set(\"a\", 1);", "family-manager-current-type")]
    [Arguments("myFactory.NewFamilyInstance(1);", "symbol-activate")]
    public async Task MergeWarnings_DropsTextMatchesTheSemanticPassRejected(string code, string ruleId)
    {
        await Assert.That(ApiGotchas.ScanScript(code, "auto", 2026).Select(item => item.RuleId)).Contains(ruleId);
        await Assert.That(ApiGotchas.MergeWarnings([], code, "auto", 2026)).IsEmpty();
    }

    [Test]
    public async Task ReviewText_ListsEachWarningWithItsLineAndRule()
    {
        var text = ApiGotchas.ReviewText(
        [
            new ScriptWarning { RuleId = "regenerate-in-loop", Member = "Document.Regenerate", Message = "Slow.", Line = 2 },
            new ScriptWarning { RuleId = "delete-cascade", Member = "Document.Delete", Message = "Cascades." }
        ]);
        await Assert.That(text).IsEqualTo("\nAPI warnings:\n- Line 2: Document.Regenerate (regenerate-in-loop): Slow.\n- Document.Delete (delete-cascade): Cascades.");
        await Assert.That(ApiGotchas.ReviewText([])).IsEqualTo("");
        await Assert.That(ApiGotchas.ReviewText(null)).IsEqualTo("");
    }

    [Test]
    [Arguments("definitions.ReInsert(definition, binding);", "binding-reinsert", "BindingMap.ReInsert")]
    [Arguments("internalDefinition.SetAllowVaryBetweenGroups(doc, false);", "vary-between-groups", "InternalDefinition.SetAllowVaryBetweenGroups")]
    [Arguments("var removed = doc.Delete(ids);", "delete-cascade", "Document.Delete")]
    [Arguments("ctx.Document.Save();", "document-io-in-transaction", "Document.Save")]
    [Arguments("doc.LoadFamily(path, out var family);", "document-io-in-transaction", "Document.LoadFamily")]
    [Arguments("doc.FamilyManager.Set(parameter, 3);", "family-manager-current-type", "FamilyManager.Set")]
    [Arguments("ElementTransformUtils.MoveElement(doc, id, offset);", "transform-pinned-or-grouped", "ElementTransformUtils.MoveElement")]
    [Arguments("using var group = new TransactionGroup(doc, \"x\");", "nested-scopes", "SubTransaction.Commit")]
    [Arguments("var box = wall.get_BoundingBox(null);", "regenerate-before-geometry", "Document.Regenerate")]
    [Arguments("parameter.Set(1200.0);", "parameter-internal-units", "Parameter.Set")]
    [Arguments("var mark = wall.LookupParameter(\"Mark\");", "lookup-parameter-name", "Element.LookupParameter")]
    [Arguments("doc.Create.NewFamilyInstance(point, symbol, kind);", "symbol-activate", "ItemFactoryBase.NewFamilyInstance")]
    [Arguments("return id.IntegerValue;", "element-id-integer-value", "ElementId.IntegerValue")]
    public async Task ScanScript_ReportsEachRuleWithItsMember(string code, string ruleId, string member)
    {
        var warning = ApiGotchas.ScanScript(code, "auto", 2026).Single(item => item.RuleId == ruleId);
        await Assert.That(warning.Member).IsEqualTo(member);
        await Assert.That(warning.Message.Length).IsGreaterThan(0);
    }

    [Test]
    public async Task ScanScript_IgnoresCommentsStringsAndCharacterLiterals()
    {
        var source = string.Join("\n",
            "// doc.Delete(ids);",
            "/* map.ReInsert(definition, binding);",
            "   ElementTransformUtils.MoveElement(doc, id, offset); */",
            "var text = \"doc.Delete(ids)\";",
            "var escaped = \"say \\\"doc.Delete(ids)\\\" twice\";",
            "var verbatim = @\"a \"\"quoted\"\" map.ReInsert(x, y)\";",
            "var interpolated = $\"{count} wall.LookupParameter(\\\"Mark\\\")\";",
            "var raw = \"\"\"",
            "    id.IntegerValue",
            "    \"\"\";",
            "var quote = '\"';",
            "var apostrophe = '\\'';",
            "return text.Length;");
        await Assert.That(ApiGotchas.ScanScript(source, "auto", 2026)).IsEmpty();
        var stripped = ApiGotchas.StripCommentsAndStrings(source);
        await Assert.That(stripped.Split('\n').Length).IsEqualTo(source.Split('\n').Length);
        await Assert.That(stripped).Contains("return text.Length;");
    }

    [Test]
    public async Task ScanScript_RespectsTransactionModeUnlessPatternsAndRevitYear()
    {
        await Assert.That(ApiGotchas.ScanScript("doc.LoadFamily(path);", "group", 2026)).IsEmpty();
        await Assert.That(ApiGotchas.ScanScript("fm.CurrentType = type; fm.Set(parameter, 3);", "auto", 2026)).IsEmpty();
        await Assert.That(ApiGotchas.ScanScript("symbol.Activate(); doc.Create.NewFamilyInstance(point, symbol, kind);", "auto", 2026)).IsEmpty();
        await Assert.That(ApiGotchas.ScanScript("doc.Regenerate(); var box = wall.get_BoundingBox(null);", "auto", 2026)).IsEmpty();
        await Assert.That(ApiGotchas.ScanScript("return id.IntegerValue;", "auto", 2023)).IsEmpty();
        await Assert.That(ApiGotchas.ScanScript("return id.IntegerValue;", "auto", null).Single().RuleId).IsEqualTo("element-id-integer-value");
        await Assert.That(ApiGotchas.ScanScript("File.Delete(path); Directory.Delete(folder); stream.Close(); xml.Save(path);", "auto", 2026)).IsEmpty();
        await Assert.That(ApiGotchas.ScanScript("doc.Delete(a); doc.Delete(b);", "auto", 2026).Count).IsEqualTo(1);
        await Assert.That(ApiGotchas.ScanScript("", "auto", 2026)).IsEmpty();
    }

    [Test]
    public async Task BlastRadius_TotalsEveryCategoryAndCapsTheMostTouched()
    {
        var counter = new BlastRadiusCounter();
        for (var index = 0; index < 25; index++) counter.Add($"Category {index:00}", added: index + 1);
        counter.Add("Category 00", modified: 2);
        counter.Add(null, deleted: 3);
        counter.Add("Untouched");
        var summary = counter.ToSummary();
        await Assert.That(summary.Added).IsEqualTo(Enumerable.Range(1, 25).Sum());
        await Assert.That(summary.Modified).IsEqualTo(2);
        await Assert.That(summary.Deleted).IsEqualTo(3);
        await Assert.That(summary.Categories.Count).IsEqualTo(BlastRadiusSummary.MaxCategories);
        await Assert.That(summary.CategoriesOmitted).IsEqualTo(6);
        await Assert.That(summary.Categories[0].Name).IsEqualTo("Category 24");
        await Assert.That(summary.Categories.Zip(summary.Categories.Skip(1), (first, second) => first.Total >= second.Total).All(ordered => ordered)).IsTrue();
        await Assert.That(summary.Categories.Any(item => item.Name == "Untouched")).IsFalse();
        var small = new BlastRadiusCounter();
        small.Add(null, deleted: 4);
        await Assert.That(small.ToSummary().Categories.Single().Name).IsEqualTo(BlastRadiusCounter.UnknownCategory);
        await Assert.That(new BlastRadiusCounter().ToSummary().Categories).IsEmpty();
    }

    [Test]
    public async Task Serialize_EmitsScriptWarningsAndBlastRadiusOnlyWhenPresent()
    {
        var counter = new BlastRadiusCounter();
        counter.Add("Walls", added: 1, modified: 2, deleted: 3);
        var result = new ActionResultData
        {
            ScriptWarnings = ApiGotchas.ScanScript("doc.Delete(ids);", "auto", 2026),
            BlastRadius = counter.ToSummary()
        };
        var json = CommandResponseJsonSerializer.Serialize(CommandResponse<ActionResultData>.Ok("execute-code", result, 1));
        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        var warning = data.GetProperty("scriptWarnings")[0];
        await Assert.That(warning.GetProperty("ruleId").GetString()).IsEqualTo("delete-cascade");
        await Assert.That(warning.GetProperty("member").GetString()).IsEqualTo("Document.Delete");
        var blast = data.GetProperty("blastRadius");
        await Assert.That(blast.GetProperty("added").GetInt32()).IsEqualTo(1);
        await Assert.That(blast.GetProperty("modified").GetInt32()).IsEqualTo(2);
        await Assert.That(blast.GetProperty("deleted").GetInt32()).IsEqualTo(3);
        await Assert.That(blast.GetProperty("categories")[0].GetProperty("name").GetString()).IsEqualTo("Walls");
        await Assert.That(blast.GetProperty("categories")[0].GetProperty("deleted").GetInt32()).IsEqualTo(3);
        await Assert.That(blast.TryGetProperty("categoriesOmitted", out _)).IsFalse();
        var empty = CommandResponseJsonSerializer.Serialize(CommandResponse<ActionResultData>.Ok("execute-code", new ActionResultData(), 1));
        await Assert.That(empty).DoesNotContain("scriptWarnings");
        await Assert.That(empty).DoesNotContain("blastRadius");
    }
}
