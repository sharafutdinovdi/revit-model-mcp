using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Connect;

/// <summary>What the user asked for.</summary>
public enum ConnectChange
{
    /// <summary>Add the missing entry. An entry that starts another command stays as it is.</summary>
    Connect,

    /// <summary>Add the missing entry, or replace one that starts another command.</summary>
    Update,

    /// <summary>Remove the entry.</summary>
    Disconnect
}

/// <summary>Why a part was not changed.</summary>
public enum ConnectFailure
{
    /// <summary>The settings file cannot be read or parsed.</summary>
    SettingsUnreadable,

    /// <summary>The settings file was left as it was.</summary>
    SettingsNotChanged,

    /// <summary>The Claude Code command failed.</summary>
    CommandFailed,

    /// <summary>The Claude Code entry holds the user's own settings, so it was left as it was.</summary>
    OwnSettings,

    /// <summary>The settings read after the change do not show it.</summary>
    NotConfirmed
}

/// <summary>The outcome for one part of an app.</summary>
/// <param name="Part">The part.</param>
/// <param name="Changed">False when the part already had the requested state.</param>
/// <param name="Failure">Why it failed; otherwise null.</param>
/// <param name="Detail">The technical text of the failure; otherwise null.</param>
/// <param name="Skill">What happened to the agent skill; null when none was requested or the app has no skill folder.</param>
public sealed record ConnectPartResult(McpClientTarget Part, bool Changed, ConnectFailure? Failure = null, string? Detail = null, AgentSkillResult? Skill = null);

/// <summary>
///     Connects and disconnects whole apps: settings files through <see cref="McpClientConfigurator" />, Claude Code through
///     its own command line. Reads files and starts processes, so callers keep it off the UI thread.
/// </summary>
/// <param name="spec">The server entry.</param>
/// <param name="claudeExecutable">The Claude Code program, or null when there is none.</param>
/// <param name="codexHome">The <c>CODEX_HOME</c> folder, or null.</param>
/// <param name="claudeConfigFolder">The <c>CLAUDE_CONFIG_DIR</c> folder, or null.</param>
/// <param name="runCommand">Runs a program with arguments and a timeout in milliseconds; returns null or the error.</param>
/// <param name="clock">The time for backup names.</param>
public sealed class AppConnector(McpServerSpec spec, string? claudeExecutable = null, string? codexHome = null, string? claudeConfigFolder = null,
    Func<string, string, int, string?>? runCommand = null, Func<DateTime>? clock = null)
{
    private const int CommandTimeoutMilliseconds = 30000;
    private readonly McpClientConfigurator _configurator = new(clock, spec);
    private readonly Func<string, string, int, string?> _runCommand = runCommand ?? InstallerConnect.RunCommand;

    /// <summary>Reads the state of one app without changing anything.</summary>
    /// <param name="app">The app.</param>
    /// <param name="contactNetwork">Whether the user asked to look into a network folder.</param>
    public ConnectAppSnapshot Inspect(ConnectApp app, bool contactNetwork = false)
    {
        var network = app.Parts.Any(part => McpClientLocator.IsNetworkCodex(part, codexHome));
        if (network && !contactNetwork) return new ConnectAppSnapshot(app, [], true, [], null);
        var statuses = app.Parts.Select(InspectPart).Where(status => status.State != McpClientState.NotInstalled).ToList();
        if (statuses.Count == 0) return new ConnectAppSnapshot(app, [], network, [], null);
        var parts = statuses.Select(status => status.Target).ToList();
        var local = parts.Where(part => !IsNetworkClaudeCode(part)).ToList();
        return new ConnectAppSnapshot(app.WithParts(parts), statuses, network,
            local.Where(part => File.Exists(part.ConfigPath)).ToList(),
            local.Select(McpClientConfigurator.LatestBackup).Where(backup => backup is not null)
                .OrderByDescending(backup => backup!.Stamp, StringComparer.Ordinal).FirstOrDefault());
    }

    /// <summary>Changes the given parts one after the other. A failed part never stops the next one.</summary>
    /// <param name="change">What to do.</param>
    /// <param name="parts">The parts to change.</param>
    /// <param name="skills">Installs the agent skill for each connected part; null leaves the skill alone.</param>
    public IReadOnlyList<ConnectPartResult> Apply(ConnectChange change, IEnumerable<McpClientTarget> parts, AgentSkillInstaller? skills = null) =>
        parts.Select(part =>
        {
            var result = part.Id == McpClientLocator.ClaudeCodeId ? ApplyClaudeCode(change, part) : ApplyFile(change, part);
            return change != ConnectChange.Disconnect && result.Failure is null && skills is not null && SkillClient(part.Id) is { } client
                ? result with { Skill = skills.Install(client) }
                : result;
        }).ToList();

    private static string? SkillClient(string partId) => partId switch
    {
        McpClientLocator.ClaudeCodeId => "claude",
        "cursor" or "codex" or "vscode" => partId,
        _ => null
    };

    private bool IsNetworkClaudeCode(McpClientTarget part) => McpClientLocator.IsNetworkClaudeCode(part, claudeConfigFolder);

    private McpClientStatus InspectPart(McpClientTarget part) => IsNetworkClaudeCode(part)
        ? new McpClientStatus(part, McpClientState.Unreadable, Loc.Source("CLAUDE_CONFIG_DIR is a network folder, so it was not read."))
        : _configurator.Inspect(part);

    private ConnectPartResult ApplyFile(ConnectChange change, McpClientTarget part)
    {
        var status = InspectPart(part);
        if (status.State == McpClientState.Unreadable)
            return new ConnectPartResult(part, false, ConnectFailure.SettingsUnreadable, status.Detail);
        if (IsDone(change, status.State)) return new ConnectPartResult(part, false);
        try
        {
            var outcome = change == ConnectChange.Disconnect ? _configurator.Remove(part)
                : status.State == McpClientState.ConfiguredDifferentCommand ? _configurator.Update(part)
                : _configurator.Add(part);
            return new ConnectPartResult(part, outcome.Changed);
        }
        catch (McpConfigException exception)
        {
            return new ConnectPartResult(part, false, ConnectFailure.SettingsNotChanged, exception.Message);
        }
    }

    // Claude Code owns its settings file, so it is only read here and changed through the claude command.
    private ConnectPartResult ApplyClaudeCode(ConnectChange change, McpClientTarget part)
    {
        var status = InspectPart(part);
        if (IsDone(change, status.State)) return new ConnectPartResult(part, false);
        string? error;
        try
        {
            if (change == ConnectChange.Update && status.State == McpClientState.ConfiguredDifferentCommand) return ReplaceInClaudeCode(part);
            error = change == ConnectChange.Disconnect ? Run(McpServerSpec.ClaudeCodeRemoveArguments)
                : Run(spec.ClaudeCodeArguments);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or McpConfigException)
        {
            return new ConnectPartResult(part, false, ConnectFailure.SettingsUnreadable, exception.Message);
        }
        if (error is null) return new ConnectPartResult(part, true);
        return status.State == McpClientState.Unreadable
            ? new ConnectPartResult(part, false, ConnectFailure.SettingsUnreadable, $"{Loc.Message(status.Detail)}\n{Loc.Message(error)}")
            : new ConnectPartResult(part, false, ConnectFailure.CommandFailed, error);
    }

    private static bool IsDone(ConnectChange change, McpClientState state) => change switch
    {
        ConnectChange.Disconnect => state == McpClientState.NotConfigured,
        ConnectChange.Connect => state is McpClientState.Configured or McpClientState.ConfiguredDifferentCommand or McpClientState.RemoteServer,
        _ => state is McpClientState.Configured or McpClientState.RemoteServer
    };

    // The claude command cannot overwrite an entry, so it is removed and added again. An entry with the user's own settings
    // is never touched: they could be lost, and secrets in them would appear on a command line.
    private ConnectPartResult ReplaceInClaudeCode(McpClientTarget part)
    {
        var text = McpClientConfigurator.Read(part.ConfigPath).Text;
        if (JsonConfigEditor.PlainCommand(part, text) is not { } previous)
            return new ConnectPartResult(part, false, ConnectFailure.OwnSettings,
                Loc.F("The entry has more than a command and arguments. To replace it, run \"claude {0}\" in a terminal, " +
                    "then the command from Advanced > Copy the Claude Code command.", McpServerSpec.ClaudeCodeRemoveArguments));
        var current = JsonConfigEditor.EntryText(part, text)!;
        var error = Run(McpServerSpec.ClaudeCodeRemoveArguments) ?? Run(spec.ClaudeCodeArguments);
        if (error is null) return new ConnectPartResult(part, true);
        // A command that failed or timed out may still have removed the entry.
        if (JsonConfigEditor.EntryText(part, McpClientConfigurator.Read(part.ConfigPath).Text) is not null)
            return new ConnectPartResult(part, false, ConnectFailure.CommandFailed, error);
        var restored = Run(McpServerSpec.ClaudeCodeAddJsonArguments(current)) is { } restoreError
            ? Loc.F("The previous entry could not be put back: {0}\nIts command was: {1}", Loc.Message(restoreError),
                string.Join(" ", previous.Select(McpServerSpec.QuoteArgument)))
            : Loc.T("The previous entry was put back.");
        return new ConnectPartResult(part, false, ConnectFailure.CommandFailed, $"{Loc.Message(error)}\n{restored}");
    }

    private string? Run(string arguments) => claudeExecutable is null
        ? Loc.Source("claude.exe was not found on PATH.")
        : _runCommand(claudeExecutable, arguments, CommandTimeoutMilliseconds);
}
