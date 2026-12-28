using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace RevitModelMcp.Core.Localization;

/// <summary>One language of the interface.</summary>
/// <param name="Code">The code used in the setting and in the file name.</param>
/// <param name="Name">The name of the language in that language.</param>
/// <param name="RevitLanguages">The names of Revit's <c>LanguageType</c> that use it.</param>
public sealed record InterfaceLanguage(string Code, string Name, params string[] RevitLanguages);

/// <summary>Translates the interface. The English text is the key; English output is never looked up or changed.</summary>
public static class Loc
{
    private static volatile LanguageCatalogue _current = LanguageCatalogue.English;

    /// <summary>Every interface language, in the order of the language list.</summary>
    public static IReadOnlyList<InterfaceLanguage> Languages { get; } = Array.AsReadOnly<InterfaceLanguage>(
    [
        new("en", "English", "English_USA", "English_GB"),
        new("uk", "Українська"),
        new("ru", "Русский", "Russian"),
        new("de", "Deutsch", "German"),
        new("es", "Español", "Spanish"),
        new("cs", "Čeština", "Czech"),
        new("fr", "Français", "French"),
        new("it", "Italiano", "Italian"),
        new("pl", "Polski", "Polish"),
        new("pt-BR", "Português (Brasil)", "Brazilian_Portuguese"),
        new("zh-Hans", "简体中文", "Chinese_Simplified"),
        new("ja", "日本語", "Japanese"),
        new("ko", "한국어", "Korean")
    ]);

    /// <summary>The code of the language in use.</summary>
    public static string Language => _current.Language;

    /// <summary>Translates a text.</summary>
    /// <param name="text">The English text.</param>
    /// <param name="context">Tells two meanings of the same English text apart.</param>
    public static string T(string text, string? context = null) => _current.T(text, context);

    /// <summary>Translates a text with values.</summary>
    public static string F(string text, params object?[] values) => _current.F(text, values);

    /// <summary>Translates a text that depends on a count. <c>{0}</c> is the count, further values start at <c>{1}</c>.</summary>
    public static string N(string one, string many, long count, params object?[] more) => _current.N(one, many, count, more);

    /// <summary>Returns the English text and marks it for translation by <see cref="Message" /> where a person reads it.</summary>
    public static string Source(string text, params object?[] values) => LanguageCatalogue.English.F(text, values);

    /// <summary>Returns the English text for a count and marks it for translation by <see cref="Message" />.</summary>
    public static string SourceN(string one, string many, long count, params object?[] more) =>
        LanguageCatalogue.English.N(one, many, count, more);

    /// <summary>Translates a finished English text. An unknown text is returned unchanged.</summary>
    [return: NotNullIfNotNull(nameof(english))]
    public static string? Message(string? english) => english is null ? null : _current.Message(english);

    /// <summary>Selects the language. Called once, before any text is created.</summary>
    public static void Use(string language) => _current = LanguageCatalogue.Load(language);

    /// <summary>The language of the setting, else the language of Revit, else English.</summary>
    /// <param name="setting">A language code; anything else means the language of Revit.</param>
    /// <param name="revitLanguage">The name of Revit's <c>LanguageType</c>.</param>
    public static string Resolve(string? setting, string? revitLanguage) =>
        Known(setting) ?? Languages.FirstOrDefault(language => language.RevitLanguages.Contains(revitLanguage))?.Code ?? "en";

    /// <summary>The language of the setting, else the closest language to a culture, else English.</summary>
    public static string Resolve(string? setting, CultureInfo culture)
    {
        if (Known(setting) is { } chosen) return chosen;
        for (var current = culture; current.Name.Length != 0; current = current.Parent)
            if (Known(current.Name == "pt" ? "pt-BR" : current.Name) is { } code) return code;
        return "en";
    }

    /// <summary>The code of a supported language in its usual spelling, or null.</summary>
    internal static string? Known(string? code) =>
        Languages.FirstOrDefault(language => string.Equals(language.Code, code, StringComparison.OrdinalIgnoreCase))?.Code;
}
