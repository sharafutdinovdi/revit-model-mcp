using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ScheduleFilterValuePlanTests
{
    [Test]
    public async Task ElementIdFieldFiltersByNameFirst()
    {
        var plan = ScheduleFilterValuePlan.Plan("ElementId", "Level 1");
        await Assert.That(plan.SequenceEqual([ScheduleFilterValueKind.ElementName])).IsTrue();
    }

    [Test]
    [Arguments("12")]
    [Arguments("2147483648")]
    public async Task ElementIdFieldAcceptsNumericTextAsNameOrRawId(string text)
    {
        var plan = ScheduleFilterValuePlan.Plan("ElementId", text);
        await Assert.That(plan.SequenceEqual([ScheduleFilterValueKind.ElementName, ScheduleFilterValueKind.ElementIdLiteral])).IsTrue();
    }

    [Test]
    public async Task StringFieldUsesTextOnly()
    {
        var plan = ScheduleFilterValuePlan.Plan("String", "12");
        await Assert.That(plan.SequenceEqual([ScheduleFilterValueKind.Text])).IsTrue();
    }

    [Test]
    public async Task NumericFieldKeepsTextNumberIntegerOrder()
    {
        var plan = ScheduleFilterValuePlan.Plan("Double", "800");
        await Assert.That(plan.SequenceEqual([
            ScheduleFilterValueKind.Text, ScheduleFilterValueKind.Number, ScheduleFilterValueKind.Integer])).IsTrue();
    }

    [Test]
    [Arguments("Double", "1,500")]
    [Arguments("Double", "-12,500")]
    [Arguments("Double", " 100,000 ")]
    [Arguments("Integer", "1,500")]
    [Arguments("Double", "1,234.5")]
    [Arguments("Double", "1,234,567")]
    public async Task NumericFieldRejectsAmbiguousThousandsComma(string storage, string text)
    {
        await Assert.That(ScheduleFilterValuePlan.Plan(storage, text)).IsEmpty();
        await Assert.That(ScheduleFilterValuePlan.AmbiguousNumberError(storage, text)!).Contains("ambiguous").And.Contains(text.Trim());
    }

    [Test]
    [Arguments("12,5")]
    [Arguments("0,125")]
    [Arguments("-0,125")]
    [Arguments("1,5000")]
    [Arguments("1500,125")]
    [Arguments("1.500")]
    public async Task NumericFieldAcceptsUnambiguousDecimalComma(string text)
    {
        var plan = ScheduleFilterValuePlan.Plan("Double", text);
        await Assert.That(plan.SequenceEqual([ScheduleFilterValueKind.Text, ScheduleFilterValueKind.Number])).IsTrue();
        await Assert.That(ScheduleFilterValuePlan.AmbiguousNumberError("Double", text)).IsNull();
    }

    [Test]
    public async Task AmbiguousNumberIsStillPlainTextForTextAndNameFields()
    {
        await Assert.That(ScheduleFilterValuePlan.Plan("String", "1,500").SequenceEqual([ScheduleFilterValueKind.Text])).IsTrue();
        await Assert.That(ScheduleFilterValuePlan.Plan("ElementId", "1,500").SequenceEqual([ScheduleFilterValueKind.ElementName])).IsTrue();
        await Assert.That(ScheduleFilterValuePlan.AmbiguousNumberError("String", "1,500")).IsNull();
        await Assert.That(ScheduleFilterValuePlan.AmbiguousNumberError("ElementId", "1,500")).IsNull();
    }

    [Test]
    public async Task UnknownStorageNeverReadsAmbiguousTextAsNumber()
    {
        var plan = ScheduleFilterValuePlan.Plan(null, "1,500");
        await Assert.That(plan.SequenceEqual([ScheduleFilterValueKind.Text, ScheduleFilterValueKind.ElementName])).IsTrue();
        await Assert.That(ScheduleFilterValuePlan.AmbiguousNumberError(null, "1,500")).IsNotNull();
    }

    [Test]
    public async Task UnknownStorageTriesNameLast()
    {
        var plan = ScheduleFilterValuePlan.Plan(null, "Level 1");
        await Assert.That(plan.SequenceEqual([ScheduleFilterValueKind.Text, ScheduleFilterValueKind.ElementName])).IsTrue();
    }

    [Test]
    public async Task UnknownStorageTriesRawElementIdAfterEverythingElse()
    {
        var small = ScheduleFilterValuePlan.Plan(null, "12");
        await Assert.That(small.SequenceEqual([
            ScheduleFilterValueKind.Text, ScheduleFilterValueKind.Number, ScheduleFilterValueKind.Integer,
            ScheduleFilterValueKind.ElementName, ScheduleFilterValueKind.ElementIdLiteral])).IsTrue();
        await Assert.That(ScheduleFilterValuePlan.Plan(null, "2147483648")[^1]).IsEqualTo(ScheduleFilterValueKind.ElementIdLiteral);
    }

    [Test]
    public async Task ResolveName_UniqueMatchReturnsId()
    {
        var result = ScheduleFilterValuePlan.ResolveName([(1, "Level 1"), (2, "Level 2"), (1, "Level 1")], " level 1 ");
        await Assert.That(result.Id).IsEqualTo(1L);
        await Assert.That(result.Error).IsNull();
    }

    [Test]
    public async Task ResolveName_NoneAndAmbiguousReportErrors()
    {
        var none = ScheduleFilterValuePlan.ResolveName([(1, "Level 1")], "Roof");
        var many = ScheduleFilterValuePlan.ResolveName([(1, "A"), (2, "A")], "A");
        await Assert.That(none.Id).IsNull();
        await Assert.That(none.Error).Contains("no element named 'Roof'");
        await Assert.That(many.Id).IsNull();
        await Assert.That(many.Error).Contains("2 elements");
    }
}
