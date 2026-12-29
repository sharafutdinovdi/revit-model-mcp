using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Connect;

/// <summary>One row of the Connect AI app window. Claude is one app with several parts, every other app has one.</summary>
/// <param name="Id">Stable identifier: <c>claude</c>, <c>codex</c>, <c>vscode</c>, <c>cursor</c> or <c>opencode</c>.</param>
/// <param name="Name">The name of the app.</param>
/// <param name="Description">One line that says what the app is.</param>
/// <param name="DownloadUrl">The official download page.</param>
/// <param name="Parts">The settings files that each need the entry.</param>
public sealed record ConnectApp(string Id, string Name, string Description, string DownloadUrl, IReadOnlyList<McpClientTarget> Parts)
{
    private static string ClaudeDescription => Loc.T("Claude app (Chat and Code) and Claude Code in the terminal");
    private static string ClaudeAppDescription => Loc.T("Claude app (Chat and Code)");
    private static string ClaudeCodeName => Loc.T("Claude Code in the terminal");

    /// <summary>The supported apps in window order.</summary>
    /// <param name="targets">The result of <see cref="McpClientLocator.Discover" />.</param>
    /// <param name="claudeCode">The Claude Code settings, or null when Claude Code is not on this computer.</param>
    public static IReadOnlyList<ConnectApp> Group(IReadOnlyList<McpClientTarget> targets, McpClientTarget? claudeCode)
    {
        var claude = Targets("claude-desktop", "claude-desktop-store");
        if (claudeCode is not null) claude.Add(claudeCode);
        return
        [
            new("claude", "Claude", ClaudeDescription, "https://claude.com/download", claude),
            new("codex", "Codex", Loc.T("In the ChatGPT desktop app and the Codex terminal"), "https://chatgpt.com/codex/", Targets("codex")),
            new("vscode", "Visual Studio Code", Loc.T("Code editor with an AI chat"), "https://code.visualstudio.com/download", Targets("vscode")),
            new("cursor", "Cursor", Loc.T("Code editor with an AI chat (now Grok Build)"), "https://grok.com/product/download#build", Targets("cursor")),
            new("opencode", "OpenCode", Loc.T("AI helper for the terminal"), "https://opencode.ai/download", Targets("opencode"))
        ];

        List<McpClientTarget> Targets(params string[] ids) => targets.Where(target => ids.Contains(target.Id)).ToList();
    }

    /// <summary>The app with only the parts that exist, described by those parts.</summary>
    internal ConnectApp WithParts(IReadOnlyList<McpClientTarget> parts)
    {
        if (Id != "claude") return this with { Parts = parts };
        var code = parts.Any(part => part.Id == McpClientLocator.ClaudeCodeId);
        var app = parts.Any(part => part.Id != McpClientLocator.ClaudeCodeId);
        return this with
        {
            Parts = parts,
            Description = app && code ? ClaudeDescription : code ? ClaudeCodeName : ClaudeAppDescription
        };
    }

    /// <summary>The name of one part in a sentence.</summary>
    internal string PartName(McpClientTarget part) => part.Id switch
    {
        McpClientLocator.ClaudeCodeId => ClaudeCodeName,
        "claude-desktop-store" when Parts.Any(other => other.Id == "claude-desktop") => Loc.T("Claude app from the Microsoft Store"),
        "claude-desktop" or "claude-desktop-store" => Loc.T("Claude app"),
        _ => Name
    };

    /// <summary>What to do after connecting.</summary>
    internal string ConnectedText => Id == "codex"
        ? Loc.T("Connected. Restart the ChatGPT app or the Codex terminal to finish.")
        : Loc.F("Connected. Restart {0} to finish.", RestartName);

    /// <summary>What to do after disconnecting.</summary>
    internal string DisconnectedText => Id == "codex"
        ? Loc.T("Disconnected. Restart the ChatGPT app or the Codex terminal to finish.")
        : Loc.F("Disconnected. Restart {0} to finish.", RestartName);

    internal string RestartName => Id == "cursor" ? "Cursor (Grok Build)" : Name;

    /// <summary>
    ///     One state for all parts: another command comes first, because it is only replaced when the user asks for an update,
    ///     then a missing entry, then a file that cannot be read, then a server on another computer.
    ///     <see cref="McpClientState.Configured" /> needs every installed part to have the entry.
    /// </summary>
    public static McpClientState Combine(IEnumerable<McpClientState> states)
    {
        var installed = states.Where(state => state != McpClientState.NotInstalled).ToList();
        if (installed.Count == 0) return McpClientState.NotInstalled;
        foreach (var state in new[] { McpClientState.ConfiguredDifferentCommand, McpClientState.NotConfigured, McpClientState.Unreadable, McpClientState.RemoteServer })
            if (installed.Contains(state)) return state;
        return McpClientState.Configured;
    }
}

/// <summary>What was found for one app.</summary>
/// <param name="App">The app with the parts that exist on this computer.</param>
/// <param name="Statuses">The state of each part; empty for a network folder that was not contacted.</param>
/// <param name="IsNetwork">Whether the settings are in a network folder, which is contacted only after the user asks.</param>
/// <param name="SettingsFiles">The settings files that exist.</param>
/// <param name="Backup">The newest backup this add-in made of them, or null.</param>
public sealed record ConnectAppSnapshot(
    ConnectApp App,
    IReadOnlyList<McpClientStatus> Statuses,
    bool IsNetwork,
    IReadOnlyList<McpClientTarget> SettingsFiles,
    McpConfigBackup? Backup)
{
    /// <summary>Whether the app belongs in the main list. An unchecked network folder does, because nothing is known about it.</summary>
    public bool IsListed => IsNetwork || State != McpClientState.NotInstalled;

    internal McpClientState State => ConnectApp.Combine(Statuses.Select(status => status.State));
}
