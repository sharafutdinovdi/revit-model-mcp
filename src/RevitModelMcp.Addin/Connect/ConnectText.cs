using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Connect;

/// <summary>Connect AI app ribbon and dialog text; English in every Revit UI language.</summary>
internal static class ConnectText
{
    public const string RibbonButton = "Connect AI app";
    public const string RibbonToolTip =
        "Add or remove the Revit Model MCP server in Claude Desktop, Cursor, Visual Studio Code, Codex and OpenCode on this computer, or copy the Claude Code command.";
    public const string Title = "Connect AI app";

    public static string Intro(McpServerSpec spec) => "Connect your AI app to Revit in one click.";

    public static string Details(McpServerSpec spec) =>
        $"Server: {spec.Display}. Existing config files are backed up beside the original before changes. " +
        (spec == McpServerSpec.Uvx
            ? "The apps start the server with uv, so uv must be installed."
            : "Neither uv nor Python is needed.") +
        " Restart the app afterwards.";

    public const string DetailsShow = "Details";
    public const string DetailsHide = "Hide details";
    public const string ShowCommand = "Show command";
    public const string HideCommand = "Hide command";

    public const string BundledServerMissing = "The bundled server was not found. Reinstall Model MCP.";

    public const string ClaudeCode = "Claude Code";
    public const string ClaudeCodeHint = "Run this in a terminal.";
    public const string CopyCommand = "Copy command";
    public const string Copied = "Command copied.";
    public const string CopyFailed = "The clipboard is busy. Select the command and copy it by hand.";
    public const string InstallSkill = "Install the Model MCP agent skill (SKILL.md) for supported apps";
    public const string Add = "Connect";
    public const string Connecting = "Connecting...";
    public const string Update = "Update";
    public const string Remove = "Remove";
    public const string Close = "Close";
    public const string NotInstalled = "Not installed";
    public const string NotConfigured = "Not configured";
    public const string Configured = "Configured";
    public const string ConfiguredDifferentCommand = "Configured (custom command)";
    public const string Unreadable = "Config unreadable";
    public const string Installed = "Installed";
    public const string NetworkFolder = "Network folder, not checked";
    public const string CheckNetwork = "Check";
    public const string Checking = "Checking the network folder...";
    public const string Connected = "Connected";

    public static string State(McpClientState state) => state switch
    {
        McpClientState.NotInstalled => NotInstalled,
        McpClientState.NotConfigured => NotConfigured,
        McpClientState.Configured => Configured,
        McpClientState.ConfiguredDifferentCommand => ConfiguredDifferentCommand,
        _ => Unreadable
    };

    /// <summary>Claude Code registers through its own CLI, so its config is not inspected: found on PATH, or connected from this window.</summary>
    public static string ClaudeCodeState(McpClientState state) => state switch
    {
        McpClientState.NotConfigured => Installed,
        McpClientState.Configured => Connected,
        _ => State(state)
    };

    public static string Added(string app, string? backup) =>
        $"Added to {app}. Restart {RestartApp(app)} to load it." + BackupNote(backup);

    public static string Removed(string app, string? backup) =>
        $"Removed from {app}. Restart {app} to apply it." + BackupNote(backup);

    public static string Updated(string app, string? backup) =>
        $"Updated in {app}. Restart {RestartApp(app)} to load it." + BackupNote(backup);

    public static string Unchanged(string app) => $"{app} already had that state; nothing was changed.";

    public static string Failed(string app, string reason) => $"{app}: {reason}";

    private static string RestartApp(string app) =>
        app == "Codex" ? "Codex (the ChatGPT app or the codex CLI)" : app;

    private static string BackupNote(string? backup) => backup is null ? string.Empty : $" Backup: {backup}";
}
