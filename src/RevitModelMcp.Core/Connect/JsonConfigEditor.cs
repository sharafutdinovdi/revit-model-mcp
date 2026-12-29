using System.Globalization;
using System.Text;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Connect;

/// <summary>
///     Adds, removes and detects the server entry in a JSON client configuration by editing the text in place.
///     Comments, trailing commas, key order, unknown keys and indentation survive; only the entry's own lines change.
/// </summary>
public static class JsonConfigEditor
{
    /// <summary>
    ///     Reads whether the entry exists. With a <paramref name="spec" />, an entry that starts another command than the
    ///     spec is reported as <see cref="McpClientState.ConfiguredDifferentCommand" />, and one that goes to another
    ///     computer as <see cref="McpClientState.RemoteServer" />.
    /// </summary>
    public static McpClientStatus Inspect(McpClientTarget target, string text, McpServerSpec? spec = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return new McpClientStatus(target, McpClientState.NotConfigured);
        if (!TryParse(text, out var root, out var error)) return Unreadable(target, error);
        if (root.Kind != NodeKind.Object) return Unreadable(target, Loc.Source("The top level is not a JSON object."));
        var servers = Find(root, target.RootKey);
        if (servers is null) return new McpClientStatus(target, McpClientState.NotConfigured);
        if (servers.Value.Kind != NodeKind.Object) return Unreadable(target, Loc.Source("\"{0}\" is not an object.", target.RootKey));
        var entry = Find(servers.Value, McpServerSpec.Name);
        if (entry is null) return new McpClientStatus(target, McpClientState.NotConfigured);
        return new McpClientStatus(target,
            spec is null ? McpClientState.Configured
            : IsRemote(target, text, entry.Value) ? McpClientState.RemoteServer
            : StartsSpec(target, text, entry.Value, spec) ? McpClientState.Configured : McpClientState.ConfiguredDifferentCommand);
    }

    private static bool IsRemote(McpClientTarget target, string text, Node entry)
    {
        if (entry.Kind != NodeKind.Object) return false;
        if (Find(entry, "url") is not null) return true;
        if (Find(entry, "type") is Node type && ReadString(text, type) is "http" or "sse" or "streamable-http" or "remote") return true;
        return Find(entry, target.Format == McpConfigFormat.OpenCode ? "environment" : "env") is { Kind: NodeKind.Object } environment &&
            Find(environment, "REVIT_MCP_HOST") is Node host && McpServerSpec.IsRemoteHost(ReadString(text, host));
    }

    internal static McpClientStatus CheckSettings(McpClientTarget target, string text, McpServerSpec spec)
    {
        var status = Inspect(target, text, spec);
        if (status.State != McpClientState.Configured) return status;
        TryParse(text, out var root, out _);
        var entry = Find(Find(root, target.RootKey)!.Value, McpServerSpec.Name)!.Value;
        if (target.Format == McpConfigFormat.OpenCode) return CheckOpenCode(target, text, entry, status);
        var environment = Find(entry, "env");
        var matches = environment is { Kind: NodeKind.Object } &&
            environment.Value.Members!.Count(member => McpServerSpec.IsCheckedEnv(member.Key)) == McpServerSpec.Env.Count &&
            McpServerSpec.Env.All(pair => Find(environment.Value, pair.Key) is Node value && ReadString(text, value) == pair.Value);
        var transport = Find(entry, "type");
        if (target.IncludeType || transport is not null)
            matches &= transport is Node type && ReadString(text, type) == "stdio";
        matches &= Find(entry, "url") is null && Find(entry, "disabled") is null;
        return matches ? status : status with { State = McpClientState.ConfiguredDifferentCommand };
    }

    private static McpClientStatus CheckOpenCode(McpClientTarget target, string text, Node entry, McpClientStatus status)
    {
        var environment = Find(entry, "environment");
        var matches = environment is { Kind: NodeKind.Object } &&
            environment.Value.Members!.Count(member => McpServerSpec.IsCheckedEnv(member.Key)) == McpServerSpec.Env.Count &&
            McpServerSpec.Env.All(pair => Find(environment.Value, pair.Key) is Node value && ReadString(text, value) == pair.Value);
        matches &= Find(entry, "type") is Node type && ReadString(text, type) == "local";
        matches &= Find(entry, "enabled") is Node enabled && text.Substring(enabled.Start, enabled.End - enabled.Start) == "true";
        matches &= Find(entry, "url") is null;
        return matches ? status : status with { State = McpClientState.ConfiguredDifferentCommand };
    }

    /// <summary>
    ///     Whether the text contains a <c>//</c> or <c>/* */</c> comment outside strings. Such files are never rewritten
    ///     for OpenCode; the user gets <see cref="Snippet" /> to merge by hand.
    /// </summary>
    public static bool HasComments(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '"')
            {
                for (index++; index < text.Length && text[index] != '"' && text[index] != '\n'; index++)
                    if (text[index] == '\\') index++;
            }
            else if (character == '/' && index + 1 < text.Length && text[index + 1] is '/' or '*') return true;
        }
        return false;
    }

    /// <summary>The entry inside its root object, ready to copy into a configuration by hand.</summary>
    public static string Snippet(McpClientTarget target, McpServerSpec spec) =>
        "{\n  " + RootMember(target, spec, "  ", "  ", "\n", []) + "\n}";

    private static bool StartsSpec(McpClientTarget target, string text, Node entry, McpServerSpec spec)
    {
        if (entry.Kind != NodeKind.Object) return false;
        var command = Find(entry, "command");
        if (target.Format == McpConfigFormat.OpenCode)
        {
            var parts = command is null ? null : ReadStrings(text, command.Value);
            return parts is { Count: > 0 } && McpServerSpec.SameLaunch(parts[0], parts.Skip(1).ToList(), spec);
        }
        var args = Find(entry, "args");
        if (command is null || args is null) return false;
        var commandText = ReadString(text, command.Value);
        var argList = ReadStrings(text, args.Value);
        return commandText is not null && argList is not null && McpServerSpec.SameLaunch(commandText, argList, spec);
    }

    private static string? ReadString(string text, Node node)
    {
        if (text[node.Start] != '"') return null;
        var position = node.Start;
        return ParseString(text, ref position);
    }

    private static List<string>? ReadStrings(string text, Node node)
    {
        if (text[node.Start] != '[') return null;
        var items = new List<string>();
        var position = SkipTrivia(text, node.Start + 1, false, true);
        while (position < node.End && text[position] != ']')
        {
            if (text[position] != '"') return null;
            items.Add(ParseString(text, ref position));
            position = SkipTrivia(text, position, false, true);
            if (position < node.End && text[position] == ',') position = SkipTrivia(text, position + 1, false, true);
        }
        return items;
    }

    /// <summary>Returns the text with the entry added, or null when it is already there.</summary>
    /// <exception cref="McpConfigException">The text is not a usable configuration.</exception>
    public static string? Add(McpClientTarget target, string text, McpServerSpec? spec = null) => Add(target, text, spec, []);

    /// <param name="userEnv">Members from <see cref="UserEnv" /> to keep in the new entry.</param>
    internal static string? Add(McpClientTarget target, string text, McpServerSpec? spec, IReadOnlyList<string> userEnv)
    {
        spec ??= McpServerSpec.Uvx;
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        if (string.IsNullOrWhiteSpace(text))
            return "{" + newline + "  " + RootMember(target, spec, "  ", "  ", newline, userEnv) + newline + "}" + newline;
        var root = ParseObject(text);
        var unit = IndentUnit(text, root);
        var servers = Find(root, target.RootKey);
        if (servers is null)
            return InsertMember(text, root, indent => RootMember(target, spec, unit, indent, newline, userEnv), unit, newline, 0);
        if (servers.Value.Kind != NodeKind.Object) throw new McpConfigException(Loc.Source("\"{0}\" is not an object.", target.RootKey));
        if (Find(servers.Value, McpServerSpec.Name) is not null) return null;
        return InsertMember(text, servers.Value, indent => Entry(target, spec, unit, indent, newline, userEnv), unit, newline, 1);
    }

    /// <summary>The entry on one line, or null when there is none. The text must have no comments.</summary>
    internal static string? EntryText(McpClientTarget target, string text)
    {
        if (Find(ParseObject(text), target.RootKey) is not { Kind: NodeKind.Object } servers ||
            Find(servers, McpServerSpec.Name) is not { } entry) return null;
        // Line breaks inside JSON strings are escaped, so only the ones between the values go away.
        return text.Substring(entry.Start, entry.End - entry.Start).Replace("\r", "").Replace("\n", "");
    }

    /// <summary>
    ///     The command and arguments of an entry that holds nothing else but the variables the add-in sets itself.
    ///     Null when the entry has anything of the user's own, such as other variables, headers, a url or unknown keys.
    /// </summary>
    internal static IReadOnlyList<string>? PlainCommand(McpClientTarget target, string text)
    {
        if (Find(ParseObject(text), target.RootKey) is not { Kind: NodeKind.Object } servers ||
            Find(servers, McpServerSpec.Name) is not { Kind: NodeKind.Object } entry ||
            entry.Members!.Select(member => member.Key).Distinct().Count() != entry.Members!.Count) return null;
        string? command = null;
        List<string>? arguments = [];
        foreach (var member in entry.Members!)
        {
            switch (member.Key)
            {
                case "type" when ReadString(text, member.Value) == "stdio": break;
                case "command": command = ReadString(text, member.Value); break;
                case "args": arguments = ReadStrings(text, member.Value); break;
                case "env" when member.Value.Kind == NodeKind.Object && member.Value.Members!.All(variable =>
                    McpServerSpec.Env.Any(own => own.Key == variable.Key && own.Value == ReadString(text, variable.Value))):
                    break;
                default: return null;
            }
        }
        return command is null || arguments is null ? null : [command, .. arguments];
    }

    /// <summary>The environment members of the entry that the add-in does not set, as written in the file.</summary>
    internal static IReadOnlyList<string> UserEnv(McpClientTarget target, string text)
    {
        if (Find(ParseObject(text), target.RootKey) is not { Kind: NodeKind.Object } servers ||
            Find(servers, McpServerSpec.Name) is not { Kind: NodeKind.Object } entry ||
            Find(entry, target.Format == McpConfigFormat.OpenCode ? "environment" : "env") is not { Kind: NodeKind.Object } environment)
            return [];
        return environment.Members!.Where(member => !McpServerSpec.OwnsEnv(member.Key))
            .Select(member => text.Substring(member.Start, member.End - member.Start)).ToList();
    }

    /// <summary>Returns the text with the entry removed, or null when it is not there.</summary>
    /// <exception cref="McpConfigException">The text is not a usable configuration.</exception>
    public static string? Remove(McpClientTarget target, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var root = ParseObject(text);
        var servers = Find(root, target.RootKey);
        if (servers is null) return null;
        if (servers.Value.Kind != NodeKind.Object) throw new McpConfigException(Loc.Source("\"{0}\" is not an object.", target.RootKey));
        var members = servers.Value.Members!;
        var index = members.FindIndex(member => member.Key == McpServerSpec.Name);
        if (index < 0) return null;
        var entry = members[index];
        var start = entry.Start;
        var lineStart = LineStart(text, start);
        if (IsBlank(text, lineStart, start)) start = lineStart;
        var end = entry.End;
        var cursor = SkipTrivia(text, end, stopAtNewline: true);
        var hasComma = cursor < text.Length && text[cursor] == ',';
        if (hasComma) cursor++;
        var edits = new List<(int Start, int End)>();
        var tail = SkipSpaces(text, cursor);
        if (tail >= text.Length || text[tail] == '\r' || text[tail] == '\n')
        {
            end = tail;
            if (end < text.Length && text[end] == '\r') end++;
            if (end < text.Length && text[end] == '\n') end++;
        }
        else
        {
            end = cursor;
            if (start == lineStart) start = entry.Start;
        }
        edits.Add((start, end));
        if (!hasComma && index > 0)
        {
            var previous = members[index - 1];
            var comma = SkipTrivia(text, previous.End, stopAtNewline: false);
            if (comma < text.Length && text[comma] == ',') edits.Add((comma, comma + 1));
        }
        var result = text;
        foreach (var (editStart, editEnd) in edits.OrderByDescending(edit => edit.Start))
            result = result.Remove(editStart, editEnd - editStart);
        return result;
    }

    private static McpClientStatus Unreadable(McpClientTarget target, string detail) =>
        new(target, McpClientState.Unreadable, detail);

    private static Node ParseObject(string text)
    {
        if (!TryParse(text, out var root, out var error)) throw new McpConfigException(error);
        if (root.Kind != NodeKind.Object) throw new McpConfigException(Loc.Source("The top level is not a JSON object."));
        return root;
    }

    private static Node? Find(Node objectNode, string key)
    {
        foreach (var member in objectNode.Members!)
            if (member.Key == key) return member.Value;
        return null;
    }

    private static string InsertMember(string text, Node target, Func<string, string> render, string unit, string newline, int depth)
    {
        var indent = Repeat(unit, depth + 1);
        var closeIndent = Repeat(unit, depth);
        var members = target.Members!;
        if (members.Count == 0)
        {
            var member = render(indent);
            var inner = text.Substring(target.Start + 1, target.End - target.Start - 2);
            if (inner.Trim().Length == 0)
                return text.Substring(0, target.Start) + "{" + newline + indent + member + newline + closeIndent + "}" +
                       text.Substring(target.End);
            var close = target.End - 1;
            return text.Insert(close, indent + member + newline + closeIndent);
        }
        var last = members[members.Count - 1];
        var afterLast = SkipTrivia(text, last.End, stopAtNewline: false);
        var trailingComma = afterLast < text.Length && text[afterLast] == ',';
        var position = trailingComma ? afterLast + 1 : last.End;
        var scan = SkipSpaces(text, position);
        var lineEnd = scan;
        if (scan + 1 < text.Length && text[scan] == '/' && text[scan + 1] == '/')
            while (lineEnd < text.Length && text[lineEnd] != '\n' && text[lineEnd] != '\r') lineEnd++;
        var onlyComment = scan >= text.Length || text[scan] == '\r' || text[scan] == '\n' || lineEnd > scan;
        var insertAt = onlyComment ? lineEnd : position;
        var lastIndent = LeadingIndent(text, last.Start);
        if (lastIndent is not null) indent = lastIndent;
        var insertion = newline + indent + render(indent) + (trailingComma ? "," : string.Empty);
        var result = text.Insert(insertAt, insertion);
        if (!trailingComma) result = result.Insert(last.End, ",");
        return result;
    }

    private static string? LeadingIndent(string text, int position)
    {
        var lineStart = LineStart(text, position);
        return IsBlank(text, lineStart, position) ? text.Substring(lineStart, position - lineStart) : null;
    }

    private static string IndentUnit(string text, Node root)
    {
        if (root.Members!.Count == 0) return "  ";
        var indent = LeadingIndent(text, root.Members[0].Start);
        return string.IsNullOrEmpty(indent) ? "  " : indent!;
    }

    private static int LineStart(string text, int position)
    {
        while (position > 0 && text[position - 1] != '\n') position--;
        return position;
    }

    private static bool IsBlank(string text, int start, int end)
    {
        for (var index = start; index < end; index++)
            if (text[index] != ' ' && text[index] != '\t') return false;
        return true;
    }

    private static int SkipSpaces(string text, int position)
    {
        while (position < text.Length && (text[position] == ' ' || text[position] == '\t')) position++;
        return position;
    }

    private static string Repeat(string unit, int count) =>
        count <= 0 ? string.Empty : new StringBuilder().Insert(0, unit, count).ToString();

    private static string RootMember(McpClientTarget target, McpServerSpec spec, string unit, string indent, string newline, IReadOnlyList<string> userEnv) =>
        Quote(target.RootKey) + ": {" + newline + indent + unit + Entry(target, spec, unit, indent + unit, newline, userEnv) + newline +
        indent + "}";

    /// <summary>Renders the entry for a line that starts at <paramref name="indent" />.</summary>
    private static string Entry(McpClientTarget target, McpServerSpec spec, string unit, string indent, string newline, IReadOnlyList<string> userEnv)
    {
        var inner = indent + unit;
        var envInner = inner + unit;
        var env = "{" + newline +
                  string.Join("," + newline, McpServerSpec.Env.Select(pair => Member(pair.Key, Quote(pair.Value))).Concat(userEnv).Select(member => envInner + member)) +
                  newline + inner + "}";
        var properties = new List<string>();
        if (target.Format == McpConfigFormat.OpenCode)
        {
            var parts = new[] { spec.Command }.Concat(spec.Args);
            string[] members =
            [
                Member("type", Quote("local")),
                Member("command", "[" + string.Join(", ", parts.Select(Quote)) + "]"),
                Member("environment", env),
                Member("enabled", "true")
            ];
            return Quote(McpServerSpec.Name) + ": {" + newline +
                   string.Join("," + newline, members.Select(property => inner + property)) + newline + indent + "}";
        }
        if (target.IncludeType) properties.Add(Member("type", Quote("stdio")));
        properties.Add(Member("command", Quote(spec.Command)));
        properties.Add(Member("args", "[" + string.Join(", ", spec.Args.Select(Quote)) + "]"));
        properties.Add(Member("env", env));
        return Quote(McpServerSpec.Name) + ": {" + newline +
               string.Join("," + newline, properties.Select(property => inner + property)) + newline + indent + "}";
    }

    private static string Member(string key, string value) => Quote(key) + ": " + value;

    private static string Quote(string value)
    {
        var builder = new StringBuilder("\"");
        foreach (var character in value)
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
        return builder.Append('"').ToString();
    }

    // ---- Scanner ----

    private enum NodeKind { Object, Other }

    private readonly record struct MemberSpan(string Key, int Start, int End, Node Value);

    private readonly record struct Node(NodeKind Kind, int Start, int End, List<MemberSpan>? Members);

    private static bool TryParse(string text, out Node root, out string error)
    {
        root = default;
        try
        {
            var position = SkipTrivia(text, 0, stopAtNewline: false, strict: true);
            root = ParseValue(text, ref position, 0);
            position = SkipTrivia(text, position, stopAtNewline: false, strict: true);
            if (position != text.Length) throw new FormatException(Loc.Source("Unexpected text after the top-level value."));
            error = string.Empty;
            return true;
        }
        catch (FormatException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static Node ParseValue(string text, ref int position, int depth)
    {
        if (depth > 64) throw new FormatException(Loc.Source("The JSON is nested too deeply."));
        if (position >= text.Length) throw new FormatException(Loc.Source("The JSON ends unexpectedly."));
        var start = position;
        switch (text[position])
        {
            case '{':
                return ParseObjectNode(text, ref position, depth);
            case '[':
                position++;
                position = SkipTrivia(text, position, false, true);
                while (position < text.Length && text[position] != ']')
                {
                    ParseValue(text, ref position, depth + 1);
                    position = SkipTrivia(text, position, false, true);
                    if (position < text.Length && text[position] == ',')
                        position = SkipTrivia(text, position + 1, false, true);
                    else break;
                }
                Expect(text, ref position, ']');
                return new Node(NodeKind.Other, start, position, null);
            case '"':
                ParseString(text, ref position);
                return new Node(NodeKind.Other, start, position, null);
            default:
                while (position < text.Length && IsLiteralCharacter(text[position])) position++;
                if (position == start) throw new FormatException(Loc.Source("Unexpected character at offset {0}.", start));
                ValidateLiteral(text.Substring(start, position - start));
                return new Node(NodeKind.Other, start, position, null);
        }
    }

    private static Node ParseObjectNode(string text, ref int position, int depth)
    {
        var start = position;
        position++;
        var members = new List<MemberSpan>();
        position = SkipTrivia(text, position, false, true);
        while (position < text.Length && text[position] != '}')
        {
            if (text[position] != '"') throw new FormatException(Loc.Source("Expected a property name at offset {0}.", position));
            var memberStart = position;
            var key = ParseString(text, ref position);
            position = SkipTrivia(text, position, false, true);
            Expect(text, ref position, ':');
            position = SkipTrivia(text, position, false, true);
            var value = ParseValue(text, ref position, depth + 1);
            members.Add(new MemberSpan(key, memberStart, position, value));
            position = SkipTrivia(text, position, false, true);
            if (position < text.Length && text[position] == ',')
                position = SkipTrivia(text, position + 1, false, true);
            else break;
        }
        Expect(text, ref position, '}');
        return new Node(NodeKind.Object, start, position, members);
    }

    private static void Expect(string text, ref int position, char expected)
    {
        if (position >= text.Length || text[position] != expected)
            throw new FormatException(Loc.Source("Expected '{0}' at offset {1}.", expected, position));
        position++;
    }

    private static string ParseString(string text, ref int position)
    {
        position++;
        var builder = new StringBuilder();
        while (position < text.Length)
        {
            var character = text[position++];
            if (character == '"') return builder.ToString();
            if (character == '\n' || character == '\r') break;
            if (character != '\\') { builder.Append(character); continue; }
            if (position >= text.Length) break;
            var escape = text[position++];
            switch (escape)
            {
                case '"': builder.Append('"'); break;
                case '\\': builder.Append('\\'); break;
                case '/': builder.Append('/'); break;
                case 'b': builder.Append('\b'); break;
                case 'f': builder.Append('\f'); break;
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'u':
                    if (position + 4 > text.Length ||
                        !int.TryParse(text.Substring(position, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                        throw new FormatException(Loc.Source("A string has a bad unicode escape."));
                    builder.Append((char)code);
                    position += 4;
                    break;
                default:
                    throw new FormatException(Loc.Source("A string has a bad escape."));
            }
        }
        throw new FormatException(Loc.Source("A string is not closed."));
    }

    private static bool IsLiteralCharacter(char character) =>
        char.IsLetterOrDigit(character) || character is '-' or '+' or '.';

    private static void ValidateLiteral(string literal)
    {
        if (literal is "true" or "false" or "null") return;
        if (!double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            throw new FormatException(Loc.Source("'{0}' is not a JSON value.", literal));
    }

    /// <summary>Skips whitespace and comments; with <paramref name="stopAtNewline" /> only up to the end of the line.</summary>
    private static int SkipTrivia(string text, int position, bool stopAtNewline, bool strict = false)
    {
        while (position < text.Length)
        {
            var character = text[position];
            if (character == ' ' || character == '\t') { position++; continue; }
            if (character == '\r' || character == '\n')
            {
                if (stopAtNewline) return position;
                position++;
                continue;
            }
            if (character == '/' && position + 1 < text.Length && text[position + 1] == '/')
            {
                while (position < text.Length && text[position] != '\n') position++;
                continue;
            }
            if (character == '/' && position + 1 < text.Length && text[position + 1] == '*')
            {
                var close = text.IndexOf("*/", position + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    if (strict) throw new FormatException(Loc.Source("A comment is not closed."));
                    return text.Length;
                }
                position = close + 2;
                continue;
            }
            break;
        }
        return position;
    }
}
