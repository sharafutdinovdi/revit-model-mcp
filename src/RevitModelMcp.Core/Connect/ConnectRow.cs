using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Connect;

/// <summary>What the one button of a row does.</summary>
public enum ConnectRowAction
{
    /// <summary>No button.</summary>
    None,

    /// <summary>Add the entry.</summary>
    Connect,

    /// <summary>Replace an entry that starts another command.</summary>
    Update,

    /// <summary>Repeat a failed change for the failed parts.</summary>
    TryAgain,

    /// <summary>Look into a network folder.</summary>
    Check
}

/// <summary>How a line of a row reads.</summary>
public enum ConnectRowTone { Success, Warning, Error, Neutral }

/// <summary>One line under the name of an app.</summary>
public sealed record ConnectRowLine(string Text, ConnectRowTone Tone);

/// <summary>Everything the Connect AI app window shows for one app, in words for people who never heard of MCP.</summary>
/// <param name="Action">The button.</param>
/// <param name="Targets">The parts the button changes.</param>
/// <param name="Lines">The state or the result.</param>
/// <param name="Change">What the button does to the parts.</param>
/// <param name="CanDisconnect">Whether at least one part has the entry.</param>
/// <param name="AskQuestion">Whether to suggest the first question.</param>
/// <param name="Detail">The technical text behind an error, or null.</param>
/// <param name="ConnectsMissing">Whether an update can also connect a part that has no entry yet.</param>
public sealed record ConnectRow(
    ConnectRowAction Action,
    IReadOnlyList<McpClientTarget> Targets,
    IReadOnlyList<ConnectRowLine> Lines,
    ConnectChange Change = ConnectChange.Connect,
    bool CanDisconnect = false,
    bool AskQuestion = false,
    string? Detail = null,
    bool ConnectsMissing = false)
{
    /// <summary>The first question to ask after connecting.</summary>
    public static string Question => Loc.T("What model is open in Revit?");

    /// <summary>The row for the state that was read from the settings.</summary>
    public static ConnectRow For(ConnectAppSnapshot snapshot)
    {
        var app = snapshot.App;
        if (snapshot.IsNetwork && snapshot.Statuses.Count == 0)
            return new ConnectRow(ConnectRowAction.Check, [], [new(Loc.T("The settings are in a network folder. Not checked."), ConnectRowTone.Neutral)]);
        var open = snapshot.Statuses.Where(status => status.State != McpClientState.Configured).ToList();
        // A server on another computer was set up on purpose, so no button replaces it.
        var targets = open.Where(status => status.State != McpClientState.RemoteServer).Select(status => status.Target).ToList();
        var canDisconnect = snapshot.Statuses.Any(HasEntry);
        switch (snapshot.State)
        {
            case McpClientState.NotConfigured:
                return new ConnectRow(ConnectRowAction.Connect, targets, OpenLines(app, open, canDisconnect), CanDisconnect: canDisconnect, Detail: UnreadableDetail(open));
            case McpClientState.ConfiguredDifferentCommand:
                return new ConnectRow(ConnectRowAction.Update, targets,
                    snapshot.Statuses.All(status => status.State == McpClientState.ConfiguredDifferentCommand)
                        ? [new(Loc.T("Uses other Model MCP settings."), ConnectRowTone.Warning)]
                        : OpenLines(app, open, true, true),
                    ConnectChange.Update, CanDisconnect: true, Detail: UnreadableDetail(open),
                    ConnectsMissing: open.Any(status => status.State == McpClientState.NotConfigured || ConnectsUnread(status)));
            case McpClientState.Unreadable:
                // A share may only be offline, so a network folder is checked again before anything is written.
                return new ConnectRow(snapshot.IsNetwork ? ConnectRowAction.Check : ConnectRowAction.TryAgain, targets,
                    OpenLines(app, open, true).Distinct().ToList(),
                    CanDisconnect: canDisconnect, Detail: UnreadableDetail(open));
            case McpClientState.RemoteServer:
                return new ConnectRow(ConnectRowAction.None, [],
                    snapshot.Statuses.All(status => status.State == McpClientState.RemoteServer)
                        ? [new(Loc.T("Set to use a remote server."), ConnectRowTone.Neutral)]
                        : OpenLines(app, open, true),
                    CanDisconnect: true);
            case McpClientState.Configured:
                return new ConnectRow(ConnectRowAction.None, [], [new(Loc.T("Connected"), ConnectRowTone.Success)], CanDisconnect: true);
            default:
                return new ConnectRow(ConnectRowAction.Connect, targets, []);
        }
    }

    /// <summary>The row for a network folder the user asked to check.</summary>
    public static ConnectRow AfterCheck(ConnectAppSnapshot snapshot) => snapshot.Statuses.Count == 0
        ? new ConnectRow(ConnectRowAction.Check, [], [new(Loc.F("{0} was not found in the network folder.", snapshot.App.Name), ConnectRowTone.Neutral)])
        : For(snapshot);

    /// <summary>The row right after a change.</summary>
    /// <param name="snapshot">The state read after the change.</param>
    /// <param name="change">What was asked for.</param>
    /// <param name="results">The result of each part that was changed.</param>
    public static ConnectRow After(ConnectAppSnapshot snapshot, ConnectChange change, IReadOnlyList<ConnectPartResult> results)
    {
        var app = snapshot.App;
        var connect = change != ConnectChange.Disconnect;
        var expected = connect ? McpClientState.Configured : McpClientState.NotConfigured;
        // A change counts only when the settings read afterwards show it.
        var failed = results.Select(result => result.Failure is null && result.Changed && Status(result.Part)?.State != expected
            ? result with { Failure = ConnectFailure.NotConfirmed, Detail = Found(Status(result.Part)) }
            : result).Where(result => result.Failure is not null).ToList();
        var notes = results.Where(result => result.Skill?.Status is AgentSkillStatus.SkippedModified or AgentSkillStatus.Failed)
            .Select(result => new ConnectRowLine(AgentSkillInstaller.Describe(result.Skill!), ConnectRowTone.Neutral));
        if (failed.Count == 0)
        {
            var current = For(snapshot);
            if (!results.Any(result => result.Changed) ||
                snapshot.Statuses.Any(status => status.State != expected && !(connect && status.State == McpClientState.RemoteServer)))
                return current with { Lines = [.. current.Lines, .. notes] };
            var remote = snapshot.Statuses.Where(status => status.State == McpClientState.RemoteServer).ToList();
            // The remote part comes first, so the test question stays below the part that connected.
            IEnumerable<ConnectRowLine> connected = remote.Count == 0
                ? [new(app.ConnectedText, ConnectRowTone.Success)]
                : [.. OpenLines(app, remote, true), .. results.Where(result => result.Changed).Select(result =>
                    new ConnectRowLine(Loc.F("{0} connected. Restart {1} to finish.", app.PartName(result.Part), app.RestartName), ConnectRowTone.Success))];
            return connect
                ? new ConnectRow(ConnectRowAction.None, [], [.. connected, .. notes],
                    CanDisconnect: true, AskQuestion: true)
                : current with { Lines = [new(app.DisconnectedText, ConnectRowTone.Neutral)] };
        }

        var failedParts = failed.Select(result => result.Part).ToList();
        var done = snapshot.Statuses.Where(status => status.State == expected && !failedParts.Contains(status.Target))
            .Select(status => status.Target).ToList();
        List<ConnectRowLine> lines =
        [
            .. done.Select(part => new ConnectRowLine(
                connect ? Loc.F("{0} connected.", app.PartName(part)) : Loc.F("{0} disconnected.", app.PartName(part)), ConnectRowTone.Success)),
            .. failed.Select(result => new ConnectRowLine(FailedText(result), ConnectRowTone.Error)).Distinct()
        ];
        return new ConnectRow(ConnectRowAction.TryAgain, failedParts, [.. lines, .. notes], change,
            CanDisconnect: snapshot.Statuses.Any(HasEntry),
            Detail: Technical(failed.Select(result => (result.Part, result.Detail))));

        string FailedText(ConnectPartResult result)
        {
            var reason = Reason(app, result.Part, result.Failure!.Value);
            if (IsWholeSentence(result)) return reason;
            if (done.Count == 0) return connect ? Loc.F("Could not connect. {0}", reason) : Loc.F("Could not disconnect. {0}", reason);
            var name = app.PartName(result.Part);
            return connect ? Loc.F("{0} did not connect.", name) : Loc.F("{0} did not disconnect.", name);
        }

        McpClientStatus? Status(McpClientTarget part) => snapshot.Statuses.FirstOrDefault(status => status.Target == part);
    }

    private static IReadOnlyList<ConnectRowLine> OpenLines(ConnectApp app, IReadOnlyList<McpClientStatus> open, bool nameMissing, bool updates = false) =>
        open.Where(status => nameMissing || status.State != McpClientState.NotConfigured).Select(status => status.State switch
        {
            McpClientState.ConfiguredDifferentCommand => new ConnectRowLine(Loc.F("{0} uses other Model MCP settings.", app.PartName(status.Target)), ConnectRowTone.Warning),
            McpClientState.RemoteServer => new ConnectRowLine(Loc.F("{0} is set to use a remote server.", app.PartName(status.Target)), ConnectRowTone.Neutral),
            McpClientState.Unreadable when ConnectsUnread(status) =>
                new ConnectRowLine(Loc.F("The settings of {0} cannot be read. The button tries to connect it too.", app.PartName(status.Target)), ConnectRowTone.Error),
            McpClientState.Unreadable => new ConnectRowLine(Reason(app, status.Target, ConnectFailure.SettingsUnreadable), ConnectRowTone.Error),
            _ => new ConnectRowLine(updates
                ? Loc.F("{0} is not connected yet. The button connects it too.", app.PartName(status.Target))
                : Loc.F("{0} is not connected yet.", app.PartName(status.Target)), ConnectRowTone.Neutral)
        }).ToList();

    // The claude command adds the entry itself, so it works without the settings file being read first.
    private static bool ConnectsUnread(McpClientStatus status) =>
        status.State == McpClientState.Unreadable && status.Target.Id == McpClientLocator.ClaudeCodeId;

    private static string? UnreadableDetail(IReadOnlyList<McpClientStatus> open)
    {
        var unreadable = open.Where(status => status.State == McpClientState.Unreadable).ToList();
        return unreadable.Count == 0 ? null : Technical(unreadable.Select(status => (status.Target, status.Detail)));
    }

    private static bool IsWholeSentence(ConnectPartResult result) =>
        result.Failure is ConnectFailure.OwnSettings or ConnectFailure.NotConfirmed;

    private static string Found(McpClientStatus? status) => status?.State switch
    {
        McpClientState.Configured or McpClientState.RemoteServer => Loc.T("After the change the entry is still there."),
        McpClientState.ConfiguredDifferentCommand => Loc.T("After the change the entry starts another command."),
        McpClientState.NotConfigured => Loc.T("After the change there is no entry."),
        McpClientState.Unreadable => Loc.F("After the change the settings cannot be read. {0}", Loc.Message(status.Detail)),
        _ => Loc.T("After the change the app was not found.")
    };

    private static bool HasEntry(McpClientStatus status) =>
        status.State is McpClientState.Configured or McpClientState.ConfiguredDifferentCommand or McpClientState.RemoteServer;

    private static string Reason(ConnectApp app, McpClientTarget part, ConnectFailure failure)
    {
        var name = part.Id == McpClientLocator.ClaudeCodeId ? part.DisplayName : app.Name;
        return failure switch
        {
            ConnectFailure.SettingsUnreadable => Loc.F("The {0} settings file cannot be read.", name),
            ConnectFailure.SettingsNotChanged => Loc.F("The {0} settings file was not changed.", name),
            ConnectFailure.OwnSettings => Loc.F("{0} has its own settings for Model MCP. They were not changed.", name),
            ConnectFailure.NotConfirmed => Loc.F("The change in the {0} settings could not be confirmed.", name),
            _ => Loc.F("{0} did not accept the change.", name)
        };
    }

    private static string Technical(IEnumerable<(McpClientTarget Part, string? Detail)> failures) =>
        string.Join("\n\n", failures.Select(failure => $"{failure.Part.ConfigPath}\n{Loc.Message(failure.Detail)}"));
}
