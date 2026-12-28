using System.ComponentModel;
using System.Diagnostics;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Connect;

public sealed class InstallerConnect
{
    private readonly McpClientConfigurator _configurator;
    private readonly McpServerSpec _spec;
    private readonly Func<string, string, int, string?> _runCommand;

    public InstallerConnect(string appData, string localAppData, string home, McpServerSpec spec,
        string? searchPath, Func<string, string, int, string?>? runCommand = null, string? codexHome = null)
    {
        _spec = spec;
        _configurator = new McpClientConfigurator(spec: spec);
        _runCommand = runCommand ?? RunCommand;
        Targets = McpClientLocator.Discover(appData, localAppData, home, codexHome)
            .Where(target => !McpClientLocator.IsNetworkCodex(target, codexHome) && Directory.Exists(target.InstallProbe)).ToArray();
        ClaudeExecutable = FindClaude(searchPath);
    }

    /// <summary>The first <c>claude.exe</c> in the local folders of a PATH value, or null.</summary>
    public static string? FindClaude(string? searchPath) => (searchPath ?? "").Split(Path.PathSeparator)
        .Select(entry => LocalFolder(entry.Trim().Trim('"')))
        .Where(folder => folder is not null)
        .Select(folder => Path.Combine(folder!, "claude.exe"))
        .FirstOrDefault(File.Exists);

    /// <summary>
    ///     The absolute folder of a PATH entry, or null for an empty, unusable or network one. A relative entry is on the
    ///     network when the current folder is.
    /// </summary>
    internal static string? LocalFolder(string entry, Func<string, string>? fullPath = null, Func<string, DriveType>? driveType = null)
    {
        if (entry.Length == 0) return null;
        try
        {
            if (!IsLocalFolder(entry, driveType)) return null;
            var folder = (fullPath ?? Path.GetFullPath)(entry);
            return IsLocalFolder(folder, driveType) ? folder : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>False for UNC paths and mapped network drives. Looking there can block and contacts a server.</summary>
    internal static bool IsLocalFolder(string folder, Func<string, DriveType>? driveType = null)
    {
        if (folder.Length < 2) return true;
        if ((folder[0] is '\\' or '/') && (folder[1] is '\\' or '/')) return false;
        return folder[1] != ':' || (driveType ?? (drive => new DriveInfo(drive).DriveType))(folder.Substring(0, 2)) != DriveType.Network;
    }

    public IReadOnlyList<McpClientTarget> Targets { get; }
    public string? ClaudeExecutable { get; }

    public string Connect(McpClientTarget target)
    {
        if (!Targets.Contains(target)) throw new ArgumentException("The app was not detected.", nameof(target));
        try
        {
            var state = _configurator.Inspect(target).State;
            if (state == McpClientState.Unreadable) return Loc.T("Failed: the app settings cannot be read. Open Connect AI app in Revit for details.");
            var change = state == McpClientState.ConfiguredDifferentCommand
                ? _configurator.Update(target)
                : _configurator.Add(target);
            if (!change.Changed)
                return ConnectionCheck.Clients([target], _spec).All(result => result.Level == ConnectionCheckLevel.Ok)
                    ? Loc.T("Already configured. Restart the app.")
                    : Loc.T("Already configured, but its settings differ. Check the entry in Connect AI app in Revit.");
            return change.BackupPath is null
                ? Loc.T("Connected. Restart the app.")
                : Loc.F("Connected. Restart the app. Backup: {0}", change.BackupPath);
        }
        catch (McpConfigException exception)
        {
            return Loc.F("Failed: {0}", Loc.Message(exception.Message));
        }
    }

    public string ConnectClaudeCode()
    {
        if (ClaudeExecutable is null) return Loc.F("Failed: {0}", Loc.T("claude.exe was not found on PATH."));
        var error = _runCommand(ClaudeExecutable, _spec.ClaudeCodeArguments, 30000);
        return error is null ? Loc.T("Connected for this user. Restart Claude Code.") : Loc.F("Failed: {0}", Loc.Message(error));
    }

    public static string? RunCommand(string executable, string arguments, int timeoutMilliseconds)
    {
        if (timeoutMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
        try
        {
            using var process = Process.Start(new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process is null) return Loc.Source("The command could not be started.");
            if (!process.WaitForExit(timeoutMilliseconds))
            {
                process.Kill();
                return Loc.Source("The command timed out. Check Claude Code settings before trying again.");
            }
            return process.ExitCode == 0 ? null : Loc.Source("Claude Code returned exit code {0}. Run claude mcp list in a terminal for details.", process.ExitCode);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return exception.Message;
        }
    }
}
