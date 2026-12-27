using System.Diagnostics;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tests.Localization;

public sealed class LanguageCatalogueTests
{
    private static readonly LanguageCatalogue Russian = new(
        new LanguageFile
        {
            Language = "ru",
            Strings = new()
            {
                ["Close"] = "Закрыть",
                ["Check"] = "Проверка",
                ["Check @verb"] = "Проверить",
                ["Failed: {0}"] = "Не получилось: {0}",
                ["Failed: the file {0} is locked."] = "Файл {0} занят.",
                ["The view {0} on sheet {1} was not found."] = "На листе {1} нет вида {0}.",
                ["Restart the app."] = "Перезапустите приложение.",
                ["Testing..."] = "Проверяю...",
                ["Merge this:\n{0}"] = "Добавьте это:\n{0}",
                ["{0}: {1}"] = "{0} = {1}"
            },
            Plurals = new()
            {
                ["{0} views changed in {1}."] = ["{0} вид изменён в {1}.", "{0} вида изменено в {1}.", "{0} видов изменено в {1}."],
                ["{0} rooms"] = ["{0} помещение", "{0} помещения", "{0} помещений"]
            }
        },
        () => new Dictionary<string, string[]>
        {
            ["{0} views changed in {1}."] = ["{0} view changed in {1}.", "{0} views changed in {1}."],
            ["{0} rooms"] = ["One room", "{0} rooms"]
        });

    [Test]
    public async Task TextsAreTranslatedAndUnknownTextsStayEnglish()
    {
        await Assert.That(Russian.T("Close")).IsEqualTo("Закрыть");
        await Assert.That(Russian.T("Check")).IsEqualTo("Проверка");
        await Assert.That(Russian.T("Check", "verb")).IsEqualTo("Проверить");
        await Assert.That(Russian.T("Close", "adjective")).IsEqualTo("Close");
        await Assert.That(Russian.F("The view {0} on sheet {1} was not found.", "Plan {1}", "A1")).IsEqualTo("На листе A1 нет вида Plan {1}.");
        await Assert.That(Russian.N("{0} view changed in {1}.", "{0} views changed in {1}.", 3, "Tower")).IsEqualTo("3 вида изменено в Tower.");
        await Assert.That(Russian.N("{0} door", "{0} doors", 1)).IsEqualTo("1 door");
    }

    [Test]
    public async Task EnglishIsReturnedUnchanged()
    {
        var english = LanguageCatalogue.English;
        await Assert.That(english.T("Close {braces}", "verb")).IsEqualTo("Close {braces}");
        await Assert.That(english.F("No values {here}")).IsEqualTo("No values {here}");
        await Assert.That(english.F("Restart {0}.", "Cursor")).IsEqualTo("Restart Cursor.");
        await Assert.That(english.N("{0} view", "{0} views", 1)).IsEqualTo("1 view");
        await Assert.That(english.N("{0} view", "{0} views", 0)).IsEqualTo("0 views");
        var message = "Failed: x\r\n";
        await Assert.That(ReferenceEquals(english.Message(message), message)).IsTrue();
    }

    [Test]
    [Arguments("Close", "Закрыть")]
    [Arguments("Failed: C:\\Models\\{0}.rvt", "Не получилось: C:\\Models\\{0}.rvt")]
    [Arguments("Failed: the file A.rvt is locked.", "Файл A.rvt занят.")]
    [Arguments("The view Plan on sheet A1 was not found.", "На листе A1 нет вида Plan.")]
    [Arguments("Failed: Restart the app.", "Не получилось: Перезапустите приложение.")]
    [Arguments("Failed: Close", "Не получилось: Close")]
    [Arguments("The view Check on sheet Close was not found.", "На листе Close нет вида Check.")]
    [Arguments("x. Testing... Testing... Restart the app.", "x. Проверяю... Проверяю... Перезапустите приложение.")]
    [Arguments("x. Testing... Testing... Testing... Testing... Testing...",
        "x. Testing... Проверяю... Проверяю... Проверяю... Проверяю...")]
    [Arguments("Merge this:\n{\n  \"a\": 1\n}", "Добавьте это:\n{\n  \"a\": 1\n}")]
    [Arguments("1 view changed in Tower.", "1 вид изменён в Tower.")]
    [Arguments("22 views changed in Tower.", "22 вида изменено в Tower.")]
    [Arguments("5 views changed in Tower. Restart the app.", "5 видов изменено в Tower. Перезапустите приложение.")]
    [Arguments("Unknown sentence. Restart the app.", "Unknown sentence. Перезапустите приложение.")]
    [Arguments("One room", "1 помещение")]
    [Arguments("5 rooms", "5 помещений")]
    [Arguments("Close\r\nUnknown line\r\n\r\nFailed: x\r\n", "Закрыть\r\nUnknown line\r\n\r\nНе получилось: x\r\n")]
    public async Task AFinishedEnglishTextIsRecognized(string english, string expected) =>
        await Assert.That(Russian.Message(english)).IsEqualTo(expected);

    [Test]
    [Arguments("")]
    [Arguments("Closed")]
    [Arguments("close")]
    [Arguments("Name: value")]
    [Arguments("Several rooms")]
    [Arguments("Please note. Failed: x")]
    public async Task AnUnknownTextStaysUnchanged(string text) => await Assert.That(Russian.Message(text)).IsEqualTo(text);

    [Test]
    public async Task ALongTextIsHandledQuickly()
    {
        var unknown = new string('x', 100_000);
        var nearMatch = "The view " + string.Concat(Enumerable.Repeat(" on sheet ", 10_000)) + "was not foun";
        var repeated = string.Concat(Enumerable.Repeat("Testing... ", 10_000)) + "Testing...";
        var watch = Stopwatch.StartNew();
        await Assert.That(Russian.Message(repeated)).IsEqualTo(repeated);
        await Assert.That(Russian.Message(unknown)).IsEqualTo(unknown);
        await Assert.That(Russian.Message(nearMatch)).IsEqualTo(nearMatch);
        await Assert.That(Russian.Message("Failed: " + unknown)).IsEqualTo("Не получилось: " + unknown);
        await Assert.That(watch.Elapsed).IsLessThan(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task EveryLanguageFileIsValid()
    {
        var englishPlurals = LanguageFile.Read("en").Plurals;
        foreach (var language in Loc.Languages)
        {
            var file = LanguageFile.Read(language.Code);
            await Assert.That(file.Language).IsEqualTo(language.Code);
            await Assert.That(file.Name).IsEqualTo(language.Name);
            foreach (var (english, translation) in file.Strings) await AssertTranslation(language.Code, english, translation);
            foreach (var (english, forms) in file.Plurals)
            {
                await Assert.That(englishPlurals.ContainsKey(english)).IsTrue().Because($"{language.Code}: {english}");
                await Assert.That(forms.Length).IsEqualTo(PluralRules.FormCount(language.Code)).Because($"{language.Code}: {english}");
                if (language.Code == "en") continue;
                foreach (var form in forms) await AssertTranslation(language.Code, english, form);
            }
        }
    }

    [Test]
    public async Task AnEmbeddedLanguageTranslatesItsTextsAndMessages()
    {
        var russian = LanguageCatalogue.Load("ru");
        await Assert.That(russian.T("Close")).IsEqualTo("Закрыть");
        await Assert.That(russian.Message("Expected ':' at offset 12.")).IsEqualTo("В позиции 12 ожидался символ «:».");
        await Assert.That(() => LanguageCatalogue.Load("tlh")).Throws<ArgumentException>();
    }

    private static async Task AssertTranslation(string language, string english, string translation)
    {
        await Assert.That(translation).IsNotEmpty().Because($"{language}: {english}");
        await Assert.That(Placeholders(translation)).IsEqualTo(Placeholders(english)).Because($"{language}: {english}");
    }

    private static string Placeholders(string text) =>
        string.Join(" ", Regex.Matches(text, @"\{\d+(?:[,:][^{}]*)?\}").Select(match => match.Value).Distinct().Order(StringComparer.Ordinal));
}
