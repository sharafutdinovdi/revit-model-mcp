using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Connect;

/// <summary>Connect AI app ribbon and window text. Row states live in the Core <c>ConnectRow</c>.</summary>
internal static class ConnectText
{
    public static string RibbonButton => Loc.T("Connect\nAI app");
    public static string RibbonToolTip =>
        Loc.T("Connect Claude, Codex, Visual Studio Code, Cursor or OpenCode on this computer to the model open in Revit.");
    public static string Title => Loc.T("Connect AI app");

    public static string Lead => Loc.T("Connect an AI app to your Revit models. Restart the app after you connect it.");
    public static string Looking => Loc.T("Looking for AI apps...");
    public static string NothingFound => Loc.T("No supported AI app was found on this computer. Install one from the list below, then open this window again.");
    public static string BundledServerMissing => Loc.T("The bundled server was not found. Reinstall Model MCP.");
    public static string CannotOpen => Loc.T("The Connect AI app dialog could not open. See the add-in log.");

    public static string Connect => Loc.T("Connect");
    public static string Update => Loc.T("Update connection");
    public static string ConnectAndUpdate => Loc.T("Connect and update");
    public static string TryAgain => Loc.T("Try again");
    public static string Check => Loc.T("Check", "verb");
    public static string Connecting => Loc.T("Connecting...");
    public static string Disconnecting => Loc.T("Disconnecting...");
    public static string Checking => Loc.T("Checking...");
    public static string MoreActions => Loc.T("More actions");
    public static string Copy => Loc.T("Copy", "verb");
    public static string CopyQuestion => Loc.T("Copy the question");
    public static string Copied => Loc.T("Copied");
    public static string CopyFailed => Loc.T("The clipboard is busy. Select the text and copy it by hand.");
    public static string TextToCopy => Loc.T("Text to copy");
    public static string ErrorDetails => Loc.T("Error details");
    public static string ShowDetails => Loc.T("Show details");
    public static string HideDetails => Loc.T("Hide details");

    public static string Disconnect => Loc.T("Disconnect");
    public static string OpenSettings => Loc.T("Open settings file");
    public static string ShowBackup => Loc.T("Show backup");

    public static string GetApp => Loc.T("Get the app");
    public static string CannotOpenLink => Loc.T("Could not open link");
    public static string CannotOpenFolder => Loc.T("Could not open the folder");
    public static string Advanced => Loc.T("Advanced");
    public static string InstallSkill => Loc.T("Add Revit instructions to the AI app");
    public static string CheckSetup => Loc.T("Check setup");
    public static string CopyCommand => Loc.T("Copy the Claude Code command");
    public static string CommandCopied => Loc.T("Command copied. Run it in a terminal.");
    public static string ServerPath => Loc.T("Server path");
    public static string UvNeeded => Loc.T("The apps start the server with uv, so uv must be installed.");
    public static string OpenBackups => Loc.T("Open backup folder");
    public static string Close => Loc.T("Close");

    public static string OtherApps(int count) => Loc.F("Other supported apps ({0})", count);
    public static string ThenAsk(string question) => Loc.F("Then ask: \"{0}\"", question);
    public static string CheckRevit(string question) => Loc.F("To check Revit, close this window and ask your AI app: \"{0}\"", question);
    public static string OpenSettingsOf(string app) => Loc.F("Open settings file: {0}", app);
    public static string OpenAddress(string address) => Loc.F("Open this address in your browser: {0}", address);
    public static string OpenFile(string path) => Loc.F("Open this file yourself: {0}", path);

    public static string GetAppName(string app) => Loc.F("Get the app: {0}", app);
    public static string MoreActionsName(string app) => Loc.F("More actions for {0}", app);
    public static string ConnectName(string app) => Loc.F("Connect {0}", app);
    public static string UpdateName(string app) => Loc.F("Update connection: {0}", app);
    public static string ConnectAndUpdateName(string app) => Loc.F("Connect and update: {0}", app);
    public static string TryAgainName(string app) => Loc.F("Try again {0}", app);
    public static string CheckName(string app) => Loc.F("Check {0}", app);
    public static string ConnectingName(string app) => Loc.F("Connecting... {0}", app);
    public static string DisconnectingName(string app) => Loc.F("Disconnecting... {0}", app);
    public static string CheckingName(string app) => Loc.F("Checking... {0}", app);
}
