using RevitModelMcp.Core.Naming;

namespace RevitModelMcp.Core.Tests.Naming;

public sealed class NameLookupTests
{
    private static readonly (string Number, string Name, int Id)[] Sheets =
        [("A1", "Plan", 10), ("A2", "Plan", 11), ("A3", "A1", 12), ("12", "Details", 13), ("14", "Notes", 15)];

    [Test]
    [Arguments("a1", 10)]
    [Arguments("11", 11)]
    [Arguments("13", 13)]
    [Arguments("14", 15)]
    [Arguments("details", 13)]
    public async Task Single_UsesTheFirstKeyThatMatches(string reference, int id)
    {
        await Assert.That(Find(reference).Id).IsEqualTo(id);
    }

    [Test]
    public async Task Single_RefusesSeveralMatchesAndListsThem()
    {
        var error = Assert.Throws<ArgumentException>(() => Find("Plan"));
        await Assert.That(error.Message).Contains("A1: Plan (10), A2: Plan (11)");
        await Assert.That(error.Message).DoesNotContain("Details");
        await Assert.That(Assert.Throws<ArgumentException>(() => Find("Roof")).Message).Contains("12: Details (13)");
    }

    [Test]
    public async Task Single_RefusesTheIdOfOneSheetThatIsTheNumberOfAnother()
    {
        var error = Assert.Throws<ArgumentException>(() => Find("12"));
        await Assert.That(error.Message).Contains("A3: A1 (12), 12: Details (13)");
    }

    private static (string Number, string Name, int Id) Find(string reference) => NameLookup.Single("Sheet", reference, Sheets,
        sheet => $"{sheet.Number}: {sheet.Name} ({sheet.Id})", sheet => [sheet.Number, sheet.Id.ToString()], sheet => [sheet.Name]);
}
