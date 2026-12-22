using RevitModelMcp.Control;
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
        await Assert.That(parsed.IncludeWarnings).IsTrue();
        var errorsOnly = ControlJobParser.Parse("""{"command":"compile-code","code":"return 1;","includeWarnings":false}""");
        await Assert.That(errorsOnly.IncludeWarnings).IsFalse();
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
        var hash = CodeSource.CacheKey("return 1;", "auto", 2026);
        await Assert.That(hash).IsEqualTo(CodeSource.CacheKey("return 1;", "auto", 2026));
        await Assert.That(hash).IsNotEqualTo(CodeSource.CacheKey("return 2;", "auto", 2026));
        await Assert.That(hash).IsNotEqualTo(CodeSource.CacheKey("return 1;", "group", 2026));
        await Assert.That(hash).IsNotEqualTo(CodeSource.CacheKey("return 1;", "auto", 2025));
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
        await Assert.That(errors[1].TryGetProperty("hint", out _)).IsFalse();
        await Assert.That(data.GetProperty("warnings")[0].GetProperty("id").GetString()).IsEqualTo("CS0618");
        await Assert.That(data.GetProperty("scriptWarnings")[0].GetProperty("ruleId").GetString()).IsEqualTo("r");
    }

    private const string Stubs = """
        namespace RevitModelMcp.Control { public class ScriptContext { public Autodesk.Revit.DB.Document Document => null; } }
        namespace Autodesk.Revit.DB
        {
            public class Parameter { }
            public class Element
            {
                public string Name { get; set; }
                public Parameter LookupParameter(string name) => null;
                [System.Obsolete("Use Name.")] public string OldName => null;
            }
            public class Wall : Element { public double Width => 0; }
            public class Document { public string Title => null; public void Regenerate() { } }
            public class Transaction { public void Start() { } }
            public class FilteredElementCollector { public FilteredElementCollector(Document document) { } }
            public enum BuiltInCategory { OST_Walls, OST_Floors, OST_Doors }
        }
        namespace Autodesk.Revit.DB.Architecture { public class Room { } }
        namespace Autodesk.Revit.DB.Structure { public class Rebar { } }
        namespace Autodesk.Revit.DB.Mechanical { public class Duct { } }
        namespace Autodesk.Revit.DB.Plumbing { public class Pipe { } }
        namespace Autodesk.Revit.DB.Electrical { public class Wire { } }
        namespace Autodesk.Revit.UI { public class TaskDialog { } }
        namespace Autodesk.Revit.UI.Selection { public class Selection { } }
        """;

    private static readonly Lazy<string[]> References = new(() =>
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(File.Exists).ToArray();
        if (!ScriptCompilerHost.Compile(Stubs, "CompileCodeStubs", "none", platform, null, out var assembly, out _, out var diagnostics, out _))
            throw new InvalidOperationException(string.Join("; ", diagnostics.Select(item => item.Message)));
        var path = Path.Combine(Path.GetTempPath(), "compile-code-stubs-" + Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllBytes(path, assembly);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => File.Delete(path);
        return [.. platform, path];
    });

    private sealed record Checked(bool Compiled, bool EntryValid,
        (int Line, int Column, string Id, string Message, string? Symbol, string? Receiver, (string Name, string Kind, string? Signature)[] NearMatches)[] Errors,
        (int Line, int Column, string Id, string Message)[] Warnings);

    private static Checked Check(string code)
    {
        var compiled = ScriptCompilerHost.Check(CodeSource.BuildSource(code), "McpCheck_Test", References.Value,
            "RevitModelMcp.Control.ScriptContext", out var errors, out var warnings, out var entryValid);
        return new Checked(compiled, entryValid, errors, warnings);
    }

    [Test]
    [Arguments("return ctx.Document.Titel;", "Autodesk.Revit.DB.Document", "Autodesk.Revit.DB.Document.Title")]
    [Arguments("return ctx.Document?.Titel;", "Autodesk.Revit.DB.Document", "Autodesk.Revit.DB.Document.Title")]
    [Arguments("Wall wall = null; return wall.Naem;", "Autodesk.Revit.DB.Wall", "Autodesk.Revit.DB.Element.Name")]
    [Arguments("return new Wall { Naem = \"x\" };", "Autodesk.Revit.DB.Wall", "Autodesk.Revit.DB.Element.Name")]
    [Arguments("Wall wall = null; return wall.LookupParamter(\"Mark\");", "Autodesk.Revit.DB.Wall", "Autodesk.Revit.DB.Element.LookupParameter")]
    [Arguments("ctx.Document.Regenrate(); return null;", "Autodesk.Revit.DB.Document", "Autodesk.Revit.DB.Document.Regenerate")]
    [Arguments("return BuiltInCategory.OST_Wals;", "Autodesk.Revit.DB.BuiltInCategory", "Autodesk.Revit.DB.BuiltInCategory.OST_Walls")]
    [Arguments("return new FilteredElementColector(ctx.Document);", null, "Autodesk.Revit.DB.FilteredElementCollector")]
    [Arguments("return new List<int>().Whree(item => item > 1);", "System.Collections.Generic.List<int>", "System.Linq.Enumerable.Where")]
    public async Task Check_SuggestsTheMisspelledNameFirst(string code, string? receiver, string expected)
    {
        var error = Check(code).Errors.Single();
        await Assert.That(error.Receiver).IsEqualTo(receiver);
        await Assert.That(error.NearMatches[0].Name).IsEqualTo(expected);
    }

    [Test]
    public async Task Check_DescribesTheSuggestedMember()
    {
        var match = Check("Wall wall = null; return wall.LookupParamter(\"Mark\");").Errors.Single().NearMatches[0];
        await Assert.That(match.Kind).IsEqualTo("method");
        await Assert.That(match.Signature).IsEqualTo("public Parameter LookupParameter(string name)");
        await Assert.That(Check("return BuiltInCategory.OST_Wals;").Errors.Single().NearMatches[0].Kind).IsEqualTo("enumValue");
    }

    [Test]
    public async Task Check_ReturnsNoMatchesWhenNothingIsClose()
    {
        var member = Check("return ctx.Document.CompletelyDifferent;").Errors.Single();
        await Assert.That(member.NearMatches).IsEmpty();
        await Assert.That(CodeSource.LookupHint(member.Symbol!, member.Receiver))
            .IsEqualTo("Call revit_api_lookup with query=\"Autodesk.Revit.DB.Document\", kind=\"member\" and include_inherited=true.");
        var type = Check("return new Zyxwvutsrqponmlk();").Errors.Single();
        await Assert.That(type.NearMatches).IsEmpty();
        await Assert.That(CodeSource.LookupHint(type.Symbol!, type.Receiver)).IsEqualTo("Call revit_api_lookup with query=\"Zyxwvutsrqponmlk\".");
    }

    [Test]
    public async Task Check_ResolvesAtMostFiveDistinctNames()
    {
        var names = new[] { "Titel", "Tilte", "Ttile", "Titl", "Tite", "Titla", "Titel" };
        var errors = Check(string.Join("\n", names.Select(name => $"ctx.Log(ctx.Document.{name});")).Replace("ctx.Log(", "Console.WriteLine(") + "\nreturn null;").Errors;
        await Assert.That(errors.Select(item => item.NearMatches.Length > 0).ToArray().SequenceEqual([true, true, true, true, true, false, true])).IsTrue();
    }

    [Test]
    public async Task Check_CompiledNeedsAValidEntryPoint()
    {
        var valid = Check("return 1;");
        await Assert.That(valid.Compiled).IsTrue();
        await Assert.That(valid.EntryValid).IsTrue();
        var invalid = Check("public static class Script { public static object Run(ScriptContext ctx) => 1; }");
        await Assert.That(invalid.Errors).IsEmpty();
        await Assert.That(invalid.EntryValid).IsFalse();
        await Assert.That(invalid.Compiled).IsFalse();
    }

    [Test]
    [Arguments("var t = new Transaction();\nt.Start(); ctx.Document.Titel();\nreturn 1;", 2, 25, "CS1061")]
    [Arguments("for (var i = 0; i < 2; i++) { ctx.Document.Titel(); }\nreturn 1;", 1, 44, "CS1061")]
    [Arguments("foreach (var i in new[] { 1 })\n        ctx.Document.Titel();\nreturn 1;", 2, 22, "CS1061")]
    [Arguments("var a = 1;\nvar b = a;", 2, 1, "CS0161")]
    [Arguments("var a = 1;\n\n", 1, 1, "CS0161")]
    public async Task ErrorPositionsMatchTheSubmittedSource(string code, int line, int column, string id)
    {
        var error = Check(code).Errors.Single();
        await Assert.That((error.Line, error.Column, error.Id)).IsEqualTo((line, column, id));
        await Assert.That(ScriptCompilerHost.Compile(CodeSource.BuildSource(code), "McpScript_Positions", "auto", References.Value, null,
            out _, out _, out var diagnostics, out _)).IsFalse();
        await Assert.That((diagnostics.Single().Line, diagnostics.Single().Column, diagnostics.Single().Id)).IsEqualTo((line, column, id));
    }

    [Test]
    public async Task Check_ReportsObsoleteCallsAsWarnings()
    {
        var result = Check("Wall wall = null;\nreturn wall.OldName;");
        await Assert.That(result.Compiled).IsTrue();
        await Assert.That(result.Warnings.Select(item => (item.Line, item.Column, item.Id)).ToArray()).IsEquivalentTo(new[] { (2, 8, "CS0618") });
    }

    [Test]
    public async Task AnalyzeGotchas_StillReportsLoopsWhenTheScriptHasErrors()
    {
        var found = ScriptCompilerHost.AnalyzeGotchas(
            CodeSource.BuildSource("foreach (var item in new[] { 1 })\n{ ctx.Document.Regenerate(); ctx.Document.Titel(); }"), "auto", 2026, References.Value);
        await Assert.That(found.Select(item => (item.Line, item.RuleId))).Contains((2, "regenerate-in-loop"));
    }
}
