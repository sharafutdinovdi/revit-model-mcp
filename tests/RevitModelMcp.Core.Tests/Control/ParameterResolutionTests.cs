using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ParameterResolutionTests
{
    private static readonly ParameterCandidate[] Candidates =
    [
        new("ALL_MODEL_MARK", "Марка", "String", "instance", "built-in", "ALL_MODEL_MARK"),
        new("f5257291-6b0b-4ef4-a9a1-b5aa937127a4", "Code", "Integer", "type", "shared", null),
        new("321", "Comments", "Double", "instance", "project", null)
    ];

    [Test]
    public async Task Resolve_AcceptsLocalizedBuiltInAndEnglishNames()
    {
        await Assert.That(ParameterResolution.Resolve("Марка", null, Candidates).Id).IsEqualTo("ALL_MODEL_MARK");
        await Assert.That(ParameterResolution.Resolve("ALL_MODEL_MARK", null, Candidates).Id).IsEqualTo("ALL_MODEL_MARK");
        await Assert.That(ParameterResolution.Resolve("Mark", null, Candidates).Id).IsEqualTo("ALL_MODEL_MARK");
    }

    private enum BuiltInParameter
    {
        DOOR_NUMBER = -1001203,
        ALL_MODEL_MARK = DOOR_NUMBER,
        ALL_MODEL_TYPE_MARK = -1001204
    }

    [Test]
    public async Task Resolve_MatchesBuiltInAliasesById()
    {
        var instance = Candidates[0] with
        {
            Id = nameof(BuiltInParameter.DOOR_NUMBER),
            BuiltInName = nameof(BuiltInParameter.DOOR_NUMBER),
            BuiltInId = (long)BuiltInParameter.DOOR_NUMBER
        };
        var type = instance with { Owner = "type" };
        var unrelated = instance with
        {
            Id = nameof(BuiltInParameter.ALL_MODEL_TYPE_MARK),
            BuiltInName = nameof(BuiltInParameter.ALL_MODEL_TYPE_MARK),
            BuiltInId = (long)BuiltInParameter.ALL_MODEL_TYPE_MARK
        };
        var candidates = new[] { type, unrelated, instance };
        var alias = nameof(BuiltInParameter.ALL_MODEL_MARK).ToLowerInvariant();

        await Assert.That(ParameterResolution.Resolve(alias, null, candidates, ParseBuiltInId)).IsEqualTo(instance);
        await Assert.That(ParameterResolution.Resolve("Ignored", alias, candidates, ParseBuiltInId)).IsEqualTo(instance);
        await Assert.That(ParameterResolution.Resolve(alias, null, new[] { type }, ParseBuiltInId)).IsEqualTo(type);
        await Assert.That(ParameterResolution.Resolve("Mark", null, new[] { instance }, ParseBuiltInId)).IsEqualTo(instance);
        var error = Assert.Throws<ArgumentException>(() =>
            ParameterResolution.Resolve("Марка", alias, new[] { unrelated }, ParseBuiltInId));
        await Assert.That(error.Message).Contains("was not found");
    }

    private static long? ParseBuiltInId(string name)
        => Enum.TryParse<BuiltInParameter>(name, true, out var parameter) ? (long)parameter : null;

    [Test]
    [Arguments("ALL_MODEL_MARK")]
    [Arguments("Mark")]
    [Arguments("Марка")]
    public async Task Resolve_MatchesRevitDoorNumberByBuiltInId(string name)
    {
        var instance = new ParameterCandidate("DOOR_NUMBER", "Марка", "String", "instance", "built-in", "DOOR_NUMBER",
            BuiltInId: -1001203);
        var type = instance with { Owner = "type" };

        await Assert.That(ParameterResolution.Resolve(name, null, [type, instance], preferInstance: true,
            parseBuiltInId: ParseBuiltInId)).IsEqualTo(instance);
        await Assert.That(ParameterResolution.Resolve(name, null, [type], preferInstance: true,
            parseBuiltInId: ParseBuiltInId)).IsEqualTo(type);
    }

    [Test]
    public async Task Resolve_MatchesAnExplicitBuiltInAliasById()
    {
        var mark = Candidates[0] with { Id = "DOOR_NUMBER", BuiltInName = "DOOR_NUMBER", BuiltInId = -1001203 };

        await Assert.That(ParameterResolution.Resolve("Wrong", "ALL_MODEL_MARK", [mark],
            parseBuiltInId: ParseBuiltInId)).IsEqualTo(mark);
    }

    [Test]
    public async Task LibraryBuiltInIdIgnoresNamedShadowButPlainMarkReportsAmbiguity()
    {
        var doorMark = Candidates[0] with { Id = "DOOR_NUMBER", BuiltInName = "DOOR_NUMBER", BuiltInId = -1001203 };
        var shadow = new ParameterCandidate("123", "Mark", "String", "instance", "project", null);
        await Assert.That(ParameterResolution.Resolve("ALL_MODEL_MARK", null, [shadow, doorMark], ParseBuiltInId,
            preferInstance: true)).IsEqualTo(doorMark);
        var ambiguous = Assert.Throws<ArgumentException>(() => ParameterResolution.Resolve("Mark", null, [shadow, doorMark], ParseBuiltInId,
            preferInstance: true));
        await Assert.That(ambiguous.Message).Contains("ambiguous");
    }

    [Test]
    public async Task Resolve_ExplicitIdentifierIgnoresNameAndHasNoFallback()
    {
        await Assert.That(ParameterResolution.Resolve("Wrong", "321", Candidates).Name).IsEqualTo("Comments");
        await Assert.That(ParameterResolution.Resolve("Wrong", "F5257291-6B0B-4EF4-A9A1-B5AA937127A4", Candidates).Kind).IsEqualTo("shared");
        var error = Assert.Throws<ArgumentException>(() => ParameterResolution.Resolve("Марка", "999", Candidates));
        await Assert.That(error.Message).Contains("999");
    }

    [Test]
    public async Task Resolve_SharedParameterAcceptsGuidAndParameterElementId()
    {
        var shared = new ParameterCandidate("f5257291-6b0b-4ef4-a9a1-b5aa937127a4", "Code", "Integer", "type", "shared", null, 456);
        var candidates = new[] { shared };

        await Assert.That(ParameterResolution.Resolve("Wrong", shared.Id, candidates)).IsEqualTo(shared);
        await Assert.That(ParameterResolution.Resolve("Wrong", "456", candidates)).IsEqualTo(shared);
        await Assert.That(ParameterResolution.Resolve("{F5257291-6B0B-4EF4-A9A1-B5AA937127A4}", null, candidates,
            preferInstance: true)).IsEqualTo(shared);
    }

    [Test]
    public async Task Resolve_ListsEverySameNameCandidateInStableOrder()
    {
        var candidates = new[]
        {
            new ParameterCandidate("321", "Mark", "Double", "type", "project", null),
            Candidates[0],
            new ParameterCandidate("f5257291-6b0b-4ef4-a9a1-b5aa937127a4", "Mark", "Integer", "instance", "shared", null)
        };
        var error = Assert.Throws<ArgumentException>(() => ParameterResolution.Resolve("Mark", null, candidates));
        await Assert.That(error.Message).IsEqualTo("Parameter 'Mark' is ambiguous: " +
            "id=ALL_MODEL_MARK, name=Марка, storageType=String, owner=instance, kind=built-in; " +
            "id=f5257291-6b0b-4ef4-a9a1-b5aa937127a4, name=Mark, storageType=Integer, owner=instance, kind=shared; " +
            "id=321, name=Mark, storageType=Double, owner=type, kind=project");
    }

    [Test]
    public async Task ValidateValue_RequiresMatchingJsonType()
    {
        await Assert.That(ParameterResolution.ValidateValue("Code", "String", "")).IsEqualTo("");
        await Assert.That(ParameterResolution.ValidateValue("Code", "Integer", 2)).IsEqualTo(2);
        await Assert.That(ParameterResolution.ValidateValue("Code", "Double", 2)).IsEqualTo(2.0);
        await Assert.That(ParameterResolution.ValidateValue("Code", "Double", 2.5)).IsEqualTo(2.5);
        foreach (var (storage, value) in new (string, object)[] { ("String", 1), ("Integer", "1"), ("Double", "2.5") })
        {
            var error = Assert.Throws<ArgumentException>(() => ParameterResolution.ValidateValue("Code", storage, value));
            await Assert.That(error.Message).Contains("Code");
            await Assert.That(error.Message).Contains(storage);
        }
    }
}
