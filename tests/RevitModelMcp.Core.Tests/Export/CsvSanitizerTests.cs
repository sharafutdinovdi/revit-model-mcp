using RevitModelMcp.Core.Export;

namespace RevitModelMcp.Core.Tests.Export;

public sealed class CsvSanitizerTests
{
    [Test]
    [Arguments("=SUM(A1)", "'=SUM(A1)")]
    [Arguments("=cmd|' /C calc'!A0", "'=cmd|' /C calc'!A0")]
    [Arguments("@SUM(1,1)", "'@SUM(1,1)")]
    [Arguments("+cmd|' /C calc'!A0", "'+cmd|' /C calc'!A0")]
    [Arguments("-cmd|' /C calc'!A0", "'-cmd|' /C calc'!A0")]
    [Arguments("-1+1", "'-1+1")]
    [Arguments("+HYPERLINK(\"x\")", "'+HYPERLINK(\"x\")")]
    [Arguments("  =1", "'  =1")]
    [Arguments("-3.600", "-3.600")]
    [Arguments("+0.150", "+0.150")]
    [Arguments("-3,6", "-3,6")]
    [Arguments("Level 1", "Level 1")]
    [Arguments("", "")]
    public async Task NeutralizeField_HandlesFormulaPrefixes(string input, string expected)
    {
        await Assert.That(CsvSanitizer.NeutralizeField(input)).IsEqualTo(expected);
    }

    [Test]
    public async Task Neutralize_PrefixesLeadingTabAndCarriageReturnInQuotedFields()
    {
        var result = CsvSanitizer.Neutralize("\"\t=1\",\"\r=2\"\n", ',');
        await Assert.That(result).IsEqualTo("\"'\t=1\",\"'\r=2\"\n");
    }

    [Test]
    public async Task Neutralize_PreservesQuotingCommasDoubledQuotesAndNewlines()
    {
        var csv = "Name,Note\r\n\"a,b\",\"say \"\"hi\"\"\"\r\n\"line1\nline2\",plain\r\n";
        await Assert.That(CsvSanitizer.Neutralize(csv, ',')).IsEqualTo(csv);
    }

    [Test]
    public async Task Neutralize_RoundTripsScheduleAndNeutralizesOnlyDangerousCells()
    {
        var csv = "Level,Elevation,Comment\r\nL0,-3.600,\"=1+1\"\r\nL1,+0.150,ok\r\nL2,-1+1,@x";
        var expected = "Level,Elevation,Comment\r\nL0,-3.600,\"'=1+1\"\r\nL1,+0.150,ok\r\nL2,'-1+1,'@x";
        await Assert.That(CsvSanitizer.Neutralize(csv, ',')).IsEqualTo(expected);
    }

    [Test]
    public async Task Neutralize_HonorsCustomDelimiter()
    {
        await Assert.That(CsvSanitizer.Neutralize("a;=1,2;\"b;c\"", ';')).IsEqualTo("a;'=1,2;\"b;c\"");
    }
}
