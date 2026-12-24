using System.Reflection;
using Autodesk.Revit.DetailBench;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control
{
    public sealed class ApiLookupDetailTests
    {
        private static readonly Assembly Bench = typeof(Beam).Assembly;
        private static readonly string[] NewFields =
        [
            "assembly", "availability", "remarks", "remarksTruncated", "exceptions", "creation", "similarMembers", "relatedTypes",
            "transactionRequirements", "transactionNote", "usageExamples", "truncatedLists"
        ];

        [Test]
        public async Task Remarks_KeepReferencesAndSeparateParagraphs()
        {
            var type = Documented("T:Autodesk.Revit.DetailBench.Beam", """
                <summary>A beam.</summary>
                <remarks><para>See <see cref="T:Autodesk.Revit.DetailBench.Plate"/> first.</para><para>Pass <paramref name="mark"/>
                   or <see langword="null"/>.</para></remarks>
                """, new ApiLookupRequest(typeof(Beam).FullName!, "type")).Types.Single();
            await Assert.That(type.Summary).IsEqualTo("A beam.");
            await Assert.That(type.Remarks).IsEqualTo("See Autodesk.Revit.DetailBench.Plate first. Pass mark or null.");
            await Assert.That(type.RemarksTruncated).IsFalse();
            await Assert.That(type.Assembly!.Name).IsEqualTo(Bench.GetName().Name);
            await Assert.That(type.Assembly.Version).IsEqualTo(Bench.GetName().Version!.ToString());
        }

        [Test]
        public async Task LongRemarks_AreCutAtAWordAndFlagged()
        {
            var type = Documented("T:Autodesk.Revit.DetailBench.Beam", "<remarks>" + string.Concat(Enumerable.Repeat("words ", 400)) + "</remarks>",
                new ApiLookupRequest(typeof(Beam).FullName!, "type")).Types.Single();
            await Assert.That(type.Remarks!.Length).IsBetween(900, 1000);
            await Assert.That(type.Remarks.EndsWith("words", StringComparison.Ordinal)).IsTrue();
            await Assert.That(type.RemarksTruncated).IsTrue();
            await Assert.That(type.Summary).IsNull();
        }

        [Test]
        public async Task Exceptions_AreParsedDeduplicatedAndBounded()
        {
            const string member = "M:Autodesk.Revit.DetailBench.Beam.Split(System.Double)";
            var request = new ApiLookupRequest("Beam.Split", "member");
            var few = Documented(member, """
                <exception cref="T:System.ArgumentException">The <c>ratio</c> is out of range.</exception>
                <exception cref="T:System.ArgumentException">The ratio is out of range.</exception>
                <exception cref="T:System.InvalidOperationException"></exception>
                <exception>No type.</exception>
                """, request).Members.Single();
            await Assert.That(few.Exceptions!.Select(item => (item.Type, item.Description)).ToArray()).IsEquivalentTo(new (string, string?)[]
            {
                ("System.ArgumentException", "The ratio is out of range."), ("System.InvalidOperationException", null)
            });
            await Assert.That(few.TruncatedLists).IsNull();
            var many = Documented(member, string.Concat(Enumerable.Range(0, 11).Select(item => $"<exception cref=\"T:System.Exception\">Case {item}.</exception>")), request).Members.Single();
            await Assert.That(many.Exceptions!.Count).IsEqualTo(10);
            await Assert.That(many.TruncatedLists!).Contains("exceptions");
        }

        [Test]
        public async Task MissingXml_KeepsReflectionMetadataAndTheDiagnostic()
        {
            var result = ApiLookup.Lookup([Bench], new ApiLookupRequest(typeof(Beam).FullName!, "type"), _ => null);
            var type = result.Types.Single();
            await Assert.That(type.Remarks).IsNull();
            await Assert.That(type.Exceptions).IsNull();
            await Assert.That(type.Creation).IsNotNull();
            await Assert.That(result.Skipped.Single().Reason).IsEqualTo($"XML documentation not found next to {Bench.GetName().Name}");
        }

        [Test]
        public async Task Creation_SplitsMethodsByReturnTypeAndVerb()
        {
            var creation = Lookup<Beam>().Creation!;
            await Assert.That(creation.Constructors!).IsEquivalentTo(new[] { "new Beam(string mark)" });
            await Assert.That(creation.StaticFactories!).IsEquivalentTo(new[]
            {
                "Beam Beam.Create(Shop shop)", "Beam BeamUtils.CreateFromPlate(Plate plate)"
            });
            await Assert.That(creation.InstanceFactories!).IsEquivalentTo(new[]
            {
                "Beam Beam.Duplicate()", "Beam Shop.AddBeam(string mark)", "Beam Shop.NewBeam(double length)"
            });
            await Assert.That(creation.RetrievalMethods!).IsEquivalentTo(new[]
            {
                "Beam Beam.GetNeighbour()", "Beam Shop.FindBeam(string mark)", "IList<Beam> Shop.GetBeams()", "Beam[] Shop.GetSpareBeams()"
            });
        }

        [Test]
        public async Task Creation_SkipsAbstractConstructorsObsoleteMembersAndEnums()
        {
            await Assert.That(Lookup<Part>().Creation).IsNull();
            var plate = Lookup<Plate>().Creation!;
            await Assert.That(plate.StaticFactories!.Single()).IsEqualTo("Plate Plate.CreateOld()");
            var current = ApiLookup.Lookup([Bench], new ApiLookupRequest(typeof(Plate).FullName!, "type", IncludeObsolete: false), _ => null).Types.Single();
            await Assert.That(current.Creation!.StaticFactories).IsNull();
            await Assert.That(current.Creation.Constructors!.Single()).IsEqualTo("new Plate()");
            await Assert.That(ApiLookup.Lookup([Bench], new ApiLookupRequest(typeof(Grade).FullName!, "type"), _ => null).Types.Single().Creation).IsNull();
        }

        [Test]
        public async Task Creation_ReportsListsCutAtTheLimit()
        {
            var bolt = Lookup<Bolt>();
            await Assert.That(bolt.Creation!.StaticFactories!.Count).IsEqualTo(10);
            await Assert.That(bolt.TruncatedLists!.ToArray()).IsEquivalentTo(new[] { "staticFactories" });
        }

        [Test]
        public async Task RelatedTypes_ListBaseDerivedAndSignatureTypes()
        {
            await Assert.That(Lookup<Beam>().RelatedTypes!.Select(item => (item.Name, item.Relation)).ToArray()).IsEquivalentTo(new[]
            {
                (typeof(Part).FullName!, "base"), (typeof(CurvedBeam).FullName!, "derived")
            });
            var member = ApiLookup.Lookup([Bench], new ApiLookupRequest(typeof(Shop).FullName + ".Weld", "member"), _ => null).Members.Single();
            await Assert.That(member.RelatedTypes!.Select(item => (item.Name, item.Relation)).ToArray()).IsEquivalentTo(new[]
            {
                (typeof(Beam).FullName!, "return"), (typeof(Plate).FullName!, "parameter"), (typeof(Grade).FullName!, "parameter")
            });
        }

        [Test]
        public async Task SimilarMembers_ListOverloadsThenSiblingsNotAlreadyReturned()
        {
            var first = ApiLookup.Lookup([Bench], new ApiLookupRequest(typeof(Mover).FullName + ".MovePart", "member", 1), _ => null).Members.Single();
            await Assert.That(first.SimilarMembers!.SequenceEqual(
            [
                "public void MovePart(Part part, double distance)", "public void MoveParts(IList<Part> parts)", "public void RotatePart(Part part)"
            ])).IsTrue().Because(string.Join("; ", first.SimilarMembers!));
            var all = ApiLookup.Lookup([Bench], new ApiLookupRequest(typeof(Mover).FullName + ".MovePart", "member"), _ => null);
            await Assert.That(all.Members.Count).IsEqualTo(3);
            await Assert.That(all.Members[0].SimilarMembers!.Single()).IsEqualTo("public void RotatePart(Part part)");
        }

        [Test]
        [Arguments("type", null, true)]
        [Arguments("member", null, true)]
        [Arguments("search", null, false)]
        [Arguments("search", "full", true)]
        [Arguments("type", "summary", false)]
        [Arguments("member", "summary", false)]
        public async Task Detail_ControlsEveryNewField(string kind, string? detail, bool full)
        {
            const string beam = "T:Autodesk.Revit.DetailBench.Beam";
            const string split = "M:Autodesk.Revit.DetailBench.Beam.Split(System.Double)";
            var xml = $"<member name=\"{beam}\"><remarks>Type notes.</remarks></member><member name=\"{split}\"><remarks>Split notes.</remarks><exception cref=\"T:System.Exception\">Fails.</exception></member>";
            var result = WithXml(xml, new ApiLookupRequest(kind == "type" ? typeof(Beam).FullName! : typeof(Beam).FullName + ".Split", kind, Detail: detail));
            var json = CommandResponseJsonSerializer.Serialize(CommandResponse<ApiLookupResult>.Ok("api-lookup", result, 1));
            await Assert.That(result.Types.Count + result.Members.Count).IsGreaterThan(0);
            await Assert.That(json.Contains("\"remarks\":", StringComparison.Ordinal)).IsEqualTo(full);
            if (!full)
                foreach (var field in NewFields) await Assert.That(json).DoesNotContain($"\"{field}\":");
        }

        [Test]
        public async Task Detail_RejectsUnknownValues()
        {
            await Assert.That(() => ApiLookup.Lookup([Bench], new ApiLookupRequest("Beam", Detail: "brief"), _ => null)).Throws<ArgumentException>();
            await Assert.That(ControlJobParser.Parse("""{"command":"api-lookup","query":"Beam","detail":"brief"}""").Kind).IsEqualTo(ControlJobKind.Invalid);
            await Assert.That(ControlJobParser.Parse("""{"command":"api-lookup","query":"Beam","detail":"full"}""").ApiLookup!.Detail).IsEqualTo("full");
        }

        [Test]
        public async Task Availability_ComesFromTheIndexAndIsLeftOutForUnknownNames()
        {
            var assemblies = RevitReferences.Load(2022);
            ApiAvailabilityInfo? Of(string query, string detail = "full") => ApiLookup.Lookup(assemblies,
                new ApiLookupRequest(query, "member", 100, Detail: detail), _ => null).Members.First(member => query.EndsWith("." + member.Name, StringComparison.Ordinal)).Availability;
            var old = Of("Autodesk.Revit.DB.ElementId.IntegerValue")!;
            await Assert.That((old.MinYear, old.MaxYear, old.ObsoleteSince)).IsEqualTo((2022, 2025, 2024));
            await Assert.That(old.ReplacementHint!).Contains("ElementId.Value");
            var stable = Of("Autodesk.Revit.DB.Element.Name")!;
            await Assert.That((stable.MinYear, stable.MaxYear, stable.ObsoleteSince)).IsEqualTo((2022, 2027, null));
            await Assert.That(stable.MissingYears).IsNull();
            await Assert.That(Of("Autodesk.Revit.DB.ElementId.IntegerValue", "summary")).IsNull();
            var type = ApiLookup.Lookup(assemblies, new ApiLookupRequest("Autodesk.Revit.DB.ParameterType", "type"), _ => null).Types.Single();
            await Assert.That((type.Availability!.MinYear, type.Availability.MaxYear)).IsEqualTo((2022, 2022));
            var unknown = ApiLookup.Lookup([Bench], new ApiLookupRequest(typeof(Beam).FullName!, "type"), _ => null).Types.Single();
            await Assert.That(unknown.Assembly).IsNotNull();
            await Assert.That(unknown.Availability).IsNull();
        }

        [Test]
        [Arguments("cut")]
        [Arguments("garbled")]
        [Arguments("empty")]
        public async Task DamagedVersionIndex_LeavesTheOtherFieldsIntact(string damage)
        {
            await using var resource = typeof(ApiVersionIndex).Assembly.GetManifestResourceStream("RevitModelMcp.Core.Control.revit_api_versions.txt.gz")!;
            using var copy = new MemoryStream();
            await resource.CopyToAsync(copy);
            var bytes = copy.ToArray();
            if (damage == "cut") bytes = bytes[..(bytes.Length / 2)];
            else if (damage == "empty") bytes = [];
            else Array.Fill(bytes, (byte)0xFF, 1000, 1000);
            ApiAvailability? Find(string key) => ApiVersionIndex.Load(new MemoryStream(bytes)).ContainsKey(key) ? ApiVersionIndex.Find(key) : null;

            foreach (var kind in new[] { "type", "member" })
            {
                var request = new ApiLookupRequest(typeof(Beam).FullName!, kind);
                var expected = ApiLookup.Lookup([Bench], request, _ => null);
                var result = ApiLookup.Lookup([Bench], request, _ => null, null, Find);
                await Assert.That(result.Total).IsGreaterThan(0);
                await Assert.That(result.Types.Select(type => type.FullName).SequenceEqual(expected.Types.Select(type => type.FullName))).IsTrue();
                await Assert.That(result.Members.Select(member => member.Signature).SequenceEqual(expected.Members.Select(member => member.Signature))).IsTrue();
                await Assert.That(result.Types.All(type => type.Availability is null) && result.Members.All(member => member.Availability is null)).IsTrue();
                await Assert.That(result.Skipped.Count(item => item.What == "availability")).IsEqualTo(1);
                await Assert.That(result.SkippedCount).IsEqualTo(expected.SkippedCount + 1);
            }
        }

        [Test]
        public async Task CuratedHints_AppearOnKnownMembersOnly()
        {
            var assemblies = RevitReferences.Load(2027);
            List<ApiMemberInfo> Members(string name) => ApiLookup.Lookup(assemblies, new ApiLookupRequest("Autodesk.Revit." + name, "member", 100), _ => null).Members;
            ApiMemberInfo Member(string name) => Members(name)[0];
            var create = Member("DB.Wall.Create");
            await Assert.That(create.TransactionRequirements!.ToArray()).IsEquivalentTo(new[] { "required", "subtransaction_ok" });
            await Assert.That(create.UsageExamples!.Single().Transaction).IsEqualTo("auto");
            await Assert.That(Member("DB.Document.SaveAs").TransactionRequirements!.ToArray()).IsEquivalentTo(new[] { "forbidden" });
            var overloads = Members("DB.Wall.Create").Where(member => member.Name == "Create").ToList();
            await Assert.That(overloads.Count).IsGreaterThan(1);
            await Assert.That(overloads.All(member => member.TransactionRequirements is not null)).IsTrue();
            await Assert.That(overloads.Count(member => member.UsageExamples is not null)).IsEqualTo(1);
            var unknown = Member("DB.Wall.Flip");
            await Assert.That(unknown.TransactionRequirements).IsNull();
            await Assert.That(unknown.UsageExamples).IsNull();
        }

        [Test]
        [Arguments(2022)]
        [Arguments(2027)]
        public async Task RealApi_ClassifiesFactoriesAndRetrieval(int year)
        {
            var assemblies = RevitReferences.Load(year);
            ApiCreationInfo Creation(string name) =>
                ApiLookup.Lookup(assemblies, new ApiLookupRequest("Autodesk.Revit.DB." + name, "type"), _ => null).Types.Single().Creation!;
            await Assert.That(Creation("Wall").StaticFactories!.All(item => item.StartsWith("Wall Wall.Create(", StringComparison.Ordinal))).IsTrue();
            await Assert.That(Creation("Wall").Constructors).IsNull();
            await Assert.That(Creation("FamilyInstance").InstanceFactories!.Any(item => item.Contains(".NewFamilyInstance(", StringComparison.Ordinal))).IsTrue();
            await Assert.That(Creation("Transaction").Constructors!).Contains("new Transaction(Document document, string name)");
            await Assert.That(Creation("Category").RetrievalMethods!.Any(item => item.StartsWith("Category Category.GetCategory(", StringComparison.Ordinal))).IsTrue();
            await Assert.That(Creation("XYZ").InstanceFactories?.Any(item => item.StartsWith("XYZ XYZ.Add(", StringComparison.Ordinal)) == true).IsFalse();
        }

        private static ApiTypeInfo Lookup<T>() =>
            ApiLookup.Lookup([Bench], new ApiLookupRequest(typeof(T).FullName!, "type"), _ => null).Types.Single();

        private static ApiLookupResult Documented(string member, string content, ApiLookupRequest request) =>
            WithXml($"<member name=\"{member}\">{content}</member>", request);

        private static ApiLookupResult WithXml(string members, ApiLookupRequest request)
        {
            // Documentation is cached per assembly, so every document needs its own copy of the metadata.
            var context = new MetadataLoadContext(new PathAssemblyResolver(
                ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Append(Bench.Location).Distinct()));
            var path = Path.Combine(Path.GetTempPath(), $"api-lookup-detail-{Guid.NewGuid():N}.xml");
            File.WriteAllText(path, $"<doc><members>{members}</members></doc>");
            try { return ApiLookup.Lookup([context.LoadFromAssemblyPath(Bench.Location)], request, _ => path); }
            finally { File.Delete(path); }
        }
    }
}

namespace Autodesk.Revit.DetailBench
{
    public enum Grade { Low, High }

    public abstract class Part;

    public class Beam(string mark) : Part
    {
        public string Mark { get; } = mark;
        public static Beam Create(Shop shop) => new("");
        public static string CreateMark() => "";
        public Beam Duplicate() => this;
        public Beam Add(Beam other) => this;
        public Beam GetNeighbour() => this;
        public void Split(double ratio) { }
    }

    public class CurvedBeam() : Beam("");

    public class Plate : Part
    {
        [Obsolete("Use the constructor.")] public static Plate CreateOld() => new();
    }

    public static class BeamUtils
    {
        public static Beam CreateFromPlate(Plate plate) => new("");
        public static bool CreateAll(Shop shop) => true;
    }

    public class Shop
    {
        public Beam NewBeam(double length) => new("");
        public Beam AddBeam(string mark) => new(mark);
        public Beam? AddressedBeam() => null;
        public Beam? FindBeam(string mark) => null;
        public IList<Beam> GetBeams() => [];
        public Beam[] GetSpareBeams() => [];
        public Beam Weld(IDictionary<Plate, Grade> plates, ref Beam target) => target;
    }

    public class Mover
    {
        public void MovePart(Part part) { }
        public void MovePart(Part part, double distance) { }
        public void MoveParts(IList<Part> parts) { }
        public void RotatePart(Part part) { }
        public void Paint() { }
    }

    public class Bolt
    {
        private Bolt() { }
        public static Bolt Create1() => new();
        public static Bolt Create2() => new();
        public static Bolt Create3() => new();
        public static Bolt Create4() => new();
        public static Bolt Create5() => new();
        public static Bolt Create6() => new();
        public static Bolt Create7() => new();
        public static Bolt Create8() => new();
        public static Bolt Create9() => new();
        public static Bolt Create10() => new();
        public static Bolt Create11() => new();
    }
}
