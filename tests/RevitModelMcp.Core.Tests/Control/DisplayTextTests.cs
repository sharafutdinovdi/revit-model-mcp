using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class DisplayTextTests
{
    [Test]
    [Arguments("""{"a":"\u0421\u0442\u0435\u043d\u0430"}""", """{"a":"Стена"}""")]
    [Arguments("""{"a":"\ud83c\udfe0 \u003cb\u003e"}""", """{"a":"🏠 <b>"}""")]
    [Arguments("""{"a":"\u202eabc\u2028"}""", """{"a":"\u202eabc\u2028"}""")]
    [Arguments("{\"a\":\"\u202Eabc\u2028\"}", """{"a":"\u202Eabc\u2028"}""")]
    [Arguments("""{"a":"x\u0022,\u0022b\u0022:1\u005c"}""", """{"a":"x\u0022,\u0022b\u0022:1\u005c"}""")]
    [Arguments("""{"a":"C:\\u0421\n\ud83c"}""", """{"a":"C:\\u0421\n\ud83c"}""")]
    [Arguments("\\u04", "\\u04")]
    [Arguments("""{"name":"ABC\ufe00"}""", """{"name":"ABC\ufe00"}""")]
    [Arguments("""{"name":"ABC\udb40\udd00"}""", """{"name":"ABC\udb40\udd00"}""")]
    [Arguments("ABC\uFE0F\U000E01EF", """ABC\uFE0F\uDB40\uDDEF""")]
    public async Task Json_ShowsLettersAndKeepsHiddenCharactersEscaped(string json, string expected)
    {
        await Assert.That(DisplayText.Json(json)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Стена\nnext\r\nlast\tx", "Стена\nnext\r\nlast\tx")]
    [Arguments("a\u202Eb\u2028c\u200Bd\re", """a\u202Eb\u2028c\u200Bd\re""")]
    [Arguments("tag\U000E0041", """tag\uDB40\uDC41""")]
    public async Task Block_KeepsLineBreaksAndShowsHiddenCharacters(string text, string expected)
    {
        await Assert.That(DisplayText.Block(text)).IsEqualTo(expected);
    }

    [Test]
    public async Task Line_KeepsAClientNameOnOneShortLine()
    {
        await Assert.That(DisplayText.Line("AI app\nModel: Safe.rvt")).IsEqualTo("""AI app\nModel: Safe.rvt""");
        await Assert.That(DisplayText.Line(new string('x', 81), 80)).IsEqualTo(new string('x', 80) + "…");
        await Assert.That(DisplayText.Line(new string('x', 80), 80)).IsEqualTo(new string('x', 80));
        await Assert.That(DisplayText.Line("abc🏠", 4)).IsEqualTo("abc…");
    }

    [Test]
    public async Task ChatJson_HidesFoldersOnlyWhenAsked()
    {
        const string json = """{"file":"C:\\Smith, Jones\\Tower.rvt","name":"\u0421"}""";
        await Assert.That(DisplayText.ChatJson(json, redactPaths: true)).IsEqualTo("""{"file":"Tower.rvt","name":"С"}""");
        await Assert.That(DisplayText.ChatJson(json, redactPaths: false)).Contains("Smith, Jones");
    }

    [Test]
    public async Task Years_JoinsNeighbours()
    {
        await Assert.That(DisplayText.Years([2022, 2023, 2024, 2025, 2026, 2027])).IsEqualTo("2022-2027");
        await Assert.That(DisplayText.Years([2022, 2024, 2025])).IsEqualTo("2022, 2024-2025");
        await Assert.That(DisplayText.Years([])).IsEqualTo("");
    }
}
