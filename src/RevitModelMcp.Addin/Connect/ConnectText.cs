namespace RevitModelMcp.Connect;

/// <summary>Connect AI app ribbon and window text; English in every Revit UI language. Row states live in the Core <c>ConnectRow</c>.</summary>
internal static class ConnectText
{
    public const string RibbonButton = "Connect AI app";
    public const string RibbonToolTip =
        "Connect Claude, Codex, Visual Studio Code, Cursor or OpenCode on this computer to the model open in Revit.";
    public const string Title = "Connect AI app";

    public const string Lead = "Choose the AI app you use. It will work with the model open in Revit.";
    public const string Looking = "Looking for AI apps...";
    public const string NothingFound = "No supported AI app was found on this computer. Install one from the list below, then open this window again.";
    public const string BundledServerMissing = "The bundled server was not found. Reinstall Model MCP.";

    public const string Connect = "Connect";
    public const string Update = "Update";
    public const string TryAgain = "Try again";
    public const string Check = "Check";
    public const string Connecting = "Connecting...";
    public const string Disconnecting = "Disconnecting...";
    public const string Checking = "Checking...";
    public const string ThenAsk = "Then ask:";
    public const string Copy = "Copy";
    public const string Copied = "Copied";
    public const string CopyFailed = "The clipboard is busy. Select the text and copy it by hand.";
    public const string ShowDetails = "Show details";
    public const string HideDetails = "Hide details";

    public const string Disconnect = "Disconnect";
    public const string OpenSettings = "Open settings file";
    public const string ShowBackup = "Show backup";

    public const string GetApp = "Get the app";
    public const string Advanced = "Advanced";
    public const string InstallSkill = "Teach the app how to use Revit tools (agent skill)";
    public const string TestConnection = "Test connection";
    public const string Testing = "Testing...";
    public const string RevitAccess =
        "Revit access: this window blocks Revit requests. Close it and ask your AI app to call revit_ping.";
    public const string CopyCommand = "Copy the Claude Code command";
    public const string CommandCopied = "Command copied. Run it in a terminal.";
    public const string ServerPath = "Server path";
    public const string UvNeeded = "The apps start the server with uv, so uv must be installed.";
    public const string OpenBackups = "Open backup folder";
    public const string Close = "Close";

    public static string OtherApps(int count) => $"Other supported apps ({count})";
}
