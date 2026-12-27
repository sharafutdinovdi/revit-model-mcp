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
public sealed record ConnectRow(
    ConnectRowAction Action,
    IReadOnlyList<McpClientTarget> Targets,
    IReadOnlyList<ConnectRowLine> Lines,
    ConnectChange Change = ConnectChange.Connect,
    bool CanDisconnect = false,
    bool AskQuestion = false,
    string? Detail = null)
{
    /// <summary>The first question to ask after connecting.</summary>
    public const string Question = "What model is open in Revit?";

    /// <summary>The row for the state that was read from the settings.</summary>
    public static ConnectRow For(ConnectAppSnapshot snapshot)
    {
        var app = snapshot.App;
        if (snapshot.IsNetwork && snapshot.Statuses.Count == 0)
            return new ConnectRow(ConnectRowAction.Check, [], [new("The settings are in a network folder. Not checked.", ConnectRowTone.Neutral)]);
        var open = snapshot.Statuses.Where(status => status.State != McpClientState.Configured).ToList();
        var targets = open.Select(status => status.Target).ToList();
        var canDisconnect = snapshot.Statuses.Any(HasEntry);
        switch (snapshot.State)
        {
            case McpClientState.NotConfigured:
                return new ConnectRow(ConnectRowAction.Connect, targets, OpenLines(app, open, canDisconnect), CanDisconnect: canDisconnect, Detail: UnreadableDetail(open));
            case McpClientState.ConfiguredDifferentCommand:
                return new ConnectRow(ConnectRowAction.Update, targets,
                    snapshot.Statuses.All(status => status.State == McpClientState.ConfiguredDifferentCommand)
                        ? [new("Connected to a different version.", ConnectRowTone.Warning)]
                        : OpenLines(app, open, true),
                    ConnectChange.Update, CanDisconnect: true, Detail: UnreadableDetail(open));
            case McpClientState.Unreadable:
                // A share may only be offline, so a network folder is checked again before anything is written.
                return new ConnectRow(snapshot.IsNetwork ? ConnectRowAction.Check : ConnectRowAction.TryAgain, targets,
                    [new(Reason(app, open[0].Target, ConnectFailure.SettingsUnreadable), ConnectRowTone.Error)],
                    CanDisconnect: canDisconnect, Detail: UnreadableDetail(open));
            case McpClientState.Configured:
                return new ConnectRow(ConnectRowAction.None, [], [new("Connected", ConnectRowTone.Success)], CanDisconnect: true);
            default:
                return new ConnectRow(ConnectRowAction.Connect, targets, []);
        }
    }

    /// <summary>The row for a network folder the user asked to check.</summary>
    public static ConnectRow AfterCheck(ConnectAppSnapshot snapshot) => snapshot.Statuses.Count == 0
        ? new ConnectRow(ConnectRowAction.Check, [], [new($"{snapshot.App.Name} was not found in the network folder.", ConnectRowTone.Neutral)])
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
            if (!results.Any(result => result.Changed) || snapshot.Statuses.Any(status => status.State != expected))
                return current with { Lines = [.. current.Lines, .. notes] };
            return connect
                ? new ConnectRow(ConnectRowAction.None, [], [new($"Connected. Restart {app.RestartName} to finish.", ConnectRowTone.Success), .. notes],
                    CanDisconnect: true, AskQuestion: true)
                : current with { Lines = [new($"Disconnected. Restart {app.RestartName} to finish.", ConnectRowTone.Neutral)] };
        }

        var failedParts = failed.Select(result => result.Part).ToList();
        var done = snapshot.Statuses.Where(status => status.State == expected && !failedParts.Contains(status.Target))
            .Select(status => status.Target).ToList();
        var verb = connect ? "connect" : "disconnect";
        List<ConnectRowLine> lines =
        [
            .. done.Select(part => new ConnectRowLine($"{app.PartName(part)} {verb}ed.", ConnectRowTone.Success)),
            .. failed.Select(result => new ConnectRowLine(
                IsWholeSentence(result) ? Reason(app, result.Part, result.Failure!.Value)
                : done.Count == 0 ? $"Could not {verb}. {Reason(app, result.Part, result.Failure!.Value)}"
                : $"{app.PartName(result.Part)} did not {verb}.", ConnectRowTone.Error)).Distinct()
        ];
        return new ConnectRow(ConnectRowAction.TryAgain, failedParts, [.. lines, .. notes], change,
            CanDisconnect: snapshot.Statuses.Any(HasEntry),
            Detail: Technical(failed.Select(result => (result.Part, result.Detail))));

        McpClientStatus? Status(McpClientTarget part) => snapshot.Statuses.FirstOrDefault(status => status.Target == part);
    }

    private static IReadOnlyList<ConnectRowLine> OpenLines(ConnectApp app, IReadOnlyList<McpClientStatus> open, bool nameMissing) =>
        open.Where(status => nameMissing || status.State != McpClientState.NotConfigured).Select(status => status.State switch
        {
            McpClientState.ConfiguredDifferentCommand => new ConnectRowLine($"{app.PartName(status.Target)} is connected to a different version.", ConnectRowTone.Warning),
            McpClientState.Unreadable => new ConnectRowLine(Reason(app, status.Target, ConnectFailure.SettingsUnreadable), ConnectRowTone.Error),
            _ => new ConnectRowLine($"{app.PartName(status.Target)} is not connected yet.", ConnectRowTone.Neutral)
        }).ToList();

    private static string? UnreadableDetail(IReadOnlyList<McpClientStatus> open)
    {
        var unreadable = open.Where(status => status.State == McpClientState.Unreadable).ToList();
        return unreadable.Count == 0 ? null : Technical(unreadable.Select(status => (status.Target, status.Detail)));
    }

    private static bool IsWholeSentence(ConnectPartResult result) =>
        result.Failure is ConnectFailure.OwnSettings or ConnectFailure.NotConfirmed;

    private static string Found(McpClientStatus? status) => status?.State switch
    {
        McpClientState.Configured => "After the change the entry is still there.",
        McpClientState.ConfiguredDifferentCommand => "After the change the entry starts another command.",
        McpClientState.NotConfigured => "After the change there is no entry.",
        McpClientState.Unreadable => $"After the change the settings cannot be read. {status.Detail}",
        _ => "After the change the app was not found."
    };

    private static bool HasEntry(McpClientStatus status) =>
        status.State is McpClientState.Configured or McpClientState.ConfiguredDifferentCommand;

    private static string Reason(ConnectApp app, McpClientTarget part, ConnectFailure failure)
    {
        var name = part.Id == McpClientLocator.ClaudeCodeId ? part.DisplayName : app.Name;
        return failure switch
        {
            ConnectFailure.SettingsUnreadable => $"The {name} settings file cannot be read.",
            ConnectFailure.SettingsNotChanged => $"The {name} settings file was not changed.",
            ConnectFailure.OwnSettings => $"{name} has its own settings for Model MCP. They were not changed.",
            ConnectFailure.NotConfirmed => $"The change in the {name} settings could not be confirmed.",
            _ => $"{name} did not accept the change."
        };
    }

    private static string Technical(IEnumerable<(McpClientTarget Part, string? Detail)> failures) =>
        string.Join("\n\n", failures.Select(failure => $"{failure.Part.ConfigPath}\n{failure.Detail}"));
}
