using System.Text;

namespace RevitModelMcp.Core.Connect;

/// <summary>
///     The one server entry the add-in writes into AI app configurations: the launcher program and its arguments.
///     The bundled executable of the MSI needs neither uv nor Python; <c>uvx revit-model-mcp</c> is the fallback.
/// </summary>
public sealed record McpServerSpec(string Command, IReadOnlyList<string> Args)
{
    /// <summary>The key of the entry in every client configuration.</summary>
    public const string Name = "revit-model-mcp";

    /// <summary>The file name of the bundled server executable.</summary>
    public const string ExecutableName = "revit-model-mcp.exe";

    /// <summary>The documented local registration through uv.</summary>
    public static McpServerSpec Uvx { get; } = new("uvx", [Name]);

    /// <summary>The environment the server needs to talk to the Revit on this workstation.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Env { get; } =
    [
        new("REVIT_MCP_HOST", "local"),
        new("REVIT_MCP_REDACT_PATHS", "1")
    ];

    /// <summary>Whether the add-in sets this variable. Others belong to the user and survive an update.</summary>
    internal static bool OwnsEnv(string key) => Env.Any(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a <c>REVIT_MCP_HOST</c> value sends the work to another computer.</summary>
    internal static bool IsRemoteHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && !string.Equals(host!.Trim(), "local", StringComparison.OrdinalIgnoreCase);

    // Documented server options that work with the local transport.
    private static readonly HashSet<string> UserOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "REVIT_MCP_ACTIVATE_TASK",
        "REVIT_MCP_AUDIT_DIR",
        "REVIT_MCP_CHANNEL_DIR",
        "REVIT_MCP_EXCHANGE_ROOT",
        "REVIT_MCP_NO_UPDATE_CHECK",
        "REVIT_MCP_OUTPUT_ROOT",
#if !STORE_CHANNEL
        "REVIT_MCP_PACK_CATALOG_URL",
#endif
        "REVIT_MCP_PICKUP_TIMEOUT_SECONDS",
        "REVIT_MCP_TOOL_BUDGET_S",
        "REVIT_MCP_TOOLSETS"
    };

    /// <summary>
    ///     Whether the connection check compares this variable. A supported user option, a proxy or a certificate path is
    ///     the user's choice; any other server variable is unknown, obsolete or meant for another transport.
    /// </summary>
    internal static bool IsCheckedEnv(string key) =>
        key.StartsWith("REVIT_MCP_", StringComparison.OrdinalIgnoreCase) && !UserOptions.Contains(key);

    /// <summary>Runs the bundled server executable at <paramref name="path" /> directly.</summary>
    public static McpServerSpec ForExecutable(string path) => new(path, []);

    /// <summary>
    ///     Picks the first candidate path of the bundled executable that exists. Without one the uvx fallback is used,
    ///     except in the store channel, which never starts a package download: there the result is <see langword="null" />.
    /// </summary>
    /// <param name="candidates">Absolute executable paths in order of preference.</param>
    /// <param name="fileExists">Tests whether a file exists.</param>
    /// <param name="storeChannel">Whether this is the store build, which has no uvx fallback.</param>
    public static McpServerSpec? Resolve(IEnumerable<string> candidates, Func<string, bool> fileExists, bool storeChannel = false)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && fileExists(candidate)) return ForExecutable(candidate);
        }

        return storeChannel ? null : Uvx;
    }

    /// <summary>
    ///     The places the bundled executable can be, for an add-in assembly in <paramref name="addinDirectory" />:
    ///     the store bundle (<c>Contents\server</c>, two levels above <c>Contents\&lt;year&gt;\RevitModelMcp</c>),
    ///     then the machine-wide and per-user MSI install folders.
    /// </summary>
    public static IReadOnlyList<string> BundledCandidates(string? addinDirectory, string? programFiles, string? localAppData)
    {
        var candidates = new List<string>();
        var contents = BundleContentsFolder(addinDirectory);
        if (contents is not null)
            candidates.Add(Combine(contents, "server", ExecutableName));
        if (!string.IsNullOrWhiteSpace(programFiles))
            candidates.Add(Combine(programFiles!, "Model MCP", "server", ExecutableName));
        if (!string.IsNullOrWhiteSpace(localAppData))
            candidates.Add(Combine(localAppData!, "Programs", "Model MCP", "server", ExecutableName));
        return candidates;
    }

    // <bundle>\Contents\<year>\RevitModelMcp -> <bundle>\Contents. Only a folder really named Contents counts, so
    // a server planted next to a machine-wide Addins folder is never picked up.
    private static string? BundleContentsFolder(string? addinDirectory)
    {
        if (string.IsNullOrWhiteSpace(addinDirectory)) return null;
        var parts = addinDirectory!.TrimEnd('\\', '/').Split('\\', '/');
        if (parts.Length < 3) return null;
        var contents = parts.Take(parts.Length - 2).ToArray();
        return string.Equals(contents[contents.Length - 1], "Contents", StringComparison.OrdinalIgnoreCase) ? string.Join("\\", contents) : null;
    }

    /// <summary>The Claude Code registration command, as documented in the README.</summary>
    public string ClaudeCodeCommand => "claude " + ClaudeCodeArguments;

    public string ClaudeCodeArguments =>
        "mcp add " + Name + " --scope user " + string.Join(" ", Env.Select(pair => "-e " + pair.Key + "=" + pair.Value)) +
        " -- " + string.Join(" ", new[] { Command }.Concat(Args).Select(ShellQuote));

    /// <summary>Removes the user scope entry through the Claude Code command.</summary>
    internal static string ClaudeCodeRemoveArguments => "mcp remove " + Name + " --scope user";

    /// <summary>Adds a complete JSON entry for the user through the Claude Code command.</summary>
    internal static string ClaudeCodeAddJsonArguments(string json) => "mcp add-json --scope user " + Name + " " + QuoteArgument(json);

    /// <summary>One argument in the quoting rules of Windows programs: backslashes count only before a quote.</summary>
    internal static string QuoteArgument(string value)
    {
        var builder = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { backslashes++; continue; }
            builder.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes).Append(character);
            backslashes = 0;
        }
        return builder.Append('\\', backslashes * 2).Append('"').ToString();
    }

    /// <summary>
    ///     Whether an existing entry launches the same program with the same arguments as <paramref name="spec" />.
    ///     Commands compare case-insensitively (Windows paths); arguments exactly. The environment is not compared.
    /// </summary>
    public static bool SameLaunch(string command, IReadOnlyList<string> args, McpServerSpec spec) =>
        string.Equals(command, spec.Command, StringComparison.OrdinalIgnoreCase) && args.SequenceEqual(spec.Args);

    /// <summary>A short label for the dialog text.</summary>
    public string Display => string.Join(" ", new[] { Command }.Concat(Args));

    // Windows separators regardless of the host, so a path stays valid in the clients' configuration files.
    private static string Combine(string first, params string[] rest) =>
        string.Join('\\', new[] { first.TrimEnd('\\', '/') }.Concat(rest));

    private static string ShellQuote(string value) =>
        value.Any(char.IsWhiteSpace) ? "\"" + value + "\"" : value;
}
