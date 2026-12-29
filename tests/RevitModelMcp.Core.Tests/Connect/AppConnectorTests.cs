using System.Text.Json.Nodes;
using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class AppConnectorTests
{
    private const string Claude = "claude.exe";
    private const string EmptySettings = "{\"mcpServers\":{},\"theme\":\"dark\"}";
    private static readonly McpServerSpec Server = McpServerSpec.ForExecutable(@"C:\Program Files\Model MCP\server\revit-model-mcp.exe");

    [Test]
    [Arguments(new[] { McpClientState.Configured, McpClientState.NotConfigured }, McpClientState.NotConfigured)]
    [Arguments(new[] { McpClientState.ConfiguredDifferentCommand, McpClientState.NotConfigured }, McpClientState.ConfiguredDifferentCommand)]
    [Arguments(new[] { McpClientState.Configured, McpClientState.ConfiguredDifferentCommand }, McpClientState.ConfiguredDifferentCommand)]
    [Arguments(new[] { McpClientState.Configured, McpClientState.Unreadable }, McpClientState.Unreadable)]
    [Arguments(new[] { McpClientState.Configured, McpClientState.NotInstalled }, McpClientState.Configured)]
    [Arguments(new[] { McpClientState.NotInstalled }, McpClientState.NotInstalled)]
    [Arguments(new McpClientState[0], McpClientState.NotInstalled)]
    public async Task AppIsConnectedOnlyWhenEveryInstalledPartIs(McpClientState[] parts, McpClientState expected) =>
        await Assert.That(ConnectApp.Combine(parts)).IsEqualTo(expected);

    [Test]
    public async Task EveryAppHasAnOfficialHttpsDownloadPage()
    {
        string[] hosts = ["claude.com", "chatgpt.com", "code.visualstudio.com", "grok.com", "opencode.ai"];
        var apps = ConnectApp.Group([], null);
        await Assert.That(apps.Select(app => new Uri(app.DownloadUrl).Host)).IsEquivalentTo(hosts);
        await Assert.That(apps.All(app => app.DownloadUrl.StartsWith("https://", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task ClaudeIsOneAppDescribedByThePartsThatExist()
    {
        using var temp = new TempDirectory();
        await Assert.That(new AppConnector(Server).Inspect(App(temp)).IsListed).IsFalse();
        Directory.CreateDirectory(temp.Combine("Claude"));
        await Assert.That(new AppConnector(Server).Inspect(App(temp)).App.Description).IsEqualTo("Claude app (Chat and Code)");
        var both = new AppConnector(Server, Claude).Inspect(App(temp, true));
        await Assert.That(both.IsListed).IsTrue();
        await Assert.That(both.App.Description).IsEqualTo("Claude app (Chat and Code) and Claude Code in the terminal");
        Directory.Delete(temp.Combine("Claude"));
        await Assert.That(new AppConnector(Server, Claude).Inspect(App(temp, true)).App.Description).IsEqualTo("Claude Code in the terminal");
    }

    [Test]
    public async Task ClaudeCodeSettingsFollowTheConfigFolder()
    {
        using var temp = new TempDirectory();
        var executable = temp.Combine("bin", Claude);
        await Assert.That(McpClientLocator.ClaudeCode(executable, temp.Path, null).ConfigPath).IsEqualTo(temp.Combine(".claude.json"));
        await Assert.That(McpClientLocator.ClaudeCode(executable, temp.Path, temp.Combine("moved")).ConfigPath).IsEqualTo(temp.Combine("moved", ".claude.json"));
    }

    [Test]
    public async Task ConnectWritesEveryPartAndASecondConnectChangesNothing()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, EmptySettings);
        var connector = Connector(cli);
        var before = connector.Inspect(App(temp, true));
        await Assert.That(ConnectRow.For(before).Action).IsEqualTo(ConnectRowAction.Connect);

        var results = connector.Apply(ConnectChange.Connect, ConnectRow.For(before).Targets);
        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results.All(result => result is { Changed: true, Failure: null })).IsTrue();
        await Assert.That(cli.Commands).IsEquivalentTo([Server.ClaudeCodeArguments]);

        var after = connector.Inspect(before.App);
        var row = ConnectRow.After(after, ConnectChange.Connect, results);
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.None);
        await Assert.That(row.AskQuestion).IsTrue();
        await Assert.That(row.Lines.Single()).IsEqualTo(new ConnectRowLine("Connected. Restart Claude to finish.", ConnectRowTone.Success));
        await Assert.That(ConnectRow.For(after).Lines.Single().Text).IsEqualTo("Connected");

        await Assert.That(connector.Apply(ConnectChange.Connect, after.App.Parts).Any(result => result.Changed)).IsFalse();
        await Assert.That(cli.Commands.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FailedPartIsNamedAndTryAgainRunsOnlyThatPart()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, EmptySettings);
        cli.Fail = command => command.StartsWith("mcp add", StringComparison.Ordinal) ? "Claude Code returned exit code 1." : null;
        var connector = Connector(cli);
        var app = App(temp, true);
        var results = connector.Apply(ConnectChange.Connect, app.Parts.Where(part => part.Id != "claude-desktop-store"));
        var row = ConnectRow.After(connector.Inspect(app), ConnectChange.Connect, results);
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.TryAgain);
        await Assert.That(row.Lines.Select(line => line.Text)).IsEquivalentTo(["Claude app connected.", "Claude Code in the terminal did not connect."]);
        await Assert.That(row.Targets.Select(part => part.Id)).IsEquivalentTo(["claude-code"]);
        await Assert.That(row.Detail!).Contains("exit code 1");
        await Assert.That(row.CanDisconnect).IsTrue();

        // The second failure still says that the other part is connected.
        results = connector.Apply(row.Change, row.Targets);
        row = ConnectRow.After(connector.Inspect(app), row.Change, results);
        await Assert.That(row.Lines[0].Text).IsEqualTo("Claude app connected.");

        cli.Fail = null;
        results = connector.Apply(row.Change, row.Targets);
        await Assert.That(ConnectRow.After(connector.Inspect(app), row.Change, results).Lines.Single().Text).IsEqualTo("Connected. Restart Claude to finish.");
    }

    [Test]
    public async Task UpdateReplacesAPlainClaudeCodeEntry()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, OldEntry());
        var connector = Connector(cli);
        var snapshot = connector.Inspect(CodeOnly(temp));
        var row = ConnectRow.For(snapshot);
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.Update);
        await Assert.That(row.Lines.Single().Text).IsEqualTo("Uses other Model MCP settings.");
        await Assert.That(row.ConnectsMissing).IsFalse();
        var results = connector.Apply(row.Change, row.Targets);
        await Assert.That(cli.Commands).IsEquivalentTo(["mcp remove revit-model-mcp --scope user", Server.ClaudeCodeArguments]);
        await Assert.That(ConnectRow.After(connector.Inspect(snapshot.App), row.Change, results).Lines.Single().Text)
            .IsEqualTo("Connected. Restart Claude to finish.");
    }

    [Test]
    [Arguments("env", "{\"API_TOKEN\":\"secret\"}")]
    [Arguments("headers", "{\"Authorization\":\"secret\"}")]
    [Arguments("timeout", "5")]
    public async Task ClaudeCodeEntryWithOwnSettingsIsNeverTouched(string key, string value)
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, OldEntry(key, value));
        var before = File.ReadAllText(temp.Combine(".claude.json"));
        var connector = Connector(cli);
        var app = CodeOnly(temp);
        var results = connector.Apply(ConnectChange.Update, app.Parts);
        await Assert.That(results.Single().Failure).IsEqualTo(ConnectFailure.OwnSettings);
        await Assert.That(cli.Commands).IsEmpty();
        await Assert.That(File.ReadAllText(temp.Combine(".claude.json"))).IsEqualTo(before);
        var row = ConnectRow.After(connector.Inspect(app), ConnectChange.Update, results);
        await Assert.That(row.Lines.Single().Text).IsEqualTo("Claude Code has its own settings for Model MCP. They were not changed.");
        await Assert.That(row.Detail!).Contains("Advanced > Copy the Claude Code command");
        await Assert.That(row.Detail!.Contains("secret")).IsFalse();
    }

    [Test]
    public async Task FailedUpdatePutsThePlainClaudeCodeEntryBack()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, OldEntry());
        var old = cli.Entry!.ToJsonString();
        cli.Fail = command => command.StartsWith("mcp add ", StringComparison.Ordinal) ? "rejected" : null;
        var result = Connector(cli).Apply(ConnectChange.Update, CodeOnly(temp).Parts).Single();
        await Assert.That(result.Failure).IsEqualTo(ConnectFailure.CommandFailed);
        await Assert.That(result.Detail!).Contains("The previous entry was put back.");
        await Assert.That(cli.Entry!.ToJsonString()).IsEqualTo(old);
    }

    [Test]
    public async Task RemovalThatTimesOutAfterWritingPutsTheEntryBack()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, OldEntry());
        var old = cli.Entry!.ToJsonString();
        cli.FailAfterWriting = command => command.StartsWith("mcp remove", StringComparison.Ordinal) ? "timed out" : null;
        var result = Connector(cli).Apply(ConnectChange.Update, CodeOnly(temp).Parts).Single();
        await Assert.That(result.Failure).IsEqualTo(ConnectFailure.CommandFailed);
        await Assert.That(cli.Entry!.ToJsonString()).IsEqualTo(old);
    }

    [Test]
    public async Task LostClaudeCodeEntryLeavesTheFullPreviousCommandInTheDetails()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, OldEntry());
        cli.Fail = command => command.StartsWith("mcp add", StringComparison.Ordinal) ? "rejected" : null;
        var result = Connector(cli).Apply(ConnectChange.Update, CodeOnly(temp).Parts).Single();
        await Assert.That(result.Detail!).Contains("could not be put back");
        await Assert.That(result.Detail!).Contains("\"D:\\old dir\\server.exe\" \"--mode\" \"full view\"");
    }

    [Test]
    public async Task CustomEntryIsUpdatedAndNeverReplacedByConnect()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, EmptySettings);
        var desktop = temp.Combine("Claude", "claude_desktop_config.json");
        File.WriteAllText(desktop, OldEntry());
        var connector = Connector(cli);
        var snapshot = connector.Inspect(App(temp, true));
        var row = ConnectRow.For(snapshot);
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.Update);
        await Assert.That(row.Change).IsEqualTo(ConnectChange.Update);
        await Assert.That(row.Targets.Select(part => part.Id)).IsEquivalentTo(["claude-desktop", "claude-code"]);
        await Assert.That(row.Lines.Select(line => line.Text)).IsEquivalentTo(
            ["Claude app uses other Model MCP settings.", "Claude Code in the terminal is not connected yet. The button connects it too."]);
        await Assert.That(row.ConnectsMissing).IsTrue();

        // The entry can become a custom one after the window has read it.
        var results = connector.Apply(ConnectChange.Connect, snapshot.App.Parts);
        await Assert.That(File.ReadAllText(desktop)).IsEqualTo(OldEntry());
        row = ConnectRow.After(connector.Inspect(snapshot.App), ConnectChange.Connect, results);
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.Update);
        await Assert.That(row.Lines.Single().Text).IsEqualTo("Claude app uses other Model MCP settings.");
        await Assert.That(row.ConnectsMissing).IsFalse();

        results = connector.Apply(row.Change, row.Targets);
        await Assert.That(ConnectRow.After(connector.Inspect(snapshot.App), row.Change, results).Lines.Single().Text)
            .IsEqualTo("Connected. Restart Claude to finish.");
    }

    [Test]
    [Arguments(ConnectChange.Connect, EmptySettings)]
    [Arguments(ConnectChange.Disconnect, null)]
    public async Task ChangeThatTheSettingsDoNotShowIsNotClaimed(ConnectChange change, string? settings)
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, settings ?? OldEntry());
        var app = CodeOnly(temp);
        var connector = new AppConnector(Server, Claude, runCommand: (_, _, _) => null);
        var row = ConnectRow.After(connector.Inspect(app), change, connector.Apply(change, app.Parts));
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.TryAgain);
        await Assert.That(row.Change).IsEqualTo(change);
        await Assert.That(row.AskQuestion).IsFalse();
        await Assert.That(row.CanDisconnect).IsEqualTo(cli.Entry is not null);
        await Assert.That(row.Lines.Single()).IsEqualTo(new ConnectRowLine("The change in the Claude Code settings could not be confirmed.", ConnectRowTone.Error));
    }

    [Test]
    public async Task ConnectionTestDoesNotReadClaudeCodeSettingsInANetworkFolder()
    {
        using var temp = new TempDirectory();
        // The file is local and broken, so reading it would give another result.
        var part = McpClientLocator.ClaudeCode(temp.Combine(Claude), temp.Path, null);
        File.WriteAllText(part.ConfigPath, "{ broken");
        var result = ConnectionCheck.Clients([part], Server, @"\\server\share\claude").Single();
        await Assert.That(result.Level).IsEqualTo(ConnectionCheckLevel.Warning);
        await Assert.That(result.Advice).Contains("not read");
        await Assert.That(ConnectionCheck.Clients([part], Server).Single().Level).IsEqualTo(ConnectionCheckLevel.Problem);
    }

    [Test]
    public async Task DisconnectRemovesEveryPart()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, EmptySettings);
        var connector = Connector(cli);
        connector.Apply(ConnectChange.Connect, connector.Inspect(App(temp, true)).App.Parts);
        var snapshot = connector.Inspect(App(temp, true));
        var results = connector.Apply(ConnectChange.Disconnect, snapshot.App.Parts);
        await Assert.That(cli.Commands[^1]).IsEqualTo("mcp remove revit-model-mcp --scope user");
        snapshot = connector.Inspect(snapshot.App);
        await Assert.That(snapshot.Statuses.All(status => status.State == McpClientState.NotConfigured)).IsTrue();
        var row = ConnectRow.After(snapshot, ConnectChange.Disconnect, results);
        await Assert.That(row.Lines.Single().Text).IsEqualTo("Disconnected. Restart Claude to finish.");
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.Connect);
        await Assert.That(row.CanDisconnect).IsFalse();
    }

    [Test]
    public async Task FailedDisconnectIsTriedAgainAsDisconnect()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, EmptySettings);
        var connector = Connector(cli);
        var app = CodeOnly(temp);
        connector.Apply(ConnectChange.Connect, app.Parts);
        cli.Fail = _ => "broken";
        var row = ConnectRow.After(connector.Inspect(app), ConnectChange.Disconnect, connector.Apply(ConnectChange.Disconnect, app.Parts));
        await Assert.That(row.Lines.Single().Text).IsEqualTo("Could not disconnect. Claude Code did not accept the change.");
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.TryAgain);
        await Assert.That(row.Change).IsEqualTo(ConnectChange.Disconnect);
    }

    [Test]
    [Arguments("env", "{\"REVIT_MCP_HOST\":\"ssh:other-host\"}")]
    [Arguments("url", "\"https://example.com/mcp\"")]
    [Arguments("type", "\"http\"")]
    public async Task RemoteClaudeCodeEntryHasNoButtonAndStays(string key, string value)
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, OldEntry(key, value));
        File.WriteAllText(temp.Combine("Claude", "claude_desktop_config.json"), OldEntry());
        var connector = Connector(cli);
        var row = ConnectRow.For(connector.Inspect(CodeOnly(temp)));
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.None);
        await Assert.That(row.CanDisconnect).IsTrue();
        await Assert.That(row.Lines.Single().Text).IsEqualTo("Set to use a remote server.");

        // An update of the other part leaves it alone, and the row still says so.
        var app = App(temp, true);
        row = ConnectRow.For(connector.Inspect(app));
        await Assert.That(row.Targets.Select(part => part.Id)).IsEquivalentTo(["claude-desktop"]);
        await Assert.That(row.ConnectsMissing).IsFalse();
        await Assert.That(row.Lines.Select(line => line.Text)).Contains("Claude Code in the terminal is set to use a remote server.");
        var results = connector.Apply(ConnectChange.Update, app.Parts);
        await Assert.That(cli.Commands).IsEmpty();
        await Assert.That(File.ReadAllText(temp.Combine(".claude.json"))).IsEqualTo(OldEntry(key, value));
        row = ConnectRow.After(connector.Inspect(app), ConnectChange.Update, results);
        await Assert.That(string.Join("|", row.Lines.Select(line => line.Text))).IsEqualTo(
            "Claude Code in the terminal is set to use a remote server.|Claude app connected. Restart Claude to finish.");
    }

    [Test]
    public async Task UpdateSaysThatItAlsoConnectsAPartWithSettingsItCannotRead()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, "{ broken");
        File.WriteAllText(temp.Combine("Claude", "claude_desktop_config.json"), OldEntry());
        var row = ConnectRow.For(Connector(cli).Inspect(App(temp, true)));
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.Update);
        await Assert.That(row.ConnectsMissing).IsTrue();
        await Assert.That(row.Lines.Select(line => line.Text)).IsEquivalentTo(["Claude app uses other Model MCP settings.",
            "The settings of Claude Code in the terminal cannot be read. The button tries to connect it too."]);
    }

    [Test]
    public async Task UnreadableSettingsAreNeverConnectedAndNeverWritten()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine("Claude"));
        var path = temp.Combine("Claude", "claude_desktop_config.json");
        File.WriteAllText(path, "{ broken");
        var connector = new AppConnector(Server);
        var snapshot = connector.Inspect(App(temp));
        var row = ConnectRow.For(snapshot);
        await Assert.That(row.Action).IsEqualTo(ConnectRowAction.TryAgain);
        await Assert.That(row.Lines.Single()).IsEqualTo(new ConnectRowLine("The Claude settings file cannot be read.", ConnectRowTone.Error));
        var results = connector.Apply(row.Change, row.Targets);
        row = ConnectRow.After(connector.Inspect(snapshot.App), row.Change, results);
        await Assert.That(row.Lines.Single().Text).IsEqualTo("Could not connect. The Claude settings file cannot be read.");
        await Assert.That(row.Detail!).Contains(path);
        await Assert.That(File.ReadAllText(path)).IsEqualTo("{ broken");
        await Assert.That(Directory.GetFiles(temp.Combine("Claude")).Length).IsEqualTo(1);
    }

    [Test]
    public async Task ClaudeCodeSettingsInANetworkFolderAreNotRead()
    {
        using var temp = new TempDirectory();
        const string share = @"\\server\share\claude";
        var part = McpClientLocator.ClaudeCode(temp.Combine(Claude), temp.Path, share);
        var snapshot = new AppConnector(Server, Claude, claudeConfigFolder: share).Inspect(ConnectApp.Group([], part)[0]);
        await Assert.That(snapshot.Statuses.Single().State).IsEqualTo(McpClientState.Unreadable);
        await Assert.That(snapshot.Statuses.Single().Detail!).Contains("network folder");
    }

    [Test]
    public async Task NetworkCodexIsContactedOnlyAfterTheUserAsks()
    {
        const string share = @"\\server\share\codex";
        var codex = ConnectApp.Group([new McpClientTarget("codex", "Codex", share, share + @"\config.toml", McpConfigFormat.Toml)], null)
            .Single(app => app.Id == "codex");
        var connector = new AppConnector(Server, codexHome: share);
        var snapshot = connector.Inspect(codex);
        await Assert.That(snapshot.IsListed).IsTrue();
        await Assert.That(snapshot.Statuses).IsEmpty();
        await Assert.That(ConnectRow.For(snapshot).Action).IsEqualTo(ConnectRowAction.Check);
        await Assert.That(ConnectRow.AfterCheck(snapshot).Lines.Single().Text).IsEqualTo("Codex was not found in the network folder.");
    }

    [Test]
    public async Task NewestBackupIsFoundAndOtherFilesAreIgnored()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine("Claude"));
        var path = temp.Combine("Claude", "claude_desktop_config.json");
        File.WriteAllText(path, "{}");
        await Assert.That(new AppConnector(Server).Inspect(App(temp)).Backup).IsNull();
        foreach (var suffix in new[] { "20261010-203015", "20261010-203015-2", "20261010-203015-10", "20261009-235959", "mine" })
            File.WriteAllText($"{path}.{suffix}.bak", "{}");
        await Assert.That(new AppConnector(Server).Inspect(App(temp)).Backup!.Path).IsEqualTo(path + ".20261010-203015-10.bak");
    }

    [Test]
    public async Task SkillGoesToConnectedAppsThatReadSkills()
    {
        using var temp = new TempDirectory();
        var cli = Setup(temp, EmptySettings);
        var results = Connector(cli).Apply(ConnectChange.Connect, App(temp, true).Parts.Where(part => part.Id != "claude-desktop-store"),
            new AgentSkillInstaller(temp.Path));
        await Assert.That(results.Single(result => result.Part.Id == "claude-desktop").Skill).IsNull();
        await Assert.That(results.Single(result => result.Part.Id == "claude-code").Skill!.Status).IsEqualTo(AgentSkillStatus.Installed);
    }

    [Test]
    [Arguments("codex", "Connected. Restart the ChatGPT app or the Codex terminal to finish.")]
    [Arguments("cursor", "Connected. Restart Cursor (Grok Build) to finish.")]
    [Arguments("vscode", "Connected. Restart Visual Studio Code to finish.")]
    public async Task SuccessNamesTheAppToRestart(string id, string expected)
    {
        using var temp = new TempDirectory();
        var app = ConnectApp.Group(McpClientLocator.Discover(temp.Path, temp.Path, temp.Path), null).Single(candidate => candidate.Id == id);
        Directory.CreateDirectory(app.Parts[0].InstallProbe);
        var connector = new AppConnector(Server);
        var results = connector.Apply(ConnectChange.Connect, app.Parts);
        await Assert.That(ConnectRow.After(connector.Inspect(app), ConnectChange.Connect, results).Lines.Single().Text).IsEqualTo(expected);
    }

    private static string OldEntry(string? key = null, string? value = null)
    {
        var entry = new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = @"D:\old dir\server.exe",
            ["args"] = new JsonArray("--mode", "full view"),
            ["env"] = new JsonObject()
        };
        if (key is not null) entry[key] = JsonNode.Parse(value!);
        return new JsonObject { ["mcpServers"] = new JsonObject { ["revit-model-mcp"] = entry } }
            .ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static ConnectApp App(TempDirectory temp, bool claudeCode = false) => ConnectApp.Group(
        McpClientLocator.Discover(temp.Path, temp.Combine("local"), temp.Path),
        claudeCode ? McpClientLocator.ClaudeCode(temp.Combine(Claude), temp.Path, null) : null)[0];

    private static ConnectApp CodeOnly(TempDirectory temp) => ConnectApp.Group([], McpClientLocator.ClaudeCode(temp.Combine(Claude), temp.Path, null))[0];

    private static ClaudeCli Setup(TempDirectory temp, string settings)
    {
        Directory.CreateDirectory(temp.Combine("Claude"));
        File.WriteAllText(temp.Combine(".claude.json"), settings);
        return new ClaudeCli(temp.Combine(".claude.json"));
    }

    private static AppConnector Connector(ClaudeCli cli) => new(Server, Claude, runCommand: cli.Run);

    /// <summary>Behaves like the real command: add refuses an existing entry and remove refuses a missing one.</summary>
    private sealed class ClaudeCli(string path)
    {
        public List<string> Commands { get; } = [];
        public Func<string, string?>? Fail { get; set; }
        public Func<string, string?>? FailAfterWriting { get; set; }
        public JsonNode? Entry => JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!["revit-model-mcp"];

        public string? Run(string executable, string arguments, int timeout)
        {
            Commands.Add(arguments);
            if (Fail?.Invoke(arguments) is { } error) return error;
            var root = JsonNode.Parse(File.ReadAllText(path))!;
            var servers = root["mcpServers"]!.AsObject();
            const string json = "mcp add-json --scope user revit-model-mcp ";
            if (arguments.StartsWith("mcp remove", StringComparison.Ordinal))
            {
                if (!servers.Remove("revit-model-mcp")) return "exit code 1";
            }
            else if (servers.ContainsKey("revit-model-mcp")) return "exit code 1";
            else if (arguments.StartsWith(json, StringComparison.Ordinal)) servers["revit-model-mcp"] = JsonNode.Parse(Unquote(arguments.Substring(json.Length)));
            else
            {
                servers["revit-model-mcp"] = new JsonObject
                {
                    ["type"] = "stdio",
                    ["command"] = Server.Command,
                    ["args"] = new JsonArray(),
                    ["env"] = new JsonObject(McpServerSpec.Env.Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value)))
                };
            }
            File.WriteAllText(path, root.ToJsonString());
            return FailAfterWriting?.Invoke(arguments);
        }

        // The Windows rules: 2n backslashes and a quote are n backslashes, 2n+1 are n backslashes and a literal quote.
        private static string Unquote(string argument)
        {
            var text = new System.Text.StringBuilder();
            var backslashes = 0;
            foreach (var character in argument)
            {
                if (character == '\\') { backslashes++; continue; }
                if (character == '"')
                {
                    text.Append('\\', backslashes / 2);
                    if (backslashes % 2 == 1) text.Append('"');
                }
                else text.Append('\\', backslashes).Append(character);
                backslashes = 0;
            }
            return text.ToString();
        }
    }
}
