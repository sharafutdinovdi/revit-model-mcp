using System.IO.Compression;
using System.Text.RegularExpressions;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ApiVersionIndexTests
{
    private const string Db = "Autodesk.Revit.DB.";

    private static string Years(ApiAvailability item) => string.Concat(ApiVersionIndex.Years.Select(year => item.In(year) switch
    {
        ApiYearStatus.Supported => '+',
        ApiYearStatus.Obsolete => 'o',
        _ => '-'
    }));

    [Test]
    [Arguments("P:" + Db + "ElementId.IntegerValue", "++oo--")]
    [Arguments("P:" + Db + "ElementId.Value", "--++++")]
    [Arguments("M:" + Db + "ElementId.#ctor(System.Int32)", "++oo--")]
    [Arguments("M:" + Db + "ElementId.#ctor(System.Int64)", "--++++")]
    [Arguments("T:" + Db + "BuiltInParameterGroup", "++o---")]
    [Arguments("F:" + Db + "BuiltInParameterGroup.PG_DATA", "++o---")]
    [Arguments("T:" + Db + "DisplayUnitType", "------")]
    [Arguments("M:" + Db + "Curve.Intersect(" + Db + "Curve)", "++++o-")]
    [Arguments("M:" + Db + "Curve.Intersect(" + Db + "Curve," + Db + "CurveIntersectResultOption)", "----++")]
    [Arguments("M:" + Db + "ExtensibleStorage.Entity.Get``1(System.String)", "++++++")]
    [Arguments("T:" + Db + "SpecTypeId.String", "++++++")]
    [Arguments("T:" + Db + "NumberingSchemaTypes.StructuralNumberingSchemas", "+++++o")]
    [Arguments("P:" + Db + "Wall.Name", "++++++")]
    [Arguments("T:Autodesk.Revit.UI.TaskDialog", "++++++")]
    public async Task Find_ReturnsTheStatusOfEveryYear(string key, string expected)
    {
        await Assert.That(Years(ApiVersionIndex.Find(key)!)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("P:" + Db + "ElementId.Valeu")]
    [Arguments("M:" + Db + "ElementId.#ctor(System.String)")]
    [Arguments("M:" + Db + "ElementId.Parse")]
    [Arguments("T:" + Db + "Elementid")]
    [Arguments("M:" + Db + "Wall.#ctor")]
    [Arguments("ElementId")]
    [Arguments("T:")]
    [Arguments("")]
    public async Task Find_UnknownNameIsNeverSupported(string key)
    {
        await Assert.That(ApiVersionIndex.Find(key)).IsNull();
    }

    [Test]
    [Arguments("P:" + Db + "ElementId.IntegerValue", null, 2024, 2026, 2022, 2025)]
    [Arguments("P:" + Db + "ElementId.Value", 2024, null, null, 2024, 2027)]
    [Arguments("T:" + Db + "DisplayUnitType", null, null, 2022, null, null)]
    [Arguments("T:" + Db + "Wall", null, null, null, 2022, 2027)]
    public async Task Availability_SummarizesTheLifecycle(string key, int? introduced, int? obsoleteSince, int? removedIn, int? minYear, int? maxYear)
    {
        var item = ApiVersionIndex.Find(key)!;
        await Assert.That((item.Introduced, item.ObsoleteSince, item.RemovedIn, item.MinYear, item.MaxYear))
            .IsEqualTo((introduced, obsoleteSince, removedIn, minYear, maxYear));
    }

    [Test]
    public async Task Find_ReturnsHintsAndSignatureChanges()
    {
        await Assert.That(ApiVersionIndex.Find("P:" + Db + "ElementId.IntegerValue")!.ReplacementHint!).Contains("ElementId.Value");
        await Assert.That(ApiVersionIndex.Find("T:" + Db + "Wall")!.ReplacementHint).IsNull();
        var changes = ApiVersionIndex.Find("P:" + Db + "Electrical.WireType.Insulation")!.SignatureChanges;
        await Assert.That(changes.Select(change => change.Year).ToArray()).IsEquivalentTo(new[] { 2022, 2026 });
        await Assert.That(changes[1].Signature).IsEqualTo("Autodesk.Revit.DB.ElementId { get; set; }");
    }

    [Test]
    [Arguments(2021)]
    [Arguments(2028)]
    public async Task In_RejectsAYearOutsideTheIndex(int year)
    {
        await Assert.That(() => ApiVersionIndex.Find("T:" + Db + "Wall")!.In(year)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task NameLookup_CountsAllOverloadsAsOneName()
    {
        var lookup = new ApiVersionIndex.NameLookup();
        await Assert.That(Years(lookup.Find(Db + "Curve", "Intersect")!)).IsEqualTo("++++++");
        await Assert.That(Years(lookup.Find(Db + "Wall", "Name")!)).IsEqualTo("++++++");
        await Assert.That(lookup.Find(null, "BuiltInParameterGroup")!.Key).IsEqualTo("T:" + Db + "BuiltInParameterGroup");
        await Assert.That(lookup.Find(Db + "ElementId", "Valeu")).IsNull();
        await Assert.That(lookup.Find(null, "Zyxwvut")).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Evaluate_ReadsALargeEnumOnceForManyUnknownNames(bool distinct)
    {
        const string owner = Db + "BuiltInParameter";
        var names = Enumerable.Range(1, 2000).Select(line => (Line: line, Name: distinct ? "BAD" + line : "BAD")).ToArray();
        var errors = names.Select(item => (item.Line, "CS0117", (string?)item.Name, (string?)owner)).ToArray();
        var unbound = names.Select(item => (item.Line, item.Name, true, (string?)owner, (string?)null)).ToArray();
        await Assert.That(ApiVersionIndex.Find("T:" + owner)).IsNotNull();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = ApiCompatibility.Evaluate([2022], 2026, false, ([], unbound), errors);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(result.Years[0].Metadata).IsEqualTo("unknown");
        // Splitting the enum for every name takes more than a gigabyte.
        await Assert.That(allocated).IsLessThan(50_000_000);
    }

    [Test]
    [Arguments("#line 1 \"generated.cs\"\nreturn ctx.Element.Id.Value;")]
    [Arguments("#line hidden\nreturn ctx.Element.Id.Value;")]
    [Arguments("#line default\nreturn ctx.Element.Id.Value;")]
    [Arguments("#line 900 \"submitted.cs\"\nreturn ctx.Element.Id.Value;")]
    public async Task Evaluate_ChecksCodeBehindALineDirective(string code)
    {
        var result = Evaluate(code, 2022);
        await Assert.That(result.Years[0].Metadata).IsEqualTo("missing");
        await Assert.That((result.Issues.Single().Symbol, result.Issues.Single().Line)).IsEqualTo(("P:" + Db + "ElementId.Value", 2));
    }

    [Test]
    public async Task IndexFile_IsWellFormedAndSmall()
    {
        await using var resource = typeof(ApiVersionIndex).Assembly.GetManifestResourceStream("RevitModelMcp.Core.Control.revit_api_versions.txt.gz")!;
        await Assert.That(resource.Length).IsLessThan(500_000);
        using var reader = new StreamReader(new GZipStream(resource, CompressionMode.Decompress));
        var lines = (await reader.ReadToEndAsync()).TrimEnd('\n').Split('\n');
        await Assert.That(lines[0]).IsEqualTo("schema\t1");
        var packages = lines.Skip(1).Take(6).Select(line => line.Split('\t')).ToArray();
        await Assert.That(packages.All(item => item[0] == "package" && item[2].StartsWith(item[1] + ".", StringComparison.Ordinal))).IsTrue();
        await Assert.That(packages.Select(item => int.Parse(item[1])).SequenceEqual(ApiVersionIndex.Years)).IsTrue();
        var malformed = lines.Skip(7).Where(line => !Regex.IsMatch(line,
            @"^(T:[\w.`]+\t[+o-]{6}|[MPFE]:[^\t]+(\t([+o-]{6})?)?)(\t[^\t]*){0,2}$")).ToArray();
        await Assert.That(malformed).IsEmpty();
        var types = lines.Where(line => line.StartsWith("T:", StringComparison.Ordinal)).Select(line => line.Split('\t')[0]).ToArray();
        await Assert.That(types.SequenceEqual(types.Order(StringComparer.Ordinal))).IsTrue();
        await Assert.That(types.Distinct().Count()).IsEqualTo(types.Length);
    }

    // The part of the 2026 API that the scripts below use.
    private const string Stubs = """
        namespace RevitModelMcp.Control { public class ScriptContext { public Autodesk.Revit.DB.Element Element => null; } }
        namespace Autodesk.Revit.DB
        {
            public class ElementId { public ElementId(long id) { } public long Value => 0; }
            public class Element { public ElementId Id => null; public string Name { get; set; } }
            public class Floor : Element { public object GetSlabShapeEditor() => null; }
            public class Document { public Element GetElement(ElementId id) => null; }
            public class Wall : Element { }
            public class Curve { public object Intersect(Curve curve, CurveIntersectResultOption option) => null; }
            public enum CurveIntersectResultOption { Simple }
            public class Invented { public static int Value => 0; }
        }
        namespace Autodesk.Revit.DB.Electrical { public class WireType : Element { public ElementId Insulation { get; set; } } }
        namespace Autodesk.Revit.DB.ExtensibleStorage { public class Entity { public T Get<T>(string name) => default; } }
        """;

    private static readonly Lazy<string[]> References = new(() =>
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(File.Exists).ToArray();
        if (!ScriptCompilerHost.Compile(Stubs, "ApiVersionStubs", "none", platform, null, out var assembly, out _, out var diagnostics, out _))
            throw new InvalidOperationException(string.Join("; ", diagnostics.Select(item => item.Message)));
        var path = Path.Combine(Path.GetTempPath(), "api-version-stubs-" + Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllBytes(path, assembly);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => File.Delete(path);
        return [.. platform, path];
    });

    private static CodeCompatibility Evaluate(string code, params int[] years) => EvaluateIn(2026, code, years);

    private static CodeCompatibility EvaluateIn(int runningYear, string code, params int[] years)
    {
        var source = "using Autodesk.Revit.DB; using Autodesk.Revit.DB.ExtensibleStorage; public static class Script { " +
            "public static object Execute(RevitModelMcp.Control.ScriptContext ctx) {\n#line 1 \"submitted.cs\"\n" + code + "\n#line default\n} }";
        var compiled = ScriptCompilerHost.Check(source, "McpCheck_Versions", References.Value, "RevitModelMcp.Control.ScriptContext",
            out var errors, out _, out _);
        return ApiCompatibility.Evaluate(years, runningYear, compiled, ScriptCompilerHost.FindRevitSymbols(source, References.Value),
            errors.Select(item => (item.Line, item.Id, item.Symbol, item.Receiver)));
    }

    private static (string, string, string)[] Levels(CodeCompatibility result) =>
        result.Years.Select(year => (year.Metadata, year.Compilation, year.Runtime)).ToArray();

    [Test]
    public async Task Evaluate_ReportsAMemberMissingInAnEarlierYear()
    {
        var result = Evaluate("var id = ctx.Element.Id;\nreturn id.Value + id.Value;", 2026, 2022);
        await Assert.That(result.Years.Select(year => year.Year).SequenceEqual([2022, 2026])).IsTrue();
        await Assert.That(Levels(result).SequenceEqual([("missing", "not_checked", "not_checked"), ("supported", "passed", "not_checked")])).IsTrue();
        var issue = result.Issues.Single();
        await Assert.That(issue.Symbol).IsEqualTo("P:Autodesk.Revit.DB.ElementId.Value");
        await Assert.That(issue.Line).IsEqualTo(2);
        await Assert.That(issue.ExistsIn!.SequenceEqual([2024, 2025, 2026, 2027])).IsTrue();
        await Assert.That(issue.MissingIn!.SequenceEqual([2022])).IsTrue();
        await Assert.That(issue.Unresolved).IsFalse();
    }

    [Test]
    public async Task Evaluate_ExplainsANameTheRunningYearNoLongerHas()
    {
        var result = Evaluate("return ctx.Element.Id.IntegerValue;", 2022, 2024, 2026);
        await Assert.That(Levels(result).SequenceEqual([("supported", "not_checked", "not_checked"),
            ("obsolete", "not_checked", "not_checked"), ("missing", "failed", "not_checked")])).IsTrue();
        var issue = result.Issues.Single();
        await Assert.That(issue.Unresolved).IsTrue();
        await Assert.That(issue.ReplacementHint!).Contains("ElementId.Value");
        await Assert.That(issue.ObsoleteIn!.SequenceEqual([2024])).IsTrue();
        await Assert.That(issue.MissingIn!.SequenceEqual([2026])).IsTrue();
    }

    [Test]
    public async Task Evaluate_ExplainsARemovedType()
    {
        var result = Evaluate("return BuiltInParameterGroup.PG_DATA;", 2023, 2026);
        await Assert.That(result.Years.Select(year => year.Metadata).SequenceEqual(["supported", "missing"])).IsTrue();
        await Assert.That(result.Issues.Single().Symbol).IsEqualTo("T:Autodesk.Revit.DB.BuiltInParameterGroup");
    }

    [Test]
    [Arguments("return ctx.Element.Id.Valeu;", true)]
    [Arguments("return missingVariable;", false)]
    [Arguments("return Invented.Value;", true)]
    public async Task Evaluate_NeverReportsUncheckedCodeAsSupported(string code, bool listed)
    {
        var result = Evaluate(code, 2022, 2026);
        await Assert.That(result.Years.All(year => year.Metadata == "unknown")).IsTrue();
        await Assert.That(result.Issues.Any(issue => issue.Unknown)).IsEqualTo(listed);
        await Assert.That(result.Issues.All(issue => issue.ExistsIn is null)).IsTrue();
    }

    [Test]
    [Arguments("Floor floor = null; return floor.GetSlabShapeEditor().AddPoint(null);", 2022, 2022, "missing")]
    [Arguments("Floor floor = null; return floor.GetSlabShapeEditor().AddPoint(null);", 2022, 2025, "unknown")]
    [Arguments("Floor floor = null; return floor.GetSlabShapeEditor()?.AddPoint(null);", 2022, 2025, "unknown")]
    [Arguments("return BuiltInParameterGroup.PG_TYPO;", 2026, 2023, "unknown")]
    [Arguments("return BuiltInParameterGroup.PG_DATA;", 2026, 2023, "supported")]
    [Arguments("BuiltInParameterGroup group = default; return group.PG_TYPO;", 2026, 2023, "unknown")]
    [Arguments("Document doc = null; return doc.GetElement(new ElementId(ctx.Element.Id.IntegerValue)).Name;", 2026, 2023, "supported")]
    [Arguments("Document doc = null; return doc.GetElement(BuiltInParameterGroup.PG_DATA).Typo;", 2026, 2023, "unknown")]
    [Arguments("dynamic element = ctx.Element; return element.Anything;", 2026, 2023, "unknown")]
    public async Task Evaluate_ChecksNamesTheCompilerSkippedAfterAnError(string code, int runningYear, int year, string expected)
    {
        await Assert.That(EvaluateIn(runningYear, code, year).Years.Single().Metadata).IsEqualTo(expected);
    }

    [Test]
    [Arguments("return nameof(Floor.GetSlabShapeEditor);", "missing")]
    [Arguments("return nameof(Document.GetElement);", "supported")]
    [Arguments("return nameof(string.Join) + nameof(Local); void Local() { }", "supported")]
    public async Task Evaluate_ChecksAMethodGroupInNameof(string code, string expected)
    {
        var result = Evaluate(code, 2022, 2026);
        await Assert.That(result.Years.Select(year => (year.Metadata, year.Compilation)).ToArray())
            .IsEquivalentTo(new[] { (expected, "not_checked"), ("supported", "passed") });
    }

    [Test]
    public async Task Evaluate_DoesNotCallAnotherSignatureSupported()
    {
        const string read = "return new Autodesk.Revit.DB.Electrical.WireType().Insulation;";
        var result = Evaluate("Autodesk.Revit.DB.Electrical.WireType wire = null; return wire.Insulation;", 2025, 2026, 2027);
        await Assert.That(result.Years.Select(year => year.Metadata).SequenceEqual(["unknown", "supported", "supported"])).IsTrue();
        await Assert.That(result.Issues.Single().SignatureChanges!.Count).IsEqualTo(2);
        await Assert.That(Evaluate(read + "\nvar id = ctx.Element.Id.Value;", 2022).Years.Single().Metadata).IsEqualTo("missing");
    }

    [Test]
    public async Task Evaluate_TellsWhenAnotherOverloadCanTakeTheCall()
    {
        var result = Evaluate("return new ElementId(5);", 2022);
        var issue = result.Issues.Single();
        await Assert.That(issue.Symbol).IsEqualTo("M:Autodesk.Revit.DB.ElementId.#ctor(System.Int64)");
        await Assert.That(issue.OtherOverloadsIn!.SequenceEqual([2022])).IsTrue();
    }

    [Test]
    public async Task Evaluate_AcceptsGenericInheritedAndStableMembers()
    {
        var result = Evaluate("Wall wall = null; wall.Name = \"x\"; return new Entity().Get<int>(wall.Name);", 2022, 2027);
        await Assert.That(result.Issues).IsEmpty();
        await Assert.That(result.CheckedSymbols).IsGreaterThan(3);
        await Assert.That(result.Years.All(year => year is { Metadata: "supported", Compilation: "not_checked" })).IsTrue();
    }

    [Test]
    public async Task Compatibility_IsSerializedOnlyWhenRequested()
    {
        static System.Text.Json.JsonElement Data(CodeCompatibility? compatibility) => System.Text.Json.JsonDocument.Parse(
            CommandResponseJsonSerializer.Serialize(CommandResponse<CompileCodeResult>.Ok("compile-code",
                new CompileCodeResult { Compatibility = compatibility }, 1))).RootElement.GetProperty("data");

        await Assert.That(Data(null).TryGetProperty("compatibility", out _)).IsFalse();
        var data = Data(Evaluate("return ctx.Element.Id.Value;", 2022)).GetProperty("compatibility");
        await Assert.That(data.GetProperty("years")[0].GetProperty("metadata").GetString()).IsEqualTo("missing");
        await Assert.That(data.GetProperty("issues")[0].GetProperty("missingIn")[0].GetInt32()).IsEqualTo(2022);
        await Assert.That(data.GetProperty("issues")[0].TryGetProperty("unknown", out _)).IsFalse();
    }

    [Test]
    public async Task Parse_CompileCode_ReadsTargetYears()
    {
        var parsed = ControlJobParser.Parse("""{"command":"compile-code","code":"return 1;","targetYears":[2026,2022]}""");
        await Assert.That(parsed.TargetYears!.SequenceEqual([2026, 2022])).IsTrue();
        await Assert.That(ControlJobParser.Parse("""{"command":"compile-code","code":"return 1;"}""").TargetYears).IsNull();
    }

    [Test]
    [Arguments("[]")]
    [Arguments("[2021]")]
    [Arguments("[2028]")]
    [Arguments("[2024,2024]")]
    public async Task Parse_CompileCode_RejectsInvalidTargetYears(string years)
    {
        var parsed = ControlJobParser.Parse("{\"command\":\"compile-code\",\"code\":\"return 1;\",\"targetYears\":" + years + "}");
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(parsed.Error!).Contains("2022");
    }
}
