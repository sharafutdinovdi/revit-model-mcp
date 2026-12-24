using System.Reflection;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control
{
    public sealed class ApiLookupTests
    {
        private static readonly Assembly[] Assemblies = [typeof(ApiLookup).Assembly, typeof(List<>).Assembly];

        [Test]
        [Arguments("System.DayOfWeek", "enum")]
        [Arguments("System.DateTime", "struct")]
        [Arguments("System.IDisposable", "interface")]
        public async Task TypeKind_DescribesPublicTypes(string query, string kind)
        {
            var result = Lookup(new ApiLookupRequest(query, "type"));
            await Assert.That(result.Types.Single().Kind).IsEqualTo(kind);
        }

        [Test]
        public async Task ExactType_UsesFullNameAndReportsAssemblyVersions()
        {
            var result = Lookup(new ApiLookupRequest(typeof(ApiLookup).FullName!, "type"));
            await Assert.That(result.Types.Single().FullName).IsEqualTo(typeof(ApiLookup).FullName);
            await Assert.That(result.Types.Single().Kind).IsEqualTo("class");
            await Assert.That(result.AssemblyVersions.Select(item => item.Name).ToArray())
                .IsEquivalentTo(Assemblies.Select(assembly => assembly.GetName().Name).ToArray());
            await Assert.That(result.AssemblyVersions.All(item => Version.TryParse(item.Version, out _))).IsTrue();
            await Assert.That(result.Members.Count).IsEqualTo(0);
        }

        [Test]
        public async Task SimpleName_IsCaseInsensitiveAndAmbiguityRequiresFullName()
        {
            var assembly = new FakeAssembly([typeof(Autodesk.Revit.Lookup.Sample)]);
            var simple = ApiLookup.Lookup([assembly], new ApiLookupRequest("sAmPlE", "type"), _ => null);
            await Assert.That(simple.Types.Single().FullName).IsEqualTo(typeof(Autodesk.Revit.Lookup.Sample).FullName);
            var ambiguousAssembly = new FakeAssembly([typeof(Autodesk.Revit.Lookup.Sample), typeof(Autodesk.Revit.Other.Sample)]);
            var ambiguous = ApiLookup.Lookup([ambiguousAssembly], new ApiLookupRequest("Sample"), _ => null);
            await Assert.That(ambiguous.Candidates.ToArray()).IsEquivalentTo(new[]
            {
                typeof(Autodesk.Revit.Lookup.Sample).FullName!, typeof(Autodesk.Revit.Other.Sample).FullName!
            });
            await Assert.That(ambiguous.Types.Count + ambiguous.Members.Count).IsEqualTo(0);
            var exact = ApiLookup.Lookup([ambiguousAssembly], new ApiLookupRequest(typeof(Autodesk.Revit.Lookup.Sample).FullName!, "type"), _ => null);
            await Assert.That(exact.Types.Count).IsEqualTo(1);
        }

        [Test]
        public async Task Members_DescribeGenericMethodsAndOptionalParametersWithoutInvokingCode()
        {
            var generic = Lookup(new ApiLookupRequest("System.Collections.Generic.List`1.ConvertAll", "member"));
            var method = generic.Members.Single();
            await Assert.That(method.Signature).IsEqualTo("public List<TOutput> ConvertAll<TOutput>(Converter<T, TOutput> converter)");
            await Assert.That(method.ReturnType).IsEqualTo("List<TOutput>");
            var fixture = Fixture(new ApiLookupRequest("Sample", "member", 100));
            var optional = fixture.Members.Single(member => member.Name == "Convert");
            await Assert.That(optional.Signature).IsEqualTo("public static TResult Convert<TResult>(string text, int count = 1)");
            await Assert.That(optional.Parameters[1].IsOptional).IsTrue();
            await Assert.That(optional.IsStatic).IsTrue();
            await Assert.That(fixture.Members.Any(member => member.Name == "Explodes" && member.Signature == "public string Explodes { get; }")).IsTrue();
            await Assert.That(fixture.Members.Any(member => member.Name.StartsWith("get_", StringComparison.Ordinal))).IsFalse();
            await Assert.That(fixture.Members.Any(member => member.Name == "Hidden")).IsFalse();
            await Assert.That(fixture.Members.Any(member => member.MemberKind == "constructor")).IsTrue();
            await Assert.That(fixture.Members.Any(member => member.MemberKind == "event")).IsTrue();
            await Assert.That(fixture.Members.Any(member => member.MemberKind == "field")).IsTrue();
        }

        [Test]
        public async Task ObsoleteAndInherited_FiltersApplyToPublicMetadata()
        {
            var included = Fixture(new ApiLookupRequest("Sample", "member", 100, true));
            var old = included.Members.Single(member => member.Name == "Old");
            await Assert.That(old.IsObsolete).IsTrue();
            await Assert.That(old.ObsoleteMessage).IsEqualTo("Use Current.");
            await Assert.That(included.Members.Any(member => member.Name == "ToString")).IsTrue();
            var declared = Fixture(new ApiLookupRequest("Sample", "member", 100, false, false));
            await Assert.That(declared.Members.Any(member => member.Name is "Old" or "ToString")).IsFalse();
            var oldType = Fixture(new ApiLookupRequest("OldSample", "type"));
            await Assert.That(oldType.Types.Single().IsObsolete).IsTrue();
            var filteredType = Fixture(new ApiLookupRequest("OldSample", "type", IncludeObsolete: false));
            await Assert.That(filteredType.Types.Count).IsEqualTo(0);
        }

        [Test]
        public async Task Search_LimitsCombinedResultsAndMarksTruncation()
        {
            var limited = Lookup(new ApiLookupRequest("Command", Limit: 1));
            await Assert.That(limited.Types.Count + limited.Members.Count).IsEqualTo(1);
            await Assert.That(limited.Truncated).IsTrue();
            var member = Lookup(new ApiLookupRequest("RedactPaths", "member"));
            await Assert.That(member.Members.Any(item => item.Name == "RedactPaths")).IsTrue();
            var absent = Lookup(new ApiLookupRequest("NoSuchApiTypeOrMember"));
            await Assert.That(absent.Types.Count + absent.Members.Count).IsEqualTo(0);
            await Assert.That(absent.Truncated).IsFalse();
        }

        [Test]
        [Arguments("ScriptContext")]
        [Arguments("sCrIpTcOnTeXt")]
        [Arguments("RevitModelMcp.LookupFixtures.ScriptContext")]
        public async Task ExtraTypes_ResolveSimpleAndFullNamesWithoutLoadingTheirAssembly(string query)
        {
            var result = ApiLookup.Lookup([], new ApiLookupRequest(query, "type"),
                _ => throw new InvalidOperationException("Extra type assemblies must not load XML documentation."),
                [typeof(LookupFixtures.ScriptContext)]);
            await Assert.That(result.Types.Single().FullName).IsEqualTo(typeof(LookupFixtures.ScriptContext).FullName);
            await Assert.That(result.Types.Single().Kind).IsEqualTo("class");
            await Assert.That(result.Types.Single().Summary).IsNull();
            await Assert.That(result.Members.Count).IsEqualTo(0);
            await Assert.That(result.AssemblyVersions.Count).IsEqualTo(0);
            await Assert.That(result.SkippedCount).IsEqualTo(0);
        }

        [Test]
        [Arguments("ScriptContext.Document", "member")]
        [Arguments("ScriptContext.Document", "search")]
        [Arguments("RevitModelMcp.LookupFixtures.ScriptContext.Document", "member")]
        public async Task ExtraMembers_ResolveQualifiedNames(string query, string kind)
        {
            var result = ApiLookup.Lookup([], new ApiLookupRequest(query, kind), _ => null,
                [typeof(LookupFixtures.ScriptContext)]);
            await Assert.That(result.Members.Select(member => member.Name).ToArray())
                .IsEquivalentTo(new[] { "Document", "UiDocument" });
            var member = result.Members.Single(item => item.Name == "Document");
            await Assert.That(member.Name).IsEqualTo("Document");
            await Assert.That(member.DeclaringType).IsEqualTo(typeof(LookupFixtures.ScriptContext).FullName);
            await Assert.That(member.Signature).IsEqualTo("public string Document { get; }");
            await Assert.That(member.Summary).IsNull();
            await Assert.That(result.SkippedCount).IsEqualTo(0);
        }

        [Test]
        public async Task ExtraTypes_SearchReturnsOnlyPublicMembersOfSelectedVisibleTypes()
        {
            var result = ApiLookup.Lookup([], new ApiLookupRequest("ScriptContext", Limit: 100), _ => null,
                [typeof(LookupFixtures.ScriptContext), typeof(LookupFixtures.HiddenContext)]);
            await Assert.That(result.Types.Single().FullName).IsEqualTo(typeof(LookupFixtures.ScriptContext).FullName);
            await Assert.That(result.Members.Select(member => member.Name).ToArray())
                .IsEquivalentTo(new[] { "Document", "UiDocument", "Log", "CancellationRequested", "ThrowIfCancellationRequested" });
            await Assert.That(result.Members.Single(member => member.Name == "UiDocument").Signature)
                .IsEqualTo("public string UiDocument { get; }");
            var hidden = ApiLookup.Lookup([], new ApiLookupRequest(typeof(LookupFixtures.HiddenContext).FullName!, "type"),
                _ => null, [typeof(LookupFixtures.HiddenContext)]);
            await Assert.That(hidden.Types.Count).IsEqualTo(0);
            var unrelated = ApiLookup.Lookup([], new ApiLookupRequest(typeof(LookupFixtures.UnrelatedContext).FullName!, "type"),
                _ => null, [typeof(LookupFixtures.ScriptContext)]);
            await Assert.That(unrelated.Types.Count).IsEqualTo(0);
        }

        [Test]
        public async Task ExtraTypes_DoNotDuplicateAssemblyTypesOrAddAssemblyDiagnostics()
        {
            var assembly = new FakeAssembly([typeof(LookupFixtures.ScriptContext)]);
            var result = ApiLookup.Lookup([assembly], new ApiLookupRequest("ScriptContext", Limit: 100), _ => null,
                [typeof(LookupFixtures.ScriptContext), typeof(LookupFixtures.ScriptContext)]);
            await Assert.That(result.Types.Count).IsEqualTo(1);
            await Assert.That(result.Members.Count).IsEqualTo(5);
            await Assert.That(result.AssemblyVersions.Single().Name).IsEqualTo("LookupFixture");
            await Assert.That(result.SkippedCount).IsEqualTo(1);
            await Assert.That(result.Skipped.Single().What).IsEqualTo("LookupFixture");
        }

        [Test]
        public async Task XmlSummaries_ArePlainFirstSentencesAndCachedPerAssembly()
        {
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(typeof(ApiLookup).Assembly.Location));
            var path = Path.Combine(Path.GetTempPath(), $"api-lookup-{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(path, """
                    <doc><members>
                    <member name="T:RevitModelMcp.Core.Control.ApiLookup"><summary>
                    Read <c>public</c> metadata. More text.
                    </summary></member>
                    <member name="M:RevitModelMcp.Core.Control.ApiLookup.Lookup(System.Collections.Generic.IReadOnlyList{System.Reflection.Assembly},RevitModelMcp.Core.Control.ApiLookupRequest,System.Func{System.Reflection.Assembly,System.String},System.Collections.Generic.IReadOnlyList{System.Type})"><summary>Look up <see cref="T:System.String"/> names. Another sentence.</summary></member>
                    <member name="T:RevitModelMcp.Core.Control.ApiLookupRequest"><summary>
                    """ + new string('x', 400) + "</summary></member></members></doc>");
                var result = ApiLookup.Lookup([assembly], new ApiLookupRequest(typeof(ApiLookup).FullName!, Limit: 100), _ => path);
                await Assert.That(result.Types.Single().Summary).IsEqualTo("Read public metadata.");
                await Assert.That(result.Members.Single(member => member.Name == "Lookup").Summary).IsEqualTo("Look up System.String names.");
                File.WriteAllText(path, "invalid XML after the first read");
                var cached = ApiLookup.Lookup([assembly], new ApiLookupRequest(typeof(ApiLookupRequest).FullName!, "type"), _ => path);
                await Assert.That(cached.Types.Single().Summary!.Length).IsEqualTo(300);
                await Assert.That(cached.SkippedCount).IsEqualTo(0);
            }
            finally { File.Delete(path); }
        }

        [Test]
        public async Task MissingXml_ReturnsNullSummaryAndOneDiagnosticPerAssembly()
        {
            var result = Lookup(new ApiLookupRequest(typeof(ApiLookup).FullName!, "type"));
            await Assert.That(result.Types.Single().Summary).IsNull();
            await Assert.That(result.SkippedCount).IsEqualTo(2);
            await Assert.That(result.Skipped[0].Reason).IsEqualTo("XML documentation not found next to RevitModelMcp.Core");
        }

        [Test]
        public async Task LoadFailure_KeepsLoadedTypesAndCountsEachMissingType()
        {
            var assembly = new FakeAssembly([typeof(ApiLookup), null, null], true);
            var result = ApiLookup.Lookup([assembly], new ApiLookupRequest(typeof(ApiLookup).FullName!, "type"), _ => null);
            await Assert.That(result.Types.Single().FullName).IsEqualTo(typeof(ApiLookup).FullName);
            await Assert.That(result.Skipped.Count(item => item.Reason == "A type could not be loaded.")).IsEqualTo(2);
            await Assert.That(result.SkippedCount).IsEqualTo(3);
        }

        private static readonly (string Query, string Expected)[] BenchmarkQueries =
        [
            ("create wall", "Wall.Create"),
            ("walls", "Wall"),
            ("get all walls in the active view", "Wall"),
            ("categories", "Category"),
            ("parameters", "Parameter"),
            ("element parameters", "Element.LookupParameter"),
            ("new family instance", "ItemFactoryBase.NewFamilyInstance"),
            ("place a family instance", "ItemFactoryBase.NewFamilyInstance"),
            ("add level", "Level.Create"),
            ("lvl elevation", "Level.Elevation"),
            ("bbox", "BoundingBoxXYZ"),
            ("bounding box of element", "Element.get_BoundingBox"),
            ("start transaction", "Transaction.Start"),
            ("tx commit", "Transaction.Commit"),
            ("delete elements", "Document.Delete"),
            ("doc regenerate", "Document.Regenerate"),
            ("load family into the project", "Document.LoadFamily"),
            ("family manager set parameter", "FamilyManager.Set"),
            ("reinsert binding", "BindingMap.ReInsert"),
            ("vary between groups", "InternalDefinition.SetAllowVaryBetweenGroups"),
            ("move element", "ElementTransformUtils.MoveElement"),
            ("rotate elements", "ElementTransformUtils.RotateElement"),
            ("convert to internal units", "UnitUtils.ConvertToInternalUnits"),
            ("selection element ids", "Selection.GetElementIds"),
            ("elem cat", "Element.Category"),
            ("param as string", "Parameter.AsString"),
            ("filtered element collector of class", "FilteredElementCollector.OfClass"),
            ("views scale", "View.Scale"),
            ("activate symbol", "FamilySymbol.Activate"),
            ("element id value", "ElementId.Value")
        ];

        [Test]
        public async Task Benchmark_NaturalLanguageQueriesFindTheTargetInTopFive()
        {
            var misses = BenchmarkQueries.Where(item => !TopNames(Bench(new ApiLookupRequest(item.Query, Limit: 5))).Contains(item.Expected))
                .Select(item => item.Query).ToList();
            var hitRate = (BenchmarkQueries.Length - misses.Count) / (double)BenchmarkQueries.Length;
            await Assert.That(BenchmarkQueries.Length).IsGreaterThanOrEqualTo(20);
            await Assert.That(hitRate).IsGreaterThanOrEqualTo(0.9).Because("missed: " + string.Join(", ", misses));
        }

        [Test]
        [Arguments("create wall", "new wall", "Wall.Create")]
        [Arguments("walls", "wall", "Wall")]
        [Arguments("get all categories", "categories", "Category")]
        public async Task Search_SynonymsPluralsAndFillerWordsRankTheSameTargetFirst(string first, string second, string expected)
        {
            await Assert.That(TopNames(Bench(new ApiLookupRequest(first, Limit: 1))).Single()).IsEqualTo(expected);
            await Assert.That(TopNames(Bench(new ApiLookupRequest(second, Limit: 5)))).Contains(expected);
        }

        [Test]
        public async Task Search_FullCoverageRanksAboveFallbackAndOneMissingWordStillReturnsResults()
        {
            var full = Bench(new ApiLookupRequest("create wall"));
            await Assert.That(TopNames(full)).IsEquivalentTo(new[] { "Wall.Create" });
            var partial = Bench(new ApiLookupRequest("wall frobnicate"));
            await Assert.That(partial.Total).IsGreaterThan(0);
            await Assert.That(partial.NearMatches).IsNull();
            await Assert.That(TopNames(Bench(new ApiLookupRequest("wall frobnicate", Limit: 1))).Single()).IsEqualTo("Wall");
        }

        [Test]
        public async Task SingleWordExactType_StaysFirstAndAddsRelatedHelpers()
        {
            var result = Bench(new ApiLookupRequest("wall", Limit: 100));
            await Assert.That(result.Types[0].FullName).IsEqualTo(typeof(Autodesk.Revit.Bench.Wall).FullName);
            await Assert.That(result.Types.Select(type => type.FullName)).Contains(typeof(Autodesk.Revit.Bench.WallType).FullName!);
            await Assert.That(result.Members.Any(member => member.Name == "Create" && member.DeclaringType == typeof(Autodesk.Revit.Bench.Wall).FullName)).IsTrue();
            var qualified = Bench(new ApiLookupRequest(typeof(Autodesk.Revit.Bench.Wall).FullName!, "type"));
            await Assert.That(qualified.Types.Single().FullName).IsEqualTo(typeof(Autodesk.Revit.Bench.Wall).FullName);
        }

        [Test]
        public async Task Miss_ReturnsAtMostFiveCompactNearMatchesSmallerThanAHit()
        {
            var miss = Bench(new ApiLookupRequest("Wall.Frobnicate", "member"));
            await Assert.That(miss.Types.Count + miss.Members.Count).IsEqualTo(0);
            await Assert.That(miss.Total).IsEqualTo(0);
            await Assert.That(miss.NearMatches!.Count).IsBetween(1, 5);
            await Assert.That(miss.NearMatches.All(item => item.Name.Length > 0 && item.Kind.Length > 0)).IsTrue();
            var hit = Bench(new ApiLookupRequest("wall"));
            await Assert.That(hit.NearMatches).IsNull();
            var missJson = CommandResponseJsonSerializer.Serialize(CommandResponse<ApiLookupResult>.Ok("api-lookup", miss, 1));
            var hitJson = CommandResponseJsonSerializer.Serialize(CommandResponse<ApiLookupResult>.Ok("api-lookup", hit, 1));
            await Assert.That(missJson).Contains("\"nearMatches\"");
            await Assert.That(hitJson).DoesNotContain("\"nearMatches\"");
            await Assert.That(missJson.Length).IsLessThan(hitJson.Length);
        }

        [Test]
        public async Task Pagination_OffsetAndLimitWalkTheSameRankedList()
        {
            var all = Bench(new ApiLookupRequest("element", Limit: 100));
            await Assert.That(all.Total).IsGreaterThan(6);
            var first = Bench(new ApiLookupRequest("element", Limit: 3));
            var second = Bench(new ApiLookupRequest("element", Limit: 3, Offset: 3));
            await Assert.That(first.Total).IsEqualTo(all.Total);
            await Assert.That(first.Offset).IsEqualTo(0);
            await Assert.That(first.Limit).IsEqualTo(3);
            await Assert.That(first.NextOffset).IsEqualTo(3);
            await Assert.That(first.Truncated).IsTrue();
            await Assert.That(second.Offset).IsEqualTo(3);
            await Assert.That(second.NextOffset).IsEqualTo(6);
            var six = Bench(new ApiLookupRequest("element", Limit: 6));
            await Assert.That(TopNames(first).Concat(TopNames(second)).OrderBy(name => name, StringComparer.Ordinal))
                .IsEquivalentTo(TopNames(six).OrderBy(name => name, StringComparer.Ordinal));
            var last = Bench(new ApiLookupRequest("element", Limit: 3, Offset: all.Total - 1));
            await Assert.That(last.Types.Count + last.Members.Count).IsEqualTo(1);
            await Assert.That(last.NextOffset).IsNull();
            await Assert.That(last.Truncated).IsFalse();
            var json = CommandResponseJsonSerializer.Serialize(CommandResponse<ApiLookupResult>.Ok("api-lookup", first, 1));
            await Assert.That(json).Contains("\"nextOffset\":3");
            await Assert.That(json).Contains($"\"total\":{all.Total}");
            await Assert.That(() => Bench(new ApiLookupRequest("element", Offset: -1))).Throws<ArgumentOutOfRangeException>();
        }

        [Test]
        public async Task Pagination_OffsetNearIntMaxDoesNotOverflow()
        {
            var result = Bench(new ApiLookupRequest("element", Limit: 5, Offset: int.MaxValue - 1));
            await Assert.That(result.Truncated).IsFalse();
            await Assert.That(result.NextOffset).IsNull();
        }

        [Test]
        public async Task Gotchas_AttachToMatchingMembersOnlyAndRespectRevitYear()
        {
            var reinsert = Bench(new ApiLookupRequest(typeof(Autodesk.Revit.Bench.BindingMap).FullName!, "member"));
            await Assert.That(reinsert.Members.Single(member => member.Name == "ReInsert").Gotchas!.Single().RuleId).IsEqualTo("binding-reinsert");
            await Assert.That(reinsert.Members.Single(member => member.Name == "Insert").Gotchas).IsNull();
            var plain = CommandResponseJsonSerializer.Serialize(CommandResponse<ApiLookupResult>.Ok("api-lookup", Bench(new ApiLookupRequest("create wall")), 1));
            await Assert.That(plain).DoesNotContain("gotchas");
            var request = new ApiLookupRequest(typeof(Autodesk.Revit.Bench.ElementId).FullName + ".IntegerValue", "member");
            var old = ApiLookup.Lookup([new FakeAssembly(BenchTypes)], request with { RevitYear = 2023 }, _ => null);
            await Assert.That(old.Members.Single().Gotchas).IsNull();
            var current = ApiLookup.Lookup([new FakeAssembly(BenchTypes)], request with { RevitYear = 2024 }, _ => null);
            await Assert.That(current.Members.Single().Gotchas!.Single().RuleId).IsEqualTo("element-id-integer-value");
        }

        [Test]
        public async Task BuiltInFailuresRankLastUnlessAskedFor()
        {
            Type[] types = typeof(Autodesk.Revit.FailureBench.Wall).Assembly.GetTypes()
                .Where(type => type.Namespace == "Autodesk.Revit.FailureBench").ToArray();
            ApiLookupResult Run(string query) => ApiLookup.Lookup([new FakeAssembly(types)], new ApiLookupRequest(query, "search", 5), _ => null);

            var plain = TopNames(Run("new wall"));
            await Assert.That(plain.First()).IsEqualTo("Wall.Create");
            var failures = TopNames(Run("wall failure"));
            await Assert.That(failures.Any(name => name.StartsWith("BuiltInFailures+WallFailures", StringComparison.Ordinal))).IsTrue();
            await Assert.That(failures.First().StartsWith("BuiltInFailures+WallFailures", StringComparison.Ordinal)).IsTrue();
        }

        private static readonly Type[] BenchTypes = typeof(Autodesk.Revit.Bench.Element).Assembly.GetTypes()
            .Where(type => type.Namespace == "Autodesk.Revit.Bench").ToArray();

        private static ApiLookupResult Bench(ApiLookupRequest request) =>
            ApiLookup.Lookup([new FakeAssembly(BenchTypes)], request with { RevitYear = 2026 }, _ => null);

        private static List<string> TopNames(ApiLookupResult result) => result.Types.Select(type => type.FullName.Split('.').Last())
            .Concat(result.Members.Select(member => member.DeclaringType.Split('.').Last() + "." + member.Name)).ToList();

        private static ApiLookupResult Lookup(ApiLookupRequest request) => ApiLookup.Lookup(Assemblies, request, _ => null);

#pragma warning disable CS0618
        private static ApiLookupResult Fixture(ApiLookupRequest request) => ApiLookup.Lookup(
            [new FakeAssembly([typeof(Autodesk.Revit.Lookup.Sample), typeof(Autodesk.Revit.Lookup.OldSample)])], request, _ => null);
#pragma warning restore CS0618

        private sealed class FakeAssembly(Type?[] types, bool fail = false) : Assembly
        {
            public override AssemblyName GetName() => new("LookupFixture, Version=1.0.0.0");
            public override Type[] GetTypes() => fail
                ? throw new ReflectionTypeLoadException(types, [new TypeLoadException(), new TypeLoadException()])
                : types.OfType<Type>().ToArray();
        }
    }
}

namespace Autodesk.Revit.Lookup
{
    public class Sample
    {
        public string Explodes => throw new InvalidOperationException("Metadata lookup must not invoke getters.");
        public int Field;
        public event EventHandler Changed { add => throw new InvalidOperationException(); remove => throw new InvalidOperationException(); }
        public static TResult Convert<TResult>(string text, int count = 1) => throw new InvalidOperationException();
        [Obsolete("Use Current.")] public void Old() => throw new InvalidOperationException();
        private void Hidden() => throw new InvalidOperationException();
    }

    [Obsolete("Use Sample.")] public class OldSample;
}

namespace Autodesk.Revit.FailureBench
{
    public class Wall
    {
        public static Wall Create(object document, object curve) => new();
    }

    public static class BuiltInFailures
    {
        public static class WallFailures
        {
            public static object UnableToCreateWallForPanel => new();
            public static object CreateWallFailed => new();
        }
    }
}

namespace Autodesk.Revit.Bench
{
#pragma warning disable CS0067, CS0649
    public class Element
    {
        public ElementId Id { get; } = new();
        public Category? Category { get; }
        public bool Pinned { get; set; }
        public ElementId GroupId { get; } = new();
        public ElementId LevelId { get; } = new();
        public Parameter? LookupParameter(string name) => null;
        public BoundingBoxXYZ? get_BoundingBox(View? view) => null;
        public ICollection<ElementId> GetDependentElements(object? filter) => [];
    }

    public class ElementId
    {
        public long Value { get; }
        public int IntegerValue { get; }
    }

    public class Wall : Element
    {
        public static Wall Create(Document document, object curve, ElementId levelId, bool structural) => new();
        public double Width { get; }
        public WallType? WallType { get; set; }
        public bool Flipped { get; }
    }

    public class WallType : Element
    {
        public double Width { get; set; }
        public string? Function { get; set; }
    }

    public class Level : Element
    {
        public static Level Create(Document document, double elevation) => new();
        public double Elevation { get; set; }
        public double ProjectElevation { get; }
    }

    public class Category
    {
        public string Name { get; } = "";
        public static Category? GetCategory(Document document, int builtInCategory) => null;
        public bool AllowsBoundParameters { get; }
    }

    public class Parameter
    {
        public bool Set(double value) => false;
        public bool Set(string value) => false;
        public string? AsString() => null;
        public double AsDouble() => 0;
        public object? Definition { get; }
    }

    public class Document
    {
        public ICollection<ElementId> Delete(ElementId elementId) => [];
        public Element? GetElement(ElementId id) => null;
        public bool LoadFamily(string filename) => false;
        public void Regenerate() { }
        public void Save() { }
        public bool Close(bool saveModified) => false;
        public View? ActiveView { get; }
        public FamilyManager? FamilyManager { get; }
        public BindingMap? ParameterBindings { get; }
        public string Title { get; } = "";
    }

    public class FilteredElementCollector(Document document)
    {
        public Document Document { get; } = document;
        public FilteredElementCollector OfClass(Type type) => this;
        public FilteredElementCollector OfCategory(int category) => this;
        public FilteredElementCollector WhereElementIsNotElementType() => this;
        public IList<Element> ToElements() => [];
    }

    public class XYZ
    {
        public double X { get; }
    }

    public class BoundingBoxXYZ
    {
        public XYZ Min { get; } = new();
        public XYZ Max { get; } = new();
    }

    public class Transaction(Document document, string name)
    {
        public string Name { get; } = name;
        public Document Document { get; } = document;
        public int Start() => 0;
        public int Commit() => 0;
        public int RollBack() => 0;
    }

    public class TransactionGroup
    {
        public int Start() => 0;
        public int Assimilate() => 0;
        public int RollBack() => 0;
    }

    public class FamilySymbol : Element
    {
        public void Activate() { }
        public bool IsActive { get; }
    }

    public class FamilyInstance : Element
    {
        public FamilySymbol? Symbol { get; set; }
        public XYZ? FacingOrientation { get; }
    }

    public class ItemFactoryBase
    {
        public FamilyInstance? NewFamilyInstance(XYZ location, FamilySymbol symbol, int structuralType) => null;
    }

    public class View : Element
    {
        public int Scale { get; set; }
        public string? ViewName { get; }
    }

    public class ViewPlan : View
    {
        public static ViewPlan Create(Document document, ElementId viewFamilyTypeId, ElementId levelId) => new();
    }

    public class FamilyParameter;

    public class FamilyType
    {
        public string Name { get; } = "";
    }

    public class FamilyManager
    {
        public FamilyType? CurrentType { get; set; }
        public void Set(FamilyParameter familyParameter, double value) { }
        public FamilyType? NewType(string typeName) => null;
        public IList<FamilyParameter> GetParameters() => [];
    }

    public class BindingMap
    {
        public bool Insert(object definition, object binding) => false;
        public bool ReInsert(object definition, object binding) => false;
    }

    public class InternalDefinition
    {
        public bool VariesAcrossGroups { get; }
        public void SetAllowVaryBetweenGroups(Document document, bool allowVaryBetweenGroups) { }
    }

    public static class ElementTransformUtils
    {
        public static void MoveElement(Document document, ElementId elementToMove, XYZ translation) { }
        public static void RotateElement(Document document, ElementId elementToRotate, object axis, double angle) { }
        public static ICollection<ElementId> CopyElement(Document document, ElementId elementToCopy, XYZ translation) => [];
    }

    public static class UnitUtils
    {
        public static double ConvertToInternalUnits(double value, int unitTypeId) => value;
        public static double ConvertFromInternalUnits(double value, int unitTypeId) => value;
    }

    public class Selection
    {
        public ICollection<ElementId> GetElementIds() => [];
        public void SetElementIds(ICollection<ElementId> elementIds) { }
    }
#pragma warning restore CS0067, CS0649
}

namespace Autodesk.Revit.Other
{
    public class Sample;
}

namespace RevitModelMcp.LookupFixtures
{
    public sealed class ScriptContext
    {
        internal ScriptContext() { }
        public string Document => throw new InvalidOperationException("Metadata lookup must not invoke getters.");
        public string UiDocument { get; internal set; } = "";
        public void Log(string message) => throw new InvalidOperationException("Metadata lookup must not invoke methods.");
        public bool CancellationRequested => throw new InvalidOperationException("Metadata lookup must not invoke getters.");
        public void ThrowIfCancellationRequested() => throw new InvalidOperationException("Metadata lookup must not invoke methods.");
        internal static ScriptContext? Current => null;
        internal void CloseOpenScopes() => throw new InvalidOperationException();
    }

    internal sealed class HiddenContext;
    public sealed class UnrelatedContext;
}
