using System.Globalization;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace RevitModelMcp.Core.Localization;

/// <summary>An embedded language file.</summary>
[DataContract]
internal sealed record LanguageFile
{
    [DataMember(Name = "language")] public string Language { get; init; } = "";
    [DataMember(Name = "name")] public string Name { get; init; } = "";
    [DataMember(Name = "strings")] public Dictionary<string, string> Strings { get; init; } = [];
    [DataMember(Name = "plurals")] public Dictionary<string, string[]> Plurals { get; init; } = [];

    internal static LanguageFile Read(string language)
    {
        using var stream = typeof(LanguageFile).Assembly.GetManifestResourceStream($"RevitModelMcp.Core.Localization.{language}.json")
            ?? throw new ArgumentException($"There is no interface language '{language}'.", nameof(language));
        var serializer = new DataContractJsonSerializer(typeof(LanguageFile), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
        return (LanguageFile)serializer.ReadObject(stream)!;
    }
}

/// <summary>The texts of one language.</summary>
internal sealed class LanguageCatalogue
{
    private readonly Dictionary<string, string> _strings;
    private readonly Dictionary<string, string[]> _plurals;
    private readonly Lazy<List<MessageTemplate>> _templates;

    /// <param name="file">The translations.</param>
    /// <param name="englishPlurals">The English forms of the plural texts: one and many.</param>
    internal LanguageCatalogue(LanguageFile file, Func<IReadOnlyDictionary<string, string[]>> englishPlurals)
    {
        Language = file.Language;
        _strings = file.Strings;
        _plurals = file.Plurals;
        _templates = new(() => MessageTemplate.Compile(_strings, _plurals, _plurals.Count == 0 ? null : englishPlurals()));
    }

    internal static LanguageCatalogue English { get; } = new(new LanguageFile { Language = "en" }, () => new Dictionary<string, string[]>());

    internal string Language { get; }

    private bool IsEnglish => Language == "en";

    private const int LongestAddedSentence = 300;
    private const int MostAddedSentences = 4;
    private const int LongestTextWithAddedSentences = 4000;

    internal static LanguageCatalogue Load(string language)
    {
        if (language == "en") return English;
        // Read here, so a broken file fails in Load and not in a later message.
        var englishPlurals = LanguageFile.Read("en").Plurals;
        return new(LanguageFile.Read(language), () => englishPlurals);
    }

    internal string T(string text, string? context = null) =>
        !IsEnglish && _strings.TryGetValue(context is null ? text : text + " @" + context, out var translation) ? translation : text;

    internal string F(string text, params object?[] values)
    {
        var template = T(text);
        return values.Length == 0 ? template : string.Format(CultureInfo.CurrentCulture, template, values);
    }

    internal string N(string one, string many, long count, params object?[] more)
    {
        var template = !IsEnglish && _plurals.TryGetValue(many, out var forms) ? forms[PluralRules.Form(Language, count)] : count == 1 ? one : many;
        return string.Format(CultureInfo.CurrentCulture, template, [count, .. more]);
    }

    internal string Message(string english)
    {
        if (IsEnglish || english.Length == 0) return english;
        if (Find(english) is { } whole) return whole;
        if (english.IndexOf('\n') < 0) return english;

        var result = new StringBuilder(english.Length);
        for (var start = 0; start <= english.Length;)
        {
            var end = english.IndexOf('\n', start);
            if (end < 0) end = english.Length;
            var textEnd = end > start && english[end - 1] == '\r' ? end - 1 : end;
            var line = english.Substring(start, textEnd - start);
            result.Append(line.Length == 0 ? line : Find(line) ?? line).Append(english, textEnd, Math.Min(end + 1, english.Length) - textEnd);
            start = end + 1;
        }
        return result.ToString();
    }

    private string? Find(string english)
    {
        var rest = english;
        var added = "";
        for (var count = 0; ; count++)
        {
            if (_strings.TryGetValue(rest, out var exact)) return exact + added;
            // A fixed sentence added after another one, before a template takes it as a value.
            if (count == MostAddedSentences || english.Length > LongestTextWithAddedSentences ||
                AddedSentence(rest) is not { } sentence) break;
            added = " " + sentence.Translation + added;
            rest = rest.Substring(0, sentence.Start);
        }
        foreach (var template in _templates.Value)
            if (template.Translate(rest, Language, _strings) is { } translation) return translation + added;
        return added.Length == 0 ? null : rest + added;
    }

    /// <summary>The known sentence at the end of a text, and the length of the text before it.</summary>
    private (int Start, string Translation)? AddedSentence(string text)
    {
        for (var stop = text.LastIndexOf(". ", StringComparison.Ordinal);
             stop > 0 && text.Length - stop <= LongestAddedSentence;
             stop = text.LastIndexOf(". ", stop - 1, StringComparison.Ordinal))
            if (_strings.TryGetValue(text.Substring(stop + 2), out var translation)) return (stop + 1, translation);
        return null;
    }
}
