using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

public static class CodeSource
{
    private static readonly Regex ScriptClass = new(@"\bpublic\s+static\s+class\s+Script\b", RegexOptions.Compiled);

    internal sealed record AssemblyReference(string Identity, string Location, bool DefinesRevitExtensions = false);

    internal static IReadOnlyList<AssemblyReference> SelectReferences(
        IEnumerable<AssemblyReference> candidates, IReadOnlyList<AssemblyReference> boundAssemblies)
    {
        if (candidates is null) throw new ArgumentNullException(nameof(candidates));
        if (boundAssemblies is null) throw new ArgumentNullException(nameof(boundAssemblies));
        var extensionOwner = boundAssemblies.Single(reference => reference.DefinesRevitExtensions);
        var preferred = boundAssemblies.ToDictionary(reference => new AssemblyName(reference.Identity).Name!,
            StringComparer.OrdinalIgnoreCase);
        return boundAssemblies.Concat(candidates)
            .Where(reference => !reference.DefinesRevitExtensions ||
                string.Equals(reference.Location, extensionOwner.Location, StringComparison.OrdinalIgnoreCase))
            .GroupBy(reference => new AssemblyName(reference.Identity).Name!, StringComparer.OrdinalIgnoreCase)
            .Select(group => preferred.TryGetValue(group.Key, out var bound) ? bound : group.First())
            .ToList();
    }

    public static bool IsCompilationUnit(string code) => ScriptClass.IsMatch(code);

    internal static void ValidateDisplayText(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character is '\t' or '\n' or '\r') continue;
            if (char.IsControl(character) || character is '\u2028' or '\u2029' ||
                char.IsLowSurrogate(character) ||
                char.IsHighSurrogate(character) && (index + 1 == value.Length || !char.IsLowSurrogate(value[index + 1])) ||
                CharUnicodeInfo.GetUnicodeCategory(value, index) == UnicodeCategory.Format)
                throw new InvalidDataException(Loc.Source("Source or review text contains an unsupported character at position {0}.", index + 1));
            if (char.IsHighSurrogate(character)) index++;
        }
    }

    /// <summary>The limit for submitted code when the caller sets none.</summary>
    public const int DefaultMaxSeconds = 600;

    public static bool CancellationRequested(bool requested, TimeSpan elapsed, int? maxSeconds) =>
        requested || maxSeconds.HasValue && elapsed.TotalSeconds >= maxSeconds.Value;

    public static void ThrowIfCancellationRequested(bool requested, TimeSpan elapsed, int? maxSeconds)
    {
        if (requested)
            throw new OperationCanceledException(Loc.Source("Script cancelled after {0} seconds.",
                elapsed.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)));
        if (maxSeconds.HasValue && elapsed.TotalSeconds >= maxSeconds.Value)
            throw new OperationCanceledException(Loc.Source("Script exceeded max_seconds={0} after {1} seconds.",
                maxSeconds.Value, elapsed.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)));
    }

    /// <summary>Returns the cancellation behind a failed wait on script tasks, or the exception itself.</summary>
    internal static Exception ScriptFailure(Exception exception) =>
        exception is AggregateException waited && waited.Flatten().InnerExceptions is { Count: > 0 } causes &&
        causes.All(cause => cause is OperationCanceledException) ? causes[0] : exception;

    /// <summary>True when a script stopped because it, or every task it waited for, was cancelled.</summary>
    public static bool IsCancellation(Exception exception) => ScriptFailure(exception) is OperationCanceledException;

    /// <summary>True when a static constructor or static field initializer failed. Such a type stays broken in its loaded assembly.</summary>
    internal static bool IsFailedInitializer(Exception exception) =>
        exception is TypeInitializationException ||
        exception is AggregateException several && several.InnerExceptions.Any(IsFailedInitializer) ||
        exception.InnerException is not null && IsFailedInitializer(exception.InnerException);

    /// <summary>Part of every cache key. Change it when the compiler options or the source rewriting change.</summary>
    public const string CompilerVersion = "2";

    /// <summary>Identifies one build of a script. It is the cache key and the compilationHash that responses report.</summary>
    public static string CacheKey(string code, string transaction, int? revitYear) => CodeHash(string.Join("\0",
        CompilerVersion, (revitYear ?? 0).ToString(CultureInfo.InvariantCulture), transaction, code));

    /// <summary>True for diagnostics whose unresolved name can be looked up in the Revit API.</summary>
    public static bool HasNearMatches(string id) => id is "CS1061" or "CS0117" or "CS0246";

    /// <summary>Extracts the unresolved type or member name for an API lookup, or null when none can be found.</summary>
    public static string? UnresolvedSymbol(string id, string? spanText, string message)
    {
        if (!HasNearMatches(id)) return null;
        var name = LastIdentifier(spanText);
        if (name is not null) return name;
        var quoted = Regex.Matches(message ?? string.Empty, "'([^']+)'");
        if (quoted.Count == 0) return null;
        // CS0246 names the type first; CS1061 and CS0117 name the member last.
        return LastIdentifier(quoted[id == "CS0246" ? 0 : quoted.Count - 1].Groups[1].Value);
    }

    /// <summary>Names the revit_api_lookup call that lists what an unresolved name could have been.</summary>
    public static string LookupHint(string symbol, string? receiver) =>
        receiver is not null && (receiver.StartsWith("Autodesk.Revit.", StringComparison.Ordinal) || receiver == "RevitModelMcp.Control.ScriptContext")
            ? $"Call revit_api_lookup with query=\"{receiver}\", kind=\"member\" and include_inherited=true."
            : $"Call revit_api_lookup with query=\"{symbol}\".";

    internal static string? LastIdentifier(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var generic = text!.IndexOf('<');
        var plain = generic >= 0 ? text.Substring(0, generic) : text;
        var name = plain.Substring(plain.LastIndexOf('.') + 1).Trim();
        return name.Length > 0 && name.Length <= 200 && name.All(character => char.IsLetterOrDigit(character) || character == '_')
            ? name : null;
    }

    public static string CodeHash(string code)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(code)))
            .Replace("-", "").ToLowerInvariant();
    }

    public static string FirstLine(string code) => code.Split(['\r', '\n'])
        .Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? string.Empty;

    public static string BuildSource(string code)
    {
        const string common = "using RevitModelMcp.Control;\n";
        if (IsCompilationUnit(code)) return common + "#line 1 \"submitted.cs\"\n" + code;

        const string imports = "using System;\nusing System.Collections.Generic;\nusing System.Linq;\nusing System.Text;\n" +
                               "using Autodesk.Revit.DB;\nusing Autodesk.Revit.DB.Architecture;\n" +
                               "using Autodesk.Revit.DB.Structure;\nusing Autodesk.Revit.DB.Mechanical;\n" +
                               "using Autodesk.Revit.DB.Plumbing;\nusing Autodesk.Revit.DB.Electrical;\n" +
                               "using Autodesk.Revit.UI;\nusing Autodesk.Revit.UI.Selection;\n";
        return common + imports + "public static class Script { public static object Execute(ScriptContext ctx) {\n" +
               "#line 1 \"submitted.cs\"\n" + code + "\n#line default\n} }";
    }
}

[DataContract]
public sealed class CodeDiagnostic
{
    [DataMember(Name = "line")] public int Line { get; init; }
    [DataMember(Name = "column")] public int Column { get; init; }
    [DataMember(Name = "id")] public string Id { get; init; } = string.Empty;
    [DataMember(Name = "message")] public string Message { get; init; } = string.Empty;
    [DataMember(Name = "nearMatches", EmitDefaultValue = false)] public List<Models.ApiNearMatch>? NearMatches { get; init; }
    [DataMember(Name = "hint", EmitDefaultValue = false)] public string? Hint { get; init; }
}

public static class CodeResultLimiter
{
    internal const int MaximumInlineSize = 262144;
    public static string ToJson(object? value)
    {
        var builder = new StringBuilder();
        WriteJson(builder, value);
        return builder.ToString();
    }

    /// <summary>Text for result windows: strings render as-is with real line breaks; objects and arrays render as indented JSON.</summary>
    public static string ToDisplayText(object? value) => value is string text ? text : Indent(ToJson(value));

    // Core targets net48 without System.Text.Json, so re-indent the compact JSON text directly.
    private static string Indent(string json)
    {
        if (json.Length < 2 || (json[0] != '{' && json[0] != '['))
        {
            return json;
        }

        var builder = new StringBuilder(json.Length * 2);
        var depth = 0;
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (inString)
            {
                builder.Append(c);
                if (c == '\\' && i + 1 < json.Length)
                {
                    builder.Append(json[++i]);
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    builder.Append(c);
                    break;
                case '{':
                case '[':
                    var close = c == '{' ? '}' : ']';
                    if (i + 1 < json.Length && json[i + 1] == close)
                    {
                        builder.Append(c).Append(close);
                        i++;
                        break;
                    }

                    depth++;
                    builder.Append(c).Append('\n').Append(' ', depth * 2);
                    break;
                case '}':
                case ']':
                    depth--;
                    builder.Append('\n').Append(' ', depth * 2).Append(c);
                    break;
                case ',':
                    builder.Append(c).Append('\n').Append(' ', depth * 2);
                    break;
                case ':':
                    builder.Append(": ");
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.ToString();
    }

    internal static void WriteJson(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("null");
                break;
            case string text:
                builder.Append('"');
                foreach (var character in text)
                {
                    switch (character)
                    {
                        case '"': builder.Append("\\\""); break;
                        case '\\': builder.Append("\\\\"); break;
                        case '\n': builder.Append("\\n"); break;
                        case '\r': builder.Append("\\r"); break;
                        case '\t': builder.Append("\\t"); break;
                        default:
                            if (character < ' ') builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                            else builder.Append(character);
                            break;
                    }
                }
                builder.Append('"');
                break;
            case bool boolean:
                builder.Append(boolean ? "true" : "false");
                break;
            case double nonFiniteDouble when double.IsNaN(nonFiniteDouble) || double.IsInfinity(nonFiniteDouble):
            case float nonFiniteFloat when float.IsNaN(nonFiniteFloat) || float.IsInfinity(nonFiniteFloat):
                builder.Append("null");
                break;
            case IFormattable number:
                builder.Append(number.ToString(null, CultureInfo.InvariantCulture));
                break;
            case IDictionary dictionary:
                builder.Append('{');
                var firstProperty = true;
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (!firstProperty) builder.Append(',');
                    WriteJson(builder, FormatKey(entry.Key));
                    builder.Append(':');
                    WriteJson(builder, entry.Value);
                    firstProperty = false;
                }
                builder.Append('}');
                break;
            case IEnumerable items:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in items)
                {
                    if (!firstItem) builder.Append(',');
                    WriteJson(builder, item);
                    firstItem = false;
                }
                builder.Append(']');
                break;
            default:
                WriteJson(builder, value.ToString());
                break;
        }
    }

    /// <param name="skippedReads">Read after the value is materialized, because a lazy value can skip reads while it is enumerated.</param>
    public static CodeResult Limit(object? value, Func<object, object?> convertSpecial, Func<Models.SkippedReadDiagnostics?>? skippedReads = null)
    {
        var fullValue = Normalize(value, convertSpecial, [], 0);
        if (skippedReads?.Invoke() is { Count: > 0 } diagnostics)
            fullValue = new Dictionary<string, object?>
            {
                ["skipped"] = Normalize(diagnostics.Items, convertSpecial, [], 0),
                ["skippedCount"] = diagnostics.Count,
                ["value"] = fullValue
            };
        var fullJson = ToJson(fullValue);
        var reasons = new HashSet<string>();
        var retained = 0;
        var total = CountEntries(fullValue);
        var inline = Visit(fullValue, 0, ref retained, reasons);
        if (total == 0)
        {
            total = 1;
            retained = 1;
        }
        if (Encoding.UTF8.GetByteCount(ToJson(inline)) > MaximumInlineSize)
        {
            reasons.Add("inlineSize");
            inline = null;
            retained = 0;
        }
        return new CodeResult
        {
            Value = inline,
            Truncated = reasons.Count > 0,
            RetainedCount = retained,
            OmittedCount = total - retained,
            Reasons = reasons.OrderBy(reason => reason, StringComparer.Ordinal).ToList(),
            FullJson = reasons.Count > 0 ? fullJson : null
        };
    }

    private static object? Normalize(object? value, Func<object, object?> convertSpecial, List<object> ancestors, int depth)
    {
        if (value is null or string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
            return value;
        if (depth >= 128 || ancestors.Any(ancestor => ReferenceEquals(ancestor, value)))
            throw new InvalidOperationException(Loc.Source("Result serialization does not support cycles or nesting of 128 levels."));
        ancestors.Add(value);
        try
        {
            var converted = convertSpecial(value);
            if (!ReferenceEquals(converted, value))
                return Normalize(converted, convertSpecial, ancestors, depth + 1);
            if (value is IDictionary dictionary)
            {
                var result = new Dictionary<string, object?>();
                foreach (DictionaryEntry entry in dictionary)
                {
                    ScriptExecutionGuard.Check();
                    var key = FormatKey(entry.Key);
                    if (result.ContainsKey(key))
                        throw new InvalidOperationException(Loc.Source("Result dictionary keys collide after string conversion."));
                    result.Add(key, Normalize(entry.Value, convertSpecial, ancestors, depth + 1));
                }
                return result;
            }
            if (value is IEnumerable sequence)
            {
                var result = new List<object?>();
                foreach (var item in sequence)
                {
                    ScriptExecutionGuard.Check();
                    result.Add(Normalize(item, convertSpecial, ancestors, depth + 1));
                }
                return result;
            }
            var type = value.GetType();
            if (type.IsClass && type.Assembly.GetName().Name is not ("RevitAPI" or "RevitAPIUI") &&
                !(type.Namespace?.StartsWith("Autodesk.Revit.", StringComparison.Ordinal) ?? false) &&
                !(type.Namespace?.StartsWith("System.", StringComparison.Ordinal) ?? false) &&
                type.Namespace != "System")
            {
                var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .Where(property => property.GetMethod?.IsPublic == true && property.GetIndexParameters().Length == 0);
                var result = new Dictionary<string, object?>();
                foreach (var property in properties)
                    result.Add(property.Name, Normalize(property.GetValue(value), convertSpecial, ancestors, depth + 1));
                if (result.Count > 0) return result;
            }
            return value.ToString();
        }
        finally
        {
            ancestors.RemoveAt(ancestors.Count - 1);
        }
    }

    private static int CountEntries(object? value) => value switch
    {
        Dictionary<string, object?> dictionary => dictionary.Sum(entry => 1 + CountEntries(entry.Value)),
        List<object?> sequence => sequence.Sum(item => 1 + CountEntries(item)),
        _ => 0
    };

    private static object? Visit(object? value, int depth, ref int retained, HashSet<string> reasons)
    {
        if (value is not Dictionary<string, object?> && value is not List<object?>) return value;
        if (depth >= 6 && CountEntries(value) > 0)
        {
            reasons.Add("depth");
            return null;
        }
        if (value is Dictionary<string, object?> dictionary)
        {
            var result = new Dictionary<string, object?>();
            foreach (var entry in dictionary)
            {
                if (retained >= 5000) { reasons.Add("itemBudget"); break; }
                retained++;
                result.Add(entry.Key, Visit(entry.Value, depth + 1, ref retained, reasons));
            }
            return result;
        }
        var items = new List<object?>();
        foreach (var item in (List<object?>)value!)
        {
            if (retained >= 5000) { reasons.Add("itemBudget"); break; }
            retained++;
            items.Add(Visit(item, depth + 1, ref retained, reasons));
        }
        return items;
    }

    private static string FormatKey(object? key) => key is IFormattable formattable
        ? formattable.ToString(null, CultureInfo.InvariantCulture) ?? "null"
        : key?.ToString() ?? "null";
}

public sealed class ScriptLog
{
    public const int MaximumLines = 2000;
    /// <summary>Same size as the inline return value limit.</summary>
    public const int MaximumCharacters = CodeResultLimiter.MaximumInlineSize;
    private const int HeadLines = MaximumLines / 2;
    private const int HeadCharacters = MaximumCharacters / 2;
    // The line between the two parts counts as one line and needs less than 64 characters.
    private const int TailLines = MaximumLines - HeadLines - 1;
    private const int TailCharacters = MaximumCharacters - HeadCharacters - 64;
    // Holds the whole log until a limit is reached, then only its first part.
    private readonly List<string> _lines = [];
    private readonly Queue<string> _tail = new();
    private int _characters;
    private int _tailCharacters;
    private long _totalLines;
    private long _totalCharacters;
    private bool _shortened;
    private bool _headCut;
    private bool _tailCut;

    /// <summary>A copy of the kept lines, because script tasks can log at the same time.</summary>
    public IReadOnlyList<string> Lines
    {
        get { lock (_lines) return KeptLines(); }
    }

    /// <summary>The number of lines that are missing or cut.</summary>
    public int OmittedCount
    {
        get { lock (_lines) return CountOmitted(); }
    }

    public void Add(string? message)
    {
        if (message is null) return;
        lock (_lines)
        {
            var start = 0;
            for (var index = 0; index <= message.Length; index++)
            {
                if (index < message.Length && message[index] is not ('\r' or '\n')) continue;
                if (index > start) AddLine(message, start, index - start);
                start = index + 1;
            }
        }
    }

    private void AddLine(string text, int start, int length)
    {
        _totalLines++;
        _totalCharacters += length;
        if (!_shortened)
        {
            if (_lines.Count < MaximumLines && length <= MaximumCharacters - _characters)
            {
                _lines.Add(text.Substring(start, length));
                _characters += length;
                return;
            }
            Shorten();
            if (_tail.Count == 0 && !_headCut && _lines.Count < HeadLines)
            {
                var cut = AddCutLineToHead(text, start, length);
                AddToTail(text, start + cut, length - cut, cut > 0);
                return;
            }
        }
        AddToTail(text, start, length, false);
    }

    /// <summary>Keeps the first part in place and moves the rest to the tail, which then drops its oldest lines.</summary>
    private void Shorten()
    {
        _shortened = true;
        var count = 0;
        _characters = 0;
        while (count < _lines.Count && count < HeadLines && _lines[count].Length <= HeadCharacters - _characters)
            _characters += _lines[count++].Length;
        var rest = _lines.GetRange(count, _lines.Count - count);
        _lines.RemoveRange(count, rest.Count);
        for (var index = 0; index < rest.Count; index++)
        {
            var cut = index == 0 && count < HeadLines ? AddCutLineToHead(rest[0], 0, rest[0].Length) : 0;
            AddToTail(rest[index], cut, rest[index].Length - cut, cut > 0);
        }
    }

    private int AddCutLineToHead(string text, int start, int length)
    {
        var cut = Math.Min(length, HeadCharacters - _characters);
        if (cut > 0 && cut < length && char.IsHighSurrogate(text[start + cut - 1])) cut--;
        if (cut == 0) return 0;
        _lines.Add(text.Substring(start, cut));
        _characters += cut;
        _headCut = true;
        return cut;
    }

    private void AddToTail(string text, int start, int length, bool cut)
    {
        if (length > TailCharacters)
        {
            start += length - TailCharacters;
            length = TailCharacters;
            if (char.IsLowSurrogate(text[start]))
            {
                start++;
                length--;
            }
            cut = true;
            _tail.Clear();
            _tailCharacters = 0;
        }
        while (_tail.Count >= TailLines || _tailCharacters + length > TailCharacters)
        {
            _tailCharacters -= _tail.Dequeue().Length;
            _tailCut = false;
        }
        // A cut line is always the first line of the tail.
        if (_tail.Count == 0) _tailCut = cut;
        _tail.Enqueue(text.Substring(start, length));
        _tailCharacters += length;
    }

    private int CountOmitted()
    {
        if (!_shortened) return 0;
        var whole = _lines.Count + _tail.Count - (_headCut ? 1 : 0) - (_tailCut ? 1 : 0);
        return (int)Math.Min(int.MaxValue, _totalLines - whole);
    }

    private List<string> KeptLines()
    {
        var lines = new List<string>(_lines.Count + _tail.Count + 1);
        lines.AddRange(_lines);
        if (!_shortened) return lines;
        lines.Add($"\u2026 {_totalCharacters - _characters - _tailCharacters} characters left out \u2026");
        lines.AddRange(_tail);
        return lines;
    }

    public void ApplyTo(ActionResultData result)
    {
        lock (_lines)
        {
            result.Log = KeptLines();
            result.LogOmittedCount = CountOmitted();
        }
    }

    public static string TruncationReason(int omittedCount) =>
        $"Script log truncated: {omittedCount} lines omitted or cut in the middle " +
        $"(limit of {MaximumLines} lines and {MaximumCharacters} characters).";
}

[DataContract]
public sealed record CodeResult
{
    [IgnoreDataMember] public object? Value { get; init; }
    [IgnoreDataMember] public string? FullJson { get; init; }
    [DataMember(Name = "truncated")] public bool Truncated { get; init; }
    [DataMember(Name = "retainedCount")] public int RetainedCount { get; init; }
    [DataMember(Name = "omittedCount")] public int OmittedCount { get; init; }
    [DataMember(Name = "reasons")] public List<string> Reasons { get; init; } = [];
}
