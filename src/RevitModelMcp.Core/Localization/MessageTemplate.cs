using System.Globalization;
using System.Text.RegularExpressions;

namespace RevitModelMcp.Core.Localization;

/// <summary>Recognizes a finished English text that was made from a template. Each search only moves forward, so a long text cannot stall it.</summary>
internal sealed class MessageTemplate
{
    private static readonly Regex Placeholder = new(@"\{(\d+)(?:[,:][^{}]*)?\}", RegexOptions.CultureInvariant);

    private readonly string[] _literals;
    private readonly int[] _slots;
    private readonly string[] _forms;
    private readonly bool _isPlural;
    private readonly int _valueCount;

    private MessageTemplate(string english, string[] forms, bool isPlural)
    {
        var literals = new List<string>();
        var slots = new List<int>();
        var start = 0;
        foreach (Match match in Placeholder.Matches(english))
        {
            literals.Add(Literal(english.Substring(start, match.Index - start)));
            slots.Add(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
            start = match.Index + match.Length;
        }
        literals.Add(Literal(english.Substring(start)));
        _literals = [.. literals];
        _slots = [.. slots];
        _forms = forms;
        _isPlural = isPlural;
        _valueCount = slots.Count == 0 ? 1 : slots.Max() + 1;
    }

    /// <summary>The templates of a language, the one with the longest fixed text first.</summary>
    /// <param name="strings">The translated texts.</param>
    /// <param name="plurals">The translated forms of the plural texts.</param>
    /// <param name="englishPlurals">The English forms of the plural texts; null when there are none.</param>
    internal static List<MessageTemplate> Compile(IReadOnlyDictionary<string, string> strings, IReadOnlyDictionary<string, string[]> plurals,
        IReadOnlyDictionary<string, string[]>? englishPlurals)
    {
        var templates = strings.Where(pair => Placeholder.IsMatch(pair.Key))
            .Select(pair => (English: pair.Key, Template: new MessageTemplate(pair.Key, [pair.Value], false)))
            .Concat(plurals.SelectMany(pair => englishPlurals!.TryGetValue(pair.Key, out var english) ? english : [pair.Key],
                (pair, english) => (English: english, Template: new MessageTemplate(english, pair.Value, true))));
        // A template without a word, such as "{0}: {1}", would match texts that nobody marked.
        return templates.Where(item => item.Template._literals.Any(literal => literal.Any(char.IsLetter)))
            .OrderByDescending(item => item.Template._literals.Sum(literal => literal.Length))
            .ThenBy(item => item.English, StringComparer.Ordinal)
            .Select(item => item.Template).ToList();
    }

    /// <summary>The translation of a text made from this template, or null.</summary>
    /// <param name="text">The finished English text.</param>
    /// <param name="language">The language of the forms.</param>
    /// <param name="strings">Translates a value that is a known sentence. A single word stays as it is, because it can be a name that the user chose.</param>
    internal string? Translate(string text, string language, IReadOnlyDictionary<string, string> strings)
    {
        var first = _literals[0];
        if (!text.StartsWith(first, StringComparison.Ordinal)) return null;
        var values = new string?[_valueCount];
        if (_slots.Length == 0)
        {
            if (text.Length != first.Length) return null;
        }
        else
        {
            var last = _literals[_literals.Length - 1];
            var end = text.Length - last.Length;
            var position = first.Length;
            if (end < position || !text.EndsWith(last, StringComparison.Ordinal)) return null;
            for (var index = 0; index < _slots.Length; index++)
            {
                var next = index == _slots.Length - 1 ? end : text.IndexOf(_literals[index + 1], position, end - position, StringComparison.Ordinal);
                if (next < 0) return null;
                var value = text.Substring(position, next - position);
                if (values[_slots[index]] is { } known && known != value) return null;
                values[_slots[index]] = value;
                position = next + _literals[index + 1].Length;
            }
        }

        var form = 0;
        if (_isPlural)
        {
            if (!long.TryParse(values[0] ??= "1", NumberStyles.Number, CultureInfo.CurrentCulture, out var count)) return null;
            form = PluralRules.Form(language, count);
        }
        for (var index = 0; index < values.Length; index++)
            if (values[index] is { Length: > 0 } value && ".…!?".IndexOf(value[value.Length - 1]) >= 0 &&
                strings.TryGetValue(value, out var translation)) values[index] = translation;
        return string.Format(CultureInfo.CurrentCulture, _forms[form], values);
    }

    private static string Literal(string text) => text.Replace("{{", "{").Replace("}}", "}");
}
