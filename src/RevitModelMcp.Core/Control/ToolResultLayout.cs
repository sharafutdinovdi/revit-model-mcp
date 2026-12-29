using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

internal sealed record ToolResultBadge(string Text, string Tone);

internal sealed record ToolResultProperty(string Label, string Value);

internal sealed record ToolResultCallout(string Heading, IReadOnlyList<string> Items, string Tone);

internal sealed record ToolResultTable(string[] Columns, string[][] Rows, bool HasExplicitHeaders = true, string? Caption = null);

internal sealed record ToolResultDocument(
    string LeadSummary,
    IReadOnlyList<ToolResultBadge> Badges,
    IReadOnlyList<ToolResultProperty> Properties,
    IReadOnlyList<ToolResultCallout> Callouts,
    ToolResultTable? Table,
    string? BodyText,
    IReadOnlyList<long> ElementIds,
    string? DetailsLog);

/// <summary>Turns any tool return value into calm, structured blocks without knowing which tool produced it.</summary>
internal static class ToolResultLayout
{
    private const int MaxBadges = 4;
    private const int MaxColumns = 6;
    private const int MaxIds = 500;
    private const int MaxDetails = 16000;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Tone comes from the heading words only. A hyphen prefix ("Pre-issue") does not count as the word itself.
    private static readonly Regex ErrorWords = new(@"(?<![\w-])(cause|blocker|error|fail|critical|invalid|clash|conflict|problem)", Options);
    private static readonly Regex WarningWords = new(@"(?<![\w-])(warn|caution|attention|protected|skip|limit|issue|risk|unverified)", Options);
    private static readonly Regex InfoWords = new(@"(?<![\w-])(additional|clue|check|note|tip|hint|suggest|recommend|next|review)", Options);
    private static readonly Regex PlainHeading = new(
        "^(confirmed |additional |possible |likely )?(blockers?|errors?|failures?|issues?|problems?|causes?|warnings?|risks?|checks?|notes?|tips?|hints?|clues?|suggestions?|recommendations?|next steps?|review|skipped|limits?|overview|summary)$", Options);
    private static readonly Regex CountKey = new(@"^(?:(?<w>[A-Za-z_]*[a-z])(?:Count|Total|_count|_total)|count|total)s?$", RegexOptions.CultureInvariant);
    private static readonly Regex KeyValue = new(@"^(?<k>[A-Za-z][A-Za-z0-9 _/\-]{0,30}):\s+(?<v>\S.{0,199})$", RegexOptions.CultureInvariant);
    private static readonly Regex IdKey = new(@"^(?i:ids?)$|[a-z_]Ids?$|_ids?$", RegexOptions.CultureInvariant);
    private static readonly Regex IdHeader = new(@"(^|\s)ids?$", Options);
    private static readonly Regex IdText = new(@"\b(?:element\s+)?ids?\s*[:=#]\s*(\d+(?:\s*,\s*\d+)*)", Options);
    private static readonly Regex LeadCount = new(@"^\s*(?<n>\d[\d,]*)\s+(?<w>[A-Za-z][A-Za-z\- ]{1,30}?)\s*\.?$", RegexOptions.CultureInvariant);
    private static readonly Regex Separator = new(@"^:?-{2,}:?$", RegexOptions.CultureInvariant);

    internal static ToolResultDocument Parse(object? returnValue, string? summary, IReadOnlyList<string>? log)
    {
        var state = new State();
        string? raw = null;
        switch (returnValue)
        {
            case null:
                break;
            case IDictionary dictionary:
                ParseObject(dictionary, state);
                break;
            case string text:
                raw = text;
                ParseText(text, state);
                break;
            case IEnumerable sequence:
                var items = sequence.Cast<object?>().Where(item => item is not null).ToList();
                if (items.Count != 0 && items.All(item => item is IDictionary)) BuildObjectTable(items, state);
                else
                {
                    raw = string.Join("\n", items.Select(Flatten));
                    ParseText(raw, state);
                }
                break;
            default:
                raw = Scalar(returnValue);
                ParseText(raw, state);
                break;
        }

        var fromText = state.JsonLead.Length == 0 && string.IsNullOrWhiteSpace(summary) && state.Prose.Count != 0;
        var lead = state.JsonLead.Length != 0 ? state.JsonLead
            : !string.IsNullOrWhiteSpace(summary) ? summary!.Trim()
            : fromText ? state.Prose[0] : "";
        var prose = state.Prose.Where(line => line != lead).ToList();
        var body = prose.Count == 0 ? null : string.Join("\n", prose);

        AddBadges(state, lead);
        foreach (var callout in state.Callouts)
            if (callout.Tone is not ("info" or "neutral") && callout.Items.Count != 0)
                state.Badges.Add(new ToolResultBadge(CountPhrase(callout.Items.Count, callout.Heading), callout.Tone));
        var structured = state.Properties.Count != 0 || state.Callouts.Count != 0 || state.Table is not null;
        var details = new List<string>();
        if (raw is { Length: > 0 } && structured && returnValue is not IDictionary) details.Add(raw);
        if (log is { Count: > 0 }) details.Add(string.Join("\n", log));
        var detailText = string.Join("\n\n", details);
        if (detailText.Length > MaxDetails) detailText = detailText[..MaxDetails] + "\n" + Loc.T("[Display truncated.]");

        ScanIds(lead, state);
        KeepOneRowCount(state);
        return new ToolResultDocument(
            lead,
            OrderBadges(state.Badges),
            state.Properties,
            state.Callouts,
            state.Table,
            body,
            state.Ids,
            detailText.Length == 0 ? null : detailText);
    }

    private static void ParseObject(IDictionary dictionary, State state)
    {
        var tabular = dictionary.Contains("columns") && dictionary.Contains("rows") && TryColumnsRows(dictionary, state);
        foreach (DictionaryEntry entry in dictionary)
        {
            var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "";
            var value = entry.Value;
            if (value is null) continue;
            if (key == "summary" && value is string own) { state.JsonLead = own.Trim(); continue; }
            if (tabular && key is "columns" or "rows") continue;
            var label = Humanize(key);
            if (value is IDictionary nested)
            {
                var flat = Flatten(nested);
                state.Properties.Add(new ToolResultProperty(label, flat));
                ScanIds(flat, state);
                continue;
            }
            if (value is IEnumerable sequence && value is not string)
            {
                var items = sequence.Cast<object?>().Where(item => item is not null).ToList();
                if (items.Count == 0) continue;
                if (IdKey.IsMatch(key))
                {
                    foreach (var item in items) if (TryLong(item, out var id)) state.AddId(id);
                    var shown = string.Join(", ", items.Take(20).Select(Flatten));
                    state.Properties.Add(new ToolResultProperty(label, items.Count > 20 ? Loc.F("{0} (+{1} more)", shown, items.Count - 20) : shown));
                    continue;
                }
                if (state.Table is null && items.All(item => item is IDictionary)) { BuildObjectTable(items, state); continue; }
                var lines = items.Select(Flatten).ToList();
                foreach (var line in lines) ScanIds(line, state);
                state.Callouts.Add(new ToolResultCallout(label, lines, ToneOf(key) ?? "neutral"));
                continue;
            }
            if (IdKey.IsMatch(key) && TryLong(value, out var single)) state.AddId(single);
            var count = CountKey.Match(key);
            if (count.Success && TryLong(value, out var number) && number >= 0 && value is not string)
            {
                var words = Humanize(count.Groups["w"].Value).ToLowerInvariant();
                var tone = number > 0 && ErrorWords.IsMatch(words) ? "error" : number > 0 && WarningWords.IsMatch(words) ? "warning" : "neutral";
                var amount = number.ToString("N0", CultureInfo.InvariantCulture);
                state.Badges.Add(new ToolResultBadge(words.Length == 0 ? ItemsText(number) : $"{amount} {words}", tone));
                continue;
            }
            var text = Scalar(value);
            state.Properties.Add(new ToolResultProperty(label, text));
            ScanIds(text, state);
        }
    }

    private static bool TryColumnsRows(IDictionary dictionary, State state)
    {
        if (dictionary["columns"] is not IEnumerable columnSeq || columnSeq is string ||
            dictionary["rows"] is not IEnumerable rowSeq || rowSeq is string) return false;
        var columns = columnSeq.Cast<object?>().Select(Scalar).ToArray();
        if (columns.Length == 0) return false;
        var rows = new List<string[]>();
        foreach (var row in rowSeq)
        {
            var cells = new string[columns.Length];
            if (row is IDictionary map)
                for (var index = 0; index < columns.Length; index++)
                    cells[index] = map.Contains(columns[index]) ? Flatten(map[columns[index]]) : "";
            else if (row is IEnumerable list && row is not string)
            {
                var index = 0;
                foreach (var cell in list) { if (index < cells.Length) cells[index] = Flatten(cell); index++; }
            }
            else cells[0] = Flatten(row);
            for (var index = 0; index < cells.Length; index++) cells[index] ??= "";
            rows.Add(cells);
        }
        SetTable(state, columns, rows);
        return true;
    }

    private static void BuildObjectTable(List<object?> items, State state)
    {
        var keys = new List<string>();
        foreach (var item in items.Cast<IDictionary>())
            foreach (DictionaryEntry entry in item)
            {
                var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "";
                if (entry.Value is not null && !keys.Contains(key)) keys.Add(key);
            }
        if (keys.Count == 0) return;
        keys = keys.Take(MaxColumns).ToList();
        var rows = items.Cast<IDictionary>()
            .Select(item => keys.Select(key => item.Contains(key) && item[key] is { } value ? Flatten(value) : "").ToArray())
            .ToList();
        SetTable(state, keys.Select(key => Humanize(key)).ToArray(), rows);
    }

    private static void SetTable(State state, string[] columns, List<string[]> rows, bool explicitHeaders = true, string? caption = null)
    {
        state.Table = new ToolResultTable(columns, rows.ToArray(), explicitHeaders, caption);
        for (var column = 0; column < columns.Length; column++)
        {
            var idColumn = IdHeader.IsMatch(columns[column].Trim());
            foreach (var row in rows)
            {
                if (idColumn)
                    foreach (var part in row[column].Split(',', ';', ' '))
                    {
                        if (TryLong(part.Trim(), out var id)) state.AddId(id);
                    }
                else ScanIds(row[column], state);
            }
        }
        state.Badges.Add(new ToolResultBadge(RowsText(rows.Count), "neutral"));
    }

    private static string ItemsText(long count) => Loc.N("{1} items", "{1} items", count, count.ToString("N0", CultureInfo.InvariantCulture));

    private static string RowsText(int count) => Loc.N("{1} row", "{1} rows", count, count.ToString("N0", CultureInfo.InvariantCulture));

    /// <summary>
    /// The same number is shown once: a neutral count with a name replaces the row count, and the row count replaces
    /// "items". A warning or error count is about something else, so the row count stays.
    /// </summary>
    private static void KeepOneRowCount(State state)
    {
        if (state.Table is not { } table) return;
        var items = ItemsText(table.Rows.Length);
        var rows = RowsText(table.Rows.Length);
        if (items != rows) state.Badges.RemoveAll(badge => badge.Text == items);
        var amount = table.Rows.Length.ToString("N0", CultureInfo.InvariantCulture) + " ";
        if (state.Badges.Any(badge => badge.Tone == "neutral" && badge.Text != rows && badge.Text.StartsWith(amount, StringComparison.Ordinal)))
            state.Badges.RemoveAll(badge => badge.Text == rows);
    }

    private static void ParseText(string text, State state)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var pipeRows = new List<string[]>();
        var pipeRaw = new List<string>();
        List<string>? section = null;
        var heading = "";
        var tone = "info";

        void FlushSection()
        {
            if (section is null) return;
            if (section.Count != 0)
            {
                state.Callouts.Add(new ToolResultCallout(heading, section, tone));
                foreach (var item in section) ScanIds(item, state);
            }
            else state.Prose.Add(heading);
            section = null;
        }

        void FlushPipe()
        {
            if (pipeRows.Count >= 2 && state.Table is null) BuildPipeTable(pipeRows, state);
            else state.Prose.AddRange(pipeRaw);
            pipeRows.Clear();
            pipeRaw.Clear();
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0) { FlushSection(); FlushPipe(); continue; }
            var cells = SplitPipe(line);
            if (cells is not null)
            {
                FlushSection();
                pipeRows.Add(cells);
                pipeRaw.Add(line);
                continue;
            }
            FlushPipe();
            if (TryHeading(line, out var title, out var headingTone))
            {
                FlushSection();
                section = new List<string>();
                heading = title;
                tone = headingTone;
                continue;
            }
            if (section is not null) { section.Add(StripBullet(line)); continue; }
            var match = KeyValue.Match(line);
            if (match.Success && !IsBullet(line))
            {
                var value = match.Groups["v"].Value.Trim();
                state.Properties.Add(new ToolResultProperty(Humanize(match.Groups["k"].Value.Trim()), value));
                ScanIds(value, state);
                continue;
            }
            state.Prose.Add(line);
        }
        FlushSection();
        FlushPipe();

        foreach (var line in state.Prose) ScanIds(line, state);
    }

    private static string[]? SplitPipe(string line)
    {
        if (!line.Contains('|')) return null;
        var parts = line.Split('|').Select(part => part.Trim()).ToList();
        if (parts.Count > 0 && parts[0].Length == 0) parts.RemoveAt(0);
        if (parts.Count > 0 && parts[^1].Length == 0) parts.RemoveAt(parts.Count - 1);
        return parts.Count >= 2 ? parts.ToArray() : null;
    }

    private static void BuildPipeTable(List<string[]> parsed, State state)
    {
        var separatorSecond = parsed.Count > 1 && parsed[1].All(cell => Separator.IsMatch(cell));
        var rows = parsed.Where(row => !row.All(cell => Separator.IsMatch(cell))).ToList();
        var width = rows.Max(row => row.Length);
        string? caption = null;
        // A short leading line over wider data rows is a subtitle, not the column header.
        if (!separatorSecond && rows.Count >= 3 && rows[0].Length < rows.Skip(1).Max(row => row.Length))
        {
            caption = string.Join(" | ", rows[0]);
            rows.RemoveAt(0);
        }
        rows = rows.Select(row => row.Concat(Enumerable.Repeat("", width - row.Length)).ToArray()).ToList();
        var first = rows[0];
        var header = separatorSecond
            || first.Any(cell => IdHeader.IsMatch(cell))
            || (rows.Count > 1 && !first.Any(StartsWithDigit) && rows.Skip(1).Any(row => row.Any(StartsWithDigit)));
        string[] columns;
        if (header)
        {
            columns = first.Select((cell, column) => cell.Length == 0 ? Loc.F("Column {0}", column + 1) : cell).ToArray();
            rows.RemoveAt(0);
        }
        else
        {
            columns = new string[width];
            for (var column = 0; column < width; column++)
            {
                columns[column] = column == 0 && rows.All(row => TryLong(row[0], out _)) ? "ID"
                    : column == 0 ? "Item"
                    : rows.All(row => StartsWithDigit(row[column])) ? "Count"
                    : column == width - 1 && width == 2 ? "Details"
                    : "";
            }
        }
        if (rows.Count == 0) return;
        SetTable(state, columns, rows, header, caption);
    }

    private static bool TryHeading(string line, out string title, out string tone)
    {
        title = "";
        tone = "neutral";
        var colon = line.EndsWith(':');
        var candidate = (colon ? line[..^1] : line).Trim();
        if (candidate.Length == 0 || candidate.Length > 40 || candidate.Contains(':') || candidate.Split(' ').Length > 4) return false;
        var exact = PlainHeading.IsMatch(candidate);
        var upper = candidate.Any(char.IsLetter) && candidate == candidate.ToUpperInvariant();
        var picked = ToneOf(candidate);
        if (!(exact || ((colon || (upper && picked is not null)) && !candidate.EndsWith('.')))) return false;
        tone = picked ?? "neutral";
        title = char.ToUpperInvariant(candidate[0]) + candidate[1..].ToLowerInvariant();
        return true;
    }

    private static string? ToneOf(string key) =>
        ErrorWords.IsMatch(key) ? "error" : WarningWords.IsMatch(key) ? "warning" : InfoWords.IsMatch(key) ? "info" : null;

    private static void AddBadges(State state, string lead)
    {
        var segments = lead.Split(',', ';');
        if (segments.Length < 2) return;
        var found = new List<ToolResultBadge>();
        foreach (var segment in segments)
        {
            var match = LeadCount.Match(segment);
            if (!match.Success) return;
            var number = long.Parse(match.Groups["n"].Value.Replace(",", ""), CultureInfo.InvariantCulture);
            var words = match.Groups["w"].Value.Trim();
            var tone = number > 0 && ErrorWords.IsMatch(words) ? "error" : number > 0 && WarningWords.IsMatch(words) ? "warning" : "neutral";
            found.Add(new ToolResultBadge($"{number.ToString("N0", CultureInfo.InvariantCulture)} {words}", tone));
        }
        state.Badges.AddRange(found);
    }

    private static IReadOnlyList<ToolResultBadge> OrderBadges(List<ToolResultBadge> badges)
    {
        static int Rank(string tone) => tone switch { "error" => 0, "warning" => 1, "success" => 2, "info" => 3, _ => 4 };
        return badges.GroupBy(badge => badge.Text).Select(group => group.First())
            .OrderBy(badge => Rank(badge.Tone)).Take(MaxBadges).ToList();
    }

    private static string CountPhrase(int count, string heading)
    {
        var words = heading.ToLowerInvariant();
        if (count == 1 && words.EndsWith('s') && !words.EndsWith("ss")) words = words[..^1];
        return $"{count.ToString("N0", CultureInfo.InvariantCulture)} {words}";
    }

    private static bool IsBullet(string line) => line.Length > 1 && line[0] is '-' or '*' or '•' && line[1] == ' ';

    private static string StripBullet(string line)
    {
        if (IsBullet(line)) return line[2..].Trim();
        var dot = 0;
        while (dot < line.Length && char.IsDigit(line[dot])) dot++;
        return dot > 0 && dot < line.Length - 1 && line[dot] is '.' or ')' && line[dot + 1] == ' ' ? line[(dot + 2)..].Trim() : line;
    }

    private static bool StartsWithDigit(string cell) => cell.Length != 0 && char.IsDigit(cell[0]);

    private static void ScanIds(string? text, State state)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (Match match in IdText.Matches(text))
            foreach (var part in match.Groups[1].Value.Split(','))
                if (long.TryParse(part.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) state.AddId(id);
    }

    private static bool TryLong(object? value, out long result)
    {
        switch (value)
        {
            case long number: result = number; return true;
            case int number: result = number; return true;
            case short number: result = number; return true;
            case double number when number == Math.Floor(number) && Math.Abs(number) < 9e15: result = (long)number; return true;
            case decimal number when number == Math.Floor(number): result = (long)number; return true;
            case string text: return long.TryParse(text.Trim().Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out result);
            default: result = 0; return false;
        }
    }

    private static string Scalar(object? value) => value switch
    {
        null => "",
        bool flag => flag ? Loc.T("Yes") : Loc.T("No"),
        string text => text,
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };

    private static string Flatten(object? value) => value switch
    {
        IDictionary dictionary => string.Join("; ", dictionary.Cast<DictionaryEntry>().Where(entry => entry.Value is not null)
            .Select(entry => Humanize(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "") + ": " + Flatten(entry.Value))),
        IEnumerable items when value is not string => string.Join(", ", items.Cast<object?>().Select(Flatten)),
        _ => Scalar(value)
    };

    /// <summary>The label a person sees. The data keeps the English id labels because the code finds ids by them; other labels belong to the tool.</summary>
    internal static string DisplayLabel(string label) => label switch
    {
        "Element ID" => Loc.T("Element ID"),
        "Element IDs" => Loc.T("Element IDs"),
        "ID" => Loc.T("ID"),
        "IDs" => Loc.T("IDs"),
        _ => label
    };

    /// <summary>"elementId" becomes "Element ID"; a trailing "name" word is dropped from multi-word keys ("viewName" becomes "View").</summary>
    internal static string Humanize(string key, bool keepName = false)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        void Break()
        {
            if (current.Length == 0) return;
            words.Add(current.ToString().ToLowerInvariant());
            current.Clear();
        }
        for (var index = 0; index < key.Length; index++)
        {
            var character = key[index];
            if (character is '_' or '-' or ' ') { Break(); continue; }
            if (index > 0 && char.IsUpper(character) &&
                (char.IsLower(key[index - 1]) || char.IsDigit(key[index - 1]) ||
                 (char.IsUpper(key[index - 1]) && index + 1 < key.Length && char.IsLower(key[index + 1])))) Break();
            current.Append(character);
        }
        Break();
        if (!keepName && words.Count > 1 && words[^1] == "name") words.RemoveAt(words.Count - 1);
        for (var index = 0; index < words.Count; index++)
            words[index] = words[index] switch
            {
                "id" => "ID",
                "ids" => "IDs",
                var word when index == 0 => char.ToUpperInvariant(word[0]) + word[1..],
                var word => word
            };
        return string.Join(" ", words);
    }

    private sealed class State
    {
        private readonly HashSet<long> _seen = new();
        internal string JsonLead = "";
        internal readonly List<ToolResultProperty> Properties = new();
        internal readonly List<ToolResultCallout> Callouts = new();
        internal readonly List<ToolResultBadge> Badges = new();
        internal readonly List<string> Prose = new();
        internal readonly List<long> Ids = new();
        internal ToolResultTable? Table;

        internal void AddId(long id)
        {
            if (id > 0 && Ids.Count < MaxIds && _seen.Add(id)) Ids.Add(id);
        }
    }
}
