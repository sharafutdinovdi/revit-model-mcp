using System.Globalization;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tests.Control;

namespace RevitModelMcp.Core.Tests.Localization;

public sealed class LocTests
{
    [Test]
    public async Task EveryRevitLanguageHasTheExpectedInterfaceLanguage()
    {
        var expected = new Dictionary<string, string>
        {
            ["English_USA"] = "en",
            ["English_GB"] = "en",
            ["Russian"] = "ru",
            ["German"] = "de",
            ["Spanish"] = "es",
            ["Czech"] = "cs",
            ["French"] = "fr",
            ["Italian"] = "it",
            ["Polish"] = "pl",
            ["Brazilian_Portuguese"] = "pt-BR",
            ["Chinese_Simplified"] = "zh-Hans",
            ["Japanese"] = "ja",
            ["Korean"] = "ko",
            ["Unknown"] = "en",
            ["Hungarian"] = "en",
            ["Chinese_Traditional"] = "en",
            ["Dutch"] = "en"
        };
        foreach (var (year, _, _) in RevitReferences.Years)
        {
            var type = RevitReferences.Load(year)[0].GetType("Autodesk.Revit.ApplicationServices.LanguageType", true)!;
            var names = type.GetFields().Where(field => field.IsLiteral).Select(field => field.Name).ToList();
            await Assert.That(names).IsNotEmpty();
            foreach (var name in names)
            {
                await Assert.That(expected.ContainsKey(name)).IsTrue().Because($"{year}: {name}");
                await Assert.That(Loc.Resolve(null, name)).IsEqualTo(expected[name]).Because($"{year}: {name}");
            }
        }
    }

    [Test]
    [Arguments("uk", "German", "uk")]
    [Arguments("PT-br", "German", "pt-BR")]
    [Arguments("en", "Russian", "en")]
    [Arguments("auto", "German", "de")]
    [Arguments("", "German", "de")]
    [Arguments("klingon", "German", "de")]
    [Arguments("auto", "Hungarian", "en")]
    [Arguments(null, null, "en")]
    public async Task TheSettingComesBeforeTheLanguageOfRevit(string? setting, string? revitLanguage, string expected) =>
        await Assert.That(Loc.Resolve(setting, revitLanguage)).IsEqualTo(expected);

    [Test]
    [Arguments("uk-UA", "uk")]
    [Arguments("ru-RU", "ru")]
    [Arguments("en-GB", "en")]
    [Arguments("pt-BR", "pt-BR")]
    [Arguments("pt-PT", "pt-BR")]
    [Arguments("zh-CN", "zh-Hans")]
    [Arguments("zh-TW", "en")]
    [Arguments("hu-HU", "en")]
    public async Task TheWindowsLanguageIsUsedOutsideRevit(string culture, string expected)
    {
        await Assert.That(Loc.Resolve(null, CultureInfo.GetCultureInfo(culture))).IsEqualTo(expected);
        await Assert.That(Loc.Resolve("ko", CultureInfo.GetCultureInfo(culture))).IsEqualTo("ko");
    }

    [Test]
    [Arguments("ru", "0:2 1:0 2:1 4:1 5:2 11:2 12:2 14:2 21:0 22:1 25:2 101:0 111:2 112:2 122:1")]
    [Arguments("uk", "0:2 1:0 3:1 5:2 11:2 21:0 34:1 114:2")]
    [Arguments("pl", "0:2 1:0 2:1 4:1 5:2 12:2 21:2 22:1 112:2")]
    [Arguments("cs", "0:2 1:0 2:1 4:1 5:2 21:2 22:2")]
    [Arguments("fr", "0:0 1:0 2:1 21:1")]
    [Arguments("pt-BR", "0:0 1:0 2:1")]
    [Arguments("de", "0:1 1:0 2:1 21:1")]
    [Arguments("ja", "0:0 1:0 2:0")]
    public async Task ACountSelectsItsPluralForm(string language, string cases)
    {
        foreach (var item in cases.Split(' '))
        {
            var parts = item.Split(':');
            await Assert.That(PluralRules.Form(language, long.Parse(parts[0]))).IsEqualTo(int.Parse(parts[1])).Because($"{language}: {parts[0]}");
        }
    }
}
