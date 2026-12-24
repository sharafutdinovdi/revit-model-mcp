using System.Text;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

/// <summary>One silent Revit API pitfall. Members use the simple "Type.Member" form.</summary>
public sealed record ApiGotcha(string RuleId, string[] Members, string Message, string Pattern,
    string? Unless = null, string? TransactionMode = null, int? MinRevitYear = null, int? MaxRevitYear = null)
{
    public bool AppliesTo(int? revitYear) =>
        revitYear is not int year || (MinRevitYear is null || year >= MinRevitYear) && (MaxRevitYear is null || year <= MaxRevitYear);
}

/// <summary>
/// Built-in registry of high-impact Revit API pitfalls that fail silently or surprise script authors.
/// Lookup results and script scans only report them; nothing here blocks execution.
/// </summary>
public static class ApiGotchas
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    public static IReadOnlyList<ApiGotcha> All { get; } =
    [
        new("binding-reinsert", ["BindingMap.ReInsert", "DefinitionBindingMap.ReInsert"],
            "ReInsert silently resets VariesAcrossGroups and can clear or unify per-group-instance values. Check InternalDefinition.VariesAcrossGroups first, and back up and restore group values or toggle it on purpose.",
            @"\.\s*ReInsert\s*\("),
        new("vary-between-groups", ["InternalDefinition.SetAllowVaryBetweenGroups"],
            "Switching from true to false silently overwrites differing values across group instances, and some parameter types do not support it.",
            @"\.\s*SetAllowVaryBetweenGroups\s*\("),
        new("delete-cascade", ["Document.Delete"],
            "Delete cascades to dependent elements such as hosted elements, dimensions, tags and constraints. Run with dry_run and inspect the returned IDs and blastRadius.",
            @"(?<!\b(?:File|Directory)\s*)\.\s*Delete\s*\("),
        new("document-io-in-transaction", ["Document.LoadFamily", "Document.Save", "Document.SaveAs", "Document.Close"],
            "LoadFamily, Save, SaveAs and Close cannot run inside an open transaction. Use transaction=\"group\" or the dedicated document tools.",
            @"\.\s*LoadFamily\s*\(|\b\w*[Dd]oc\w*\s*\.\s*(?:SaveAs|Save|Close)\s*\(", TransactionMode: "auto"),
        new("family-manager-current-type", ["FamilyManager.Set", "FamilyManager.NewType"],
            "FamilyManager.Set needs an active CurrentType. Create or select a type before setting parameter values.",
            @"\b(?i:\w*familymanager|fm|mgr)\s*\.\s*(?:Set|NewType)\s*\(", Unless: @"\bCurrentType\b"),
        new("transform-pinned-or-grouped", ["ElementTransformUtils.MoveElement", "ElementTransformUtils.MoveElements", "ElementTransformUtils.RotateElement", "ElementTransformUtils.RotateElements"],
            "Pinned elements and group members fail to move or break group consistency. Check Pinned and GroupId first.",
            @"\bElementTransformUtils\s*\.\s*(?:Move|Rotate)Elements?\s*\("),
        new("nested-scopes", ["SubTransaction.Commit", "TransactionGroup.Assimilate"],
            "Keep SubTransaction and TransactionGroup nesting balanced, and roll back instead of committing partial state on failure.",
            @"\bnew\s+(?:SubTransaction|TransactionGroup)\b|\.\s*Assimilate\s*\("),
        new("regenerate-before-geometry", ["Document.Regenerate"],
            "Call Document.Regenerate before reading geometry or bounding boxes changed earlier in the same transaction.",
            @"\bget_(?:BoundingBox|Geometry)\s*\(|\.\s*BoundingBox\s*\[", Unless: @"\.\s*Regenerate\s*\("),
        new("parameter-internal-units", ["Parameter.Set"],
            "Parameter.Set(double) expects internal units (feet, radians). Convert with UnitUtils.ConvertToInternalUnits.",
            @"\.\s*Set\s*\(\s*-?\d+\.\d*\s*[dD]?\s*\)"),
        new("lookup-parameter-name", ["Element.LookupParameter"],
            "LookupParameter returns the first parameter with that name, depends on the UI language and returns null when missing. Prefer BuiltInParameter or a shared parameter GUID, and check for null.",
            @"\.\s*LookupParameter\s*\("),
        new("symbol-activate", ["ItemFactoryBase.NewFamilyInstance", "Document.NewFamilyInstance"],
            "An inactive FamilySymbol places with missing geometry. Call FamilySymbol.Activate before placing instances.",
            @"\.\s*NewFamilyInstance\s*\(", Unless: @"\.\s*Activate\s*\("),
        new("element-id-integer-value", ["ElementId.IntegerValue"],
            "ElementId.IntegerValue is deprecated from Revit 2024 and can overflow. Use ElementId.Value.",
            @"\.\s*IntegerValue\b", MinRevitYear: 2024),
    ];

    private static readonly Dictionary<ApiGotcha, (Regex Pattern, Regex? Unless)> Compiled = All.ToDictionary(
        rule => rule,
        rule => (new Regex(rule.Pattern, RegexOptions.CultureInvariant, MatchTimeout),
            rule.Unless is null ? null : new Regex(rule.Unless, RegexOptions.CultureInvariant, MatchTimeout)));

    /// <summary>Returns the pitfalls for one API member, or null when none apply.</summary>
    public static List<ApiGotchaInfo>? ForMember(string typeName, string memberName, int? revitYear)
    {
        var key = typeName + "." + memberName;
        List<ApiGotchaInfo>? found = null;
        foreach (var rule in All)
            if (rule.AppliesTo(revitYear) && Array.IndexOf(rule.Members, key) >= 0)
                (found ??= []).Add(new ApiGotchaInfo { RuleId = rule.RuleId, Message = rule.Message });
        return found;
    }

    /// <summary>
    /// Scans script source for known pitfalls after removing comments and string literals.
    /// The result is advisory: it never blocks or changes execution.
    /// </summary>
    public static List<ScriptWarning> ScanScript(string code, string transactionMode, int? revitYear)
    {
        var warnings = new List<ScriptWarning>();
        if (string.IsNullOrEmpty(code)) return warnings;
        var source = StripCommentsAndStrings(code);
        foreach (var rule in All)
        {
            if (!rule.AppliesTo(revitYear) || rule.TransactionMode is string mode && mode != transactionMode) continue;
            var (pattern, unless) = Compiled[rule];
            try
            {
                var match = pattern.Match(source);
                if (!match.Success || unless?.IsMatch(source) == true) continue;
                var member = rule.Members.FirstOrDefault(item =>
                    Regex.IsMatch(match.Value, @"\b" + Regex.Escape(item[(item.LastIndexOf('.') + 1)..]) + @"\b")) ?? rule.Members[0];
                warnings.Add(new ScriptWarning { RuleId = rule.RuleId, Member = member, Message = rule.Message });
            }
            catch (RegexMatchTimeoutException)
            {
            }
        }
        return warnings;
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
