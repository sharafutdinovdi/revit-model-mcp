using RevitModelMcp.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class GotchaAnalyzerTests
{
    private const string Stubs = """
        namespace Autodesk.Revit.DB
        {
            public class ElementId { public int IntegerValue => 1; }
            public class Element { public Parameter LookupParameter(string name) => null; }
            public class Parameter { public bool Set(double v) => true; public bool Set(string v) => true; public double AsDouble() => 1; }
            public static class UnitUtils { public static double ConvertToInternalUnits(double v, string unit) => v; }
            public class FamilyManager { public void Set(string name, int v) { } }
            public class Document
            {
                public void Regenerate() { }
                public void Delete(ElementId id) { }
                public bool LoadFamily(string path) => true;
                public object NewFamilyInstance(int x) => null;
                public void Activate() { }
            }
            public class DefinitionBindingMap { public bool ReInsert(int a) => true; }
            public class FilteredElementCollector { public FilteredElementCollector(Document d) { } }
        }
        namespace Autodesk.Revit.UI
        {
            public class UIApplication { public void PostCommand(int id) { } public bool CanPostCommand(int id) => true; }
        }
        namespace My
        {
            public class Mailer { public void PostCommand(int id) { } }
            public class CustomMap { public bool Set(double v) => true; }
            public class Context { public double FromMm(double v) => v; }
            public class CustomManager { public void Set(string name, int v) { } }
            public class CustomFactory { public object NewFamilyInstance(int x) => null; }
            public class Picker { public void Select(System.Action<int> action) { } }
        }
        """;

    private static string[] References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(File.Exists).ToArray();

    private static (int Line, string RuleId)[] Analyze(string body, int year = 2025, string transaction = "none")
    {
        var source = "using System.Linq; using Autodesk.Revit.DB;\n" + Stubs + "\npublic static class Script { public static void Run(Document doc, Parameter p, Element e, My.CustomMap map, DefinitionBindingMap bindings, ElementId id)\n{\n" + body + "\n}\n}";
        return ScriptCompilerHost.AnalyzeGotchas(source, transaction, year, References())
            .Select(item => (item.Line, item.RuleId)).ToArray();
    }

    private static int BodyLine(int offset) => 4 + offset + Stubs.Split('\n').Length - 0;

    private static string[] Ids(string body, int year = 2025, string transaction = "none") =>
        Analyze(body, year, transaction).Select(item => item.RuleId).ToArray();

    [Test]
    public async Task ParameterSetDoubleFiresWithLine()
    {
        var found = Analyze("var x = 1;\np.Set(1.5);").Where(item => item.RuleId == "parameter-internal-units").ToArray();
        await Assert.That(found.Length).IsEqualTo(1);
        await Assert.That(found[0].Line).IsEqualTo(BodyLine(1));
    }

    [Test]
    [Arguments("map.Set(1.5);")]
    [Arguments("p.Set(\"text\");")]
    public async Task ParameterUnitsDoesNotFireOnOtherOverloads(string body) =>
        await Assert.That(Ids(body).Contains("parameter-internal-units")).IsFalse();

    [Test]
    [Arguments("p.Set(1.5);", true)]
    [Arguments("p.Set(-1.5);", true)]
    [Arguments("p.Set(3000);", true)]
    [Arguments("const double width = 3000; p.Set(width);", true)]
    [Arguments("p.Set(0.0);", false)]
    [Arguments("p.Set(0);", false)]
    [Arguments("p.Set(UnitUtils.ConvertToInternalUnits(3000, \"mm\"));", false)]
    [Arguments("var ctx = new My.Context(); p.Set(ctx.FromMm(3000));", false)]
    [Arguments("p.Set(p.AsDouble());", false)]
    public async Task ParameterUnitsFiresOnlyOnNonZeroConstants(string body, bool expected) =>
        await Assert.That(Ids(body).Contains("parameter-internal-units")).IsEqualTo(expected);

    [Test]
    public async Task CustomTypesWithRevitMemberNamesDoNotFire()
    {
        const string body = "var mgr = new My.CustomManager(); mgr.Set(\"a\", 1);\nvar factory = new My.CustomFactory(); factory.NewFamilyInstance(1);";
        await Assert.That(Ids(body)).IsEmpty();
        await Assert.That(Ids("var fm = new FamilyManager(); fm.Set(\"a\", 1);").Contains("family-manager-current-type")).IsTrue();
    }

    [Test]
    [Arguments("new System.Collections.Generic.List<int> { 1 }.ForEach(n => { BODY; });", true)]
    [Arguments("System.Array.ForEach(new[] { 1 }, n => { BODY; });", true)]
    [Arguments("System.Linq.Enumerable.Select(new[] { 1 }, n => { BODY; return n; });", true)]
    [Arguments("new[] { 1 }.Select(n => { BODY; return n; });", true)]
    [Arguments("new[] { 1 }.Select(n => { BODY; return n.Missing; });", true)]
    [Arguments("new My.Picker().Select(n => { BODY; });", false)]
    [Arguments("System.Threading.Tasks.Task.Run(() => { BODY; });", false)]
    public async Task SequenceLambdasCountAsLoops(string template, bool expected)
    {
        await Assert.That(Ids(template.Replace("BODY", "doc.Regenerate()")).Contains("regenerate-in-loop")).IsEqualTo(expected);
        await Assert.That(Ids(template.Replace("BODY", "var c = new FilteredElementCollector(doc)")).Contains("collector-in-loop")).IsEqualTo(expected);
    }

    [Test]
    [Arguments("for (var i = 0; i < 3; i++) { var c = new FilteredElementCollector(doc); }")]
    [Arguments("foreach (var n in new[] { 1, 2 }) { var c = new FilteredElementCollector(doc); }")]
    [Arguments("var k = 0; while (k++ < 3) { var c = new FilteredElementCollector(doc); }")]
    public async Task CollectorInLoopFires(string body) =>
        await Assert.That(Ids(body).Contains("collector-in-loop")).IsTrue();

    [Test]
    [Arguments("var c = new FilteredElementCollector(doc);")]
    [Arguments("var c = new FilteredElementCollector(doc); for (var i = 0; i < 3; i++) { }")]
    [Arguments("System.Action a = () => { var c = new FilteredElementCollector(doc); }; for (var i = 0; i < 3; i++) { }")]
    public async Task CollectorOutsideLoopDoesNotFire(string body) =>
        await Assert.That(Ids(body).Contains("collector-in-loop")).IsFalse();

    [Test]
    [Arguments("for (var i = 0; i < 3; i++) { doc.Regenerate(); }")]
    [Arguments("foreach (var n in new[] { 1 }) { doc.Regenerate(); }")]
    [Arguments("var k = 0; do { doc.Regenerate(); } while (k++ < 2);")]
    public async Task RegenerateInLoopFires(string body) =>
        await Assert.That(Ids(body).Contains("regenerate-in-loop")).IsTrue();

    [Test]
    public async Task RegenerateOutsideLoopDoesNotFire() =>
        await Assert.That(Ids("for (var i = 0; i < 3; i++) { }\ndoc.Regenerate();").Contains("regenerate-in-loop")).IsFalse();

    [Test]
    [Arguments(2024, true)]
    [Arguments(2026, true)]
    [Arguments(2023, false)]
    public async Task ElementIdIntegerValueDependsOnYear(int year, bool expected) =>
        await Assert.That(Ids("var v = id.IntegerValue;", year).Contains("element-id-integer-value")).IsEqualTo(expected);

    [Test]
    public async Task DeleteAndReInsertAndLookupParameterFire()
    {
        var ids = Ids("doc.Delete(id);\nbindings.ReInsert(1);\ne.LookupParameter(\"x\");");
        await Assert.That(ids.Contains("delete-cascade")).IsTrue();
        await Assert.That(ids.Contains("binding-reinsert")).IsTrue();
        await Assert.That(ids.Contains("lookup-parameter-name")).IsTrue();
    }

    [Test]
    public async Task UnrelatedMembersDoNotFire()
    {
        var ids = Ids("var s = System.IO.Path.GetTempPath(); System.IO.File.Delete(s); var l = new System.Collections.Generic.List<int>(); l.Remove(1);");
        await Assert.That(ids.Length).IsEqualTo(0);
    }

    [Test]
    public async Task DocumentIoFiresOnlyInAutoTransactionMode()
    {
        await Assert.That(Ids("doc.LoadFamily(\"a.rfa\");", 2025, "auto").Contains("document-io-in-transaction")).IsTrue();
        await Assert.That(Ids("doc.LoadFamily(\"a.rfa\");", 2025, "none").Contains("document-io-in-transaction")).IsFalse();
    }

    [Test]
    public async Task SymbolActivateRuleHonorsUnlessCondition()
    {
        await Assert.That(Ids("doc.NewFamilyInstance(1);").Contains("symbol-activate")).IsTrue();
        await Assert.That(Ids("doc.Activate(); doc.NewFamilyInstance(1);").Contains("symbol-activate")).IsFalse();
    }

    [Test]
    [Arguments("new Autodesk.Revit.UI.UIApplication().PostCommand(1);", true)]
    [Arguments("var app = new Autodesk.Revit.UI.UIApplication(); app?.PostCommand(1);", true)]
    [Arguments("System.Action<int> post = new Autodesk.Revit.UI.UIApplication().PostCommand; post(1);", true)]
    [Arguments("new Autodesk.Revit.UI.UIApplication().CanPostCommand(1);", false)]
    [Arguments("new My.Mailer().PostCommand(1);", false)]
    public async Task PostCommandFiresForCallsAndDelegates(string body, bool expected) =>
        await Assert.That(Ids(body).Contains("post-command-deferred")).IsEqualTo(expected);

    [Test]
    public async Task FindingsAreDeduplicatedPerRuleAndLine()
    {
        var found = Analyze("for (var i = 0; i < 3; i++) { doc.Regenerate(); doc.Regenerate(); }")
            .Where(item => item.RuleId == "regenerate-in-loop").ToArray();
        await Assert.That(found.Length).IsEqualTo(1);
    }
}
