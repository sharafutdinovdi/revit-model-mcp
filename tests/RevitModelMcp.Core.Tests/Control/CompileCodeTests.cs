using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class CompileCodeTests
{
    [Test]
    public async Task Parse_CompileCode_DefaultsAndAddressing()
    {
        var parsed = ControlJobParser.Parse("""{"command":"compile-code","code":"return 1;","targetDocument":" Model ","targetProcessId":7}""");
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.CompileCode);
        await Assert.That(parsed.Code).IsEqualTo("return 1;");
        await Assert.That(parsed.CodeTransaction).IsEqualTo("auto");
        await Assert.That(parsed.TargetDocument).IsEqualTo("Model");
        await Assert.That(parsed.TargetProcessId).IsEqualTo(7);
        var explicitMode = ControlJobParser.Parse("""{"command":"compile-code","code":"return 1;","transaction":"read"}""");
        await Assert.That(explicitMode.CodeTransaction).IsEqualTo("read");
    }

    [Test]
    [Arguments("")]
    [Arguments("\"code\":\"\"")]
    [Arguments("\"code\":\"return 1;\",\"transaction\":\"bogus\"")]
    [Arguments("\"code\":\"a\\u0001b\"")]
    public async Task Parse_CompileCode_RejectsInvalidFields(string fields)
    {
        var parsed = ControlJobParser.Parse("{\"command\":\"compile-code\"" + (fields.Length > 0 ? "," + fields : "") + "}");
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(parsed.Error).IsNotNull();
    }

    [Test]
    public async Task CompileCode_IsNotAnActionSoItRunsWhileReadOnly()
    {
        var parsed = ControlJobParser.Parse("""{"command":"compile-code","code":"return 1;"}""");
        await Assert.That(parsed.Action).IsNull();
        await Assert.That(ActionJobParser.IsAction("compile-code")).IsFalse();
    }

    [Test]
    public async Task CompilationHash_DependsOnEveryInput()
    {
        var hash = CodeSource.CompilationHash("return 1;", "auto", 2026);
        await Assert.That(hash).IsEqualTo(CodeSource.CompilationHash("return 1;", "auto", 2026));
        await Assert.That(hash).IsNotEqualTo(CodeSource.CompilationHash("return 2;", "auto", 2026));
        await Assert.That(hash).IsNotEqualTo(CodeSource.CompilationHash("return 1;", "group", 2026));
        await Assert.That(hash).IsNotEqualTo(CodeSource.CompilationHash("return 1;", "auto", 2025));
        await Assert.That(hash.Length).IsEqualTo(64);
    }

    [Test]
    [Arguments("CS1061", "Foo", "'Wall' does not contain a definition for 'Foo'", "Foo")]
    [Arguments("CS0117", "Bar", "'Wall' does not contain a definition for 'Bar'", "Bar")]
    [Arguments("CS0246", "Autodesk.Revit.DB.Wal", "The type or namespace name 'Wal' could not be found", "Wal")]
    [Arguments("CS0246", "List<Wal>", "x", "List")]
    [Arguments("CS1061", null, "'Wall' does not contain a definition for 'Foo' and no extension method", "Foo")]
    [Arguments("CS0246", "", "The type or namespace name 'Wal' could not be found", "Wal")]
    [Arguments("CS0103", "x", "The name 'x' does not exist", null)]
    [Arguments("CS1061", "a b", "no quotes", null)]
    public async Task UnresolvedSymbol_ExtractsLookupNameOnlyForSupportedDiagnostics(string id, string? span, string message, string? expected)
    {
        await Assert.That(CodeSource.UnresolvedSymbol(id, span, message)).IsEqualTo(expected);
    }

    [Test]
    public async Task CompileCodeResult_SerializesDiagnosticsAndOmitsEmptyNearMatches()
    {
        var result = new CompileCodeResult
        {
            Compiled = false,
            EntryValid = true,
            RevitYear = 2026,
            CompilationHash = "abc",
            Errors =
            [
                new CodeDiagnostic
                {
                    Line = 3, Column = 5, Id = "CS0246", Message = "missing",
                    NearMatches = [new ApiNearMatch { Name = "Autodesk.Revit.DB.Wall", Kind = "class" }]
                },
                new CodeDiagnostic { Line = 4, Column = 1, Id = "CS1002", Message = "; expected" }
            ],
            Warnings = [new CodeDiagnostic { Line = 1, Column = 1, Id = "CS0618", Message = "obsolete" }],
            ScriptWarnings = [new ScriptWarning { RuleId = "r", Member = "m", Message = "x" }]
        };
        using var json = System.Text.Json.JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<CompileCodeResult>.Ok("compile-code", result, 1)));
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("compiled").GetBoolean()).IsFalse();
        await Assert.That(data.GetProperty("entryValid").GetBoolean()).IsTrue();
        await Assert.That(data.GetProperty("revitYear").GetInt32()).IsEqualTo(2026);
        await Assert.That(data.GetProperty("compilationHash").GetString()).IsEqualTo("abc");
        var errors = data.GetProperty("errors");
        await Assert.That(errors[0].GetProperty("nearMatches")[0].GetProperty("name").GetString()).IsEqualTo("Autodesk.Revit.DB.Wall");
        await Assert.That(errors[1].TryGetProperty("nearMatches", out _)).IsFalse();
        await Assert.That(data.GetProperty("warnings")[0].GetProperty("id").GetString()).IsEqualTo("CS0618");
        await Assert.That(data.GetProperty("scriptWarnings")[0].GetProperty("ruleId").GetString()).IsEqualTo("r");
    }
}
