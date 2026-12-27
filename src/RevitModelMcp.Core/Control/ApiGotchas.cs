using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

/// <summary>One Revit API pitfall loaded from gotchas.json. Members use the simple "Type.Member" form.</summary>
[DataContract]
public sealed record ApiGotcha
{
    [DataMember(Name = "ruleId")] public string RuleId { get; init; } = string.Empty;
    [DataMember(Name = "members")] public string[] Members { get; init; } = [];
    [DataMember(Name = "severity")] public string Severity { get; init; } = string.Empty;
    [DataMember(Name = "category")] public string Category { get; init; } = string.Empty;
    [DataMember(Name = "confidence")] public string Confidence { get; init; } = string.Empty;
    [DataMember(Name = "message")] public string Message { get; init; } = string.Empty;
    [DataMember(Name = "suggestedFix")] public string SuggestedFix { get; init; } = string.Empty;
    [DataMember(Name = "minRevitYear", EmitDefaultValue = false)] public int? MinRevitYear { get; init; }
    [DataMember(Name = "maxRevitYear", EmitDefaultValue = false)] public int? MaxRevitYear { get; init; }

    /// <summary>Text fallback pattern; semantic-only rules have none.</summary>
    [DataMember(Name = "pattern", EmitDefaultValue = false)] public string? Pattern { get; init; }

    [DataMember(Name = "unless", EmitDefaultValue = false)] public string? Unless { get; init; }
    [DataMember(Name = "transactionMode", EmitDefaultValue = false)] public string? TransactionMode { get; init; }

    public bool AppliesTo(int? revitYear) =>
        revitYear is not int year || (MinRevitYear is null || year >= MinRevitYear) && (MaxRevitYear is null || year <= MaxRevitYear);
}

/// <summary>
/// Registry of high-impact Revit API pitfalls that fail silently or surprise script authors, loaded from gotchas.json.
/// Lookup results and script scans only report them. The one exception is <see cref="RollbackRefusal" />.
/// </summary>
public static class ApiGotchas
{
    private const string ResourceName = "RevitModelMcp.Core.Control.gotchas.json";
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    public static IReadOnlyList<ApiGotcha> All { get; } = Load();

    private static readonly Dictionary<string, IReadOnlyList<ApiGotcha>> ByMember = IndexByMember();

    private static readonly (ApiGotcha Rule, Regex Pattern, Regex? Unless)[] Scannable = All
        .Where(rule => !string.IsNullOrEmpty(rule.Pattern))
        .Select(rule => (rule, new Regex(rule.Pattern!, RegexOptions.CultureInvariant, MatchTimeout),
            rule.Unless is null ? null : new Regex(rule.Unless, RegexOptions.CultureInvariant, MatchTimeout)))
        .ToArray();

    /// <summary>The only rule about a call that is missing, so no resolved symbol can report it.</summary>
    private const string MissingCallRuleId = "regenerate-before-geometry";

    /// <summary>The rule about a call that takes effect after the script returns, so no rollback covers it.</summary>
    private const string DeferredCallRuleId = "post-command-deferred";

    private static ApiGotcha[] Load()
    {
        using var resource = typeof(ApiGotchas).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The API gotcha rule resource is missing.");
        return (ApiGotcha[])new DataContractJsonSerializer(typeof(ApiGotcha[])).ReadObject(resource)!;
    }

    private static Dictionary<string, IReadOnlyList<ApiGotcha>> IndexByMember()
    {
        var index = new Dictionary<string, List<ApiGotcha>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in All)
            foreach (var member in rule.Members)
            {
                if (!index.TryGetValue(member, out var rules)) index[member] = rules = [];
                rules.Add(rule);
            }
        return index.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<ApiGotcha>)pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Returns the pitfalls for one API member, or null when none apply.</summary>
    public static List<ApiGotchaInfo>? ForMember(string typeName, string memberName, int? revitYear = null)
    {
        if (!ByMember.TryGetValue(typeName + "." + memberName, out var rules)) return null;
        List<ApiGotchaInfo>? found = null;
        foreach (var rule in rules)
            if (rule.AppliesTo(revitYear))
                (found ??= []).Add(new ApiGotchaInfo
                {
                    RuleId = rule.RuleId,
                    Message = rule.Message,
                    Severity = rule.Severity,
                    Category = rule.Category,
                    Confidence = rule.Confidence,
                    SuggestedFix = rule.SuggestedFix
                });
        return found;
    }

    /// <summary>
    /// Scans script source for known pitfalls after removing comments and string literals.
    /// Rules without a text pattern are semantic-only and are skipped here.
    /// The result is advisory: it never blocks or changes execution.
    /// </summary>
    public static List<ScriptWarning> ScanScript(string code, string? transactionMode = null, int? revitYear = null)
    {
        var warnings = new List<ScriptWarning>();
        if (string.IsNullOrEmpty(code)) return warnings;
        var source = StripCommentsAndStrings(code);
        foreach (var (rule, pattern, unless) in Scannable)
        {
            if (!rule.AppliesTo(revitYear) || rule.TransactionMode is string mode && mode != transactionMode) continue;
            try
            {
                var match = pattern.Match(source);
                if (!match.Success || unless?.IsMatch(source) == true) continue;
                var member = rule.Members.FirstOrDefault(item =>
                    Regex.IsMatch(match.Value, @"\b" + Regex.Escape(item.Substring(item.LastIndexOf('.') + 1)) + @"\b")) ?? rule.Members[0];
                warnings.Add(ToWarning(rule, member, LineOf(source, match.Index)));
            }
            catch (RegexMatchTimeoutException)
            {
            }
        }
        return warnings;
    }

    /// <summary>
    /// Adds the missing-call rule from the text scan to the semantic warnings. Every other rule was already decided
    /// from resolved symbols, so a text match for it would be a false positive.
    /// </summary>
    public static List<ScriptWarning> MergeWarnings(IEnumerable<ScriptWarning> semantic, string code, string? transactionMode, int? revitYear)
    {
        var merged = semantic.ToList();
        merged.AddRange(ScanScript(code, transactionMode, revitYear).Where(warning => warning.RuleId == MissingCallRuleId));
        return merged;
    }

    /// <summary>Explains why a script cannot start when its run must roll back, or returns null when it can.</summary>
    public static string? RollbackRefusal(IEnumerable<ScriptWarning> warnings) =>
        warnings.FirstOrDefault(warning => warning.RuleId == DeferredCallRuleId) is not { } deferred ? null
            : deferred.Line is int line
                ? Loc.Source("The script did not run: {0} on line {1} queues a command that Revit runs after the rollback, " +
                    "so a dry run or read-mode tool would still change Revit. Remove the call.", deferred.Member, line)
                : Loc.Source("The script did not run: {0} queues a command that Revit runs after the rollback, " +
                    "so a dry run or read-mode tool would still change Revit. Remove the call.", deferred.Member);

    /// <summary>Lists warnings as plain text for an approval window, or returns an empty string. The rule texts stay in English.</summary>
    public static string ReviewText(IReadOnlyCollection<ScriptWarning>? warnings) => warnings is not { Count: > 0 } ? string.Empty
        : "\n" + Loc.T("API warnings:") + string.Concat(warnings.Select(warning =>
            "\n- " + (warning.Line is int line
                ? Loc.F("Line {0}: {1}", line, $"{warning.Member} ({warning.RuleId}): {warning.Message}")
                : $"{warning.Member} ({warning.RuleId}): {warning.Message}")));

    /// <summary>Builds a warning for one rule; the semantic analyzer path supplies its own line and member.</summary>
    public static ScriptWarning ToWarning(ApiGotcha rule, string member, int? line) => new()
    {
        RuleId = rule.RuleId,
        Member = member,
        Message = rule.Message,
        Line = line,
        Severity = rule.Severity,
        Category = rule.Category,
        Confidence = rule.Confidence,
        SuggestedFix = rule.SuggestedFix
    };

    private static int LineOf(string source, int index)
    {
        var line = 1;
        for (var position = 0; position < index; position++)
            if (source[position] == '\n') line++;
        return line;
    }

    /// <summary>Replaces comments, string and character literals with spaces, keeping line breaks.</summary>
    public static string StripCommentsAndStrings(string code)
    {
        var output = new StringBuilder(code.Length);
        var index = 0;
        while (index < code.Length)
        {
            var current = code[index];
            var next = index + 1 < code.Length ? code[index + 1] : '\0';
            if (current == '/' && next == '/')
            {
                while (index < code.Length && code[index] != '\n') Blank(code[index++]);
            }
            else if (current == '/' && next == '*')
            {
                var end = code.IndexOf("*/", index + 2, StringComparison.Ordinal);
                var stop = end < 0 ? code.Length : end + 2;
                while (index < stop) Blank(code[index++]);
            }
            else if (LiteralStart(index) is var quote && quote >= 0)
            {
                var verbatim = code.IndexOf('@', index, quote - index) >= 0;
                var quotes = 0;
                while (code[quote] == '"' && quote + quotes < code.Length && code[quote + quotes] == '"') quotes++;
                if (quotes >= 3)
                {
                    var delimiter = new string('"', quotes);
                    var end = code.IndexOf(delimiter, quote + quotes, StringComparison.Ordinal);
                    var stop = end < 0 ? code.Length : end + quotes;
                    while (index < stop) Blank(code[index++]);
                    continue;
                }
                var terminator = code[quote];
                while (index <= quote) Blank(code[index++]);
                while (index < code.Length)
                {
                    var character = code[index];
                    if (!verbatim && character == '\\' && index + 1 < code.Length)
                    {
                        Blank(code[index++]);
                        Blank(code[index++]);
                        continue;
                    }
                    if (character == terminator)
                    {
                        if (verbatim && index + 1 < code.Length && code[index + 1] == terminator)
                        {
                            Blank(code[index++]);
                            Blank(code[index++]);
                            continue;
                        }
                        Blank(code[index++]);
                        break;
                    }
                    if (!verbatim && character == '\n') break;
                    Blank(code[index++]);
                }
            }
            else
            {
                output.Append(current);
                index++;
            }
        }
        return output.ToString();

        void Blank(char character) => output.Append(character is '\n' or '\r' ? character : ' ');

        int LiteralStart(int position)
        {
            if (code[position] is '"' or '\'') return position;
            var cursor = position;
            while (cursor < code.Length && cursor - position < 3 && code[cursor] is '@' or '$') cursor++;
            return cursor > position && cursor < code.Length && code[cursor] == '"' ? cursor : -1;
        }
    }
}
