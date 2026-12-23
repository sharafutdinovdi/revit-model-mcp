using System.Reflection;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ApiUsageTests
{
    private const string ScriptContextStub = """
        namespace RevitModelMcp.Control
        {
            public class ScriptContext
            {
                public Autodesk.Revit.ApplicationServices.Application Application => null;
                public Autodesk.Revit.UI.UIDocument UiDocument => null;
                public Autodesk.Revit.DB.Document Document => null;
                public double ToMm(double feet) => feet;
                public double FromMm(double millimeters) => millimeters;
            }
        }
        """;

    [Test]
    [Arguments(2022)]
    [Arguments(2027)]
    public async Task EveryExample_CompilesAgainstTheRevitApi(int year)
    {
        var references = RevitReferences.CompileReferences(year);
        if (!ScriptCompilerHost.Compile(ScriptContextStub, "UsageStub" + year, "none", references, null, out var stub, out _, out var diagnostics, out _))
            throw new InvalidOperationException(string.Join("; ", diagnostics.Select(item => item.Message)));
        var path = Path.Combine(Path.GetTempPath(), $"usage-stub-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(path, stub);
        try
        {
            var problems = new List<string>();
            var checkedExamples = 0;
            foreach (var rule in ApiUsage.All.Where(rule => rule.AppliesTo(year)))
                foreach (var example in rule.UsageExamples ?? [])
                {
                    checkedExamples++;
                    var compiled = ScriptCompilerHost.Check(CodeSource.BuildSource(example.Code), "UsageExample", [.. references, path],
                        "RevitModelMcp.Control.ScriptContext", out var errors, out var warnings, out _);
                    if (!compiled) problems.Add(rule.Members[0] + ": did not compile");
                    problems.AddRange(errors.Select(item => $"{rule.Members[0]} line {item.Line}: {item.Id} {item.Message}"));
                    problems.AddRange(warnings.Select(item => $"{rule.Members[0]} line {item.Line}: {item.Id} {item.Message}"));
                }
            await Assert.That(problems).IsEmpty();
            await Assert.That(checkedExamples).IsGreaterThanOrEqualTo(10);
        }
        finally { File.Delete(path); }
    }

    [Test]
    [Arguments(2022)]
    [Arguments(2027)]
    public async Task EveryRule_NamesRealMembersAndKnownValues(int year)
    {
        var types = RevitReferences.Load(year).SelectMany(assembly => ApiAssemblyIndex.For(assembly).Types).ToLookup(type => type.Name);
        var unknown = ApiUsage.All.Where(rule => rule.AppliesTo(year)).SelectMany(rule => rule.Members.Select(member => (Rule: rule, Name: member)))
            .Where(item =>
            {
                var parts = item.Name.Split('.');
                return !types[parts[0]].Any(type => parts.Length == 1 || type.GetMember(parts[1]).Any(member =>
                    ApiUsage.ForMember(type, member, year) is { } found && (item.Rule.ParameterType is null || ReferenceEquals(found, item.Rule))));
            }).Select(item => item.Name).ToList();
        await Assert.That(unknown).IsEmpty();
        await Assert.That(ApiUsage.All.SelectMany(rule => rule.TransactionRequirements ?? [])
            .Except(["required", "forbidden", "optional", "subtransaction_ok"])).IsEmpty();
        await Assert.That(ApiUsage.All.SelectMany(rule => rule.UsageExamples ?? []).Select(example => example.Transaction)
            .Except(["auto", "group", "read"])).IsEmpty();
    }

    [Test]
    [Arguments("IFCExportOptions", "required")]
    [Arguments("DWGExportOptions", null)]
    [Arguments("STLExportOptions", null)]
    public async Task ExportRules_DependOnTheOverload(string options, string? expected)
    {
        var document = RevitReferences.Load(2027)[0].GetType("Autodesk.Revit.DB.Document")!;
        var export = document.GetMember("Export").Cast<MethodInfo>().First(method => method.GetParameters().Any(item => item.ParameterType.Name == options));
        await Assert.That(ApiUsage.ForMember(document, export, 2027)?.TransactionRequirements?.Single()).IsEqualTo(expected);
    }
}
