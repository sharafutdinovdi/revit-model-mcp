using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class ConnectionCheckTests
{
    private const string Initialize = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"serverInfo\":{\"version\":\"2.0.0\"}}}";
    private const string Tools = "{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"tools\":[{\"name\":\"revit_ping\"}]}}";

    [Test]
    public async Task FileInspectionNeverWritesAndSkipsUndetectedApps()
    {
        using var temporary = new TempDirectory();
        var target = ConnectTestSupport.Desktop with { InstallProbe = temporary.Path, ConfigPath = temporary.Combine("config.json") };
        var text = JsonConfigEditor.Add(target, string.Empty)!;
        File.WriteAllText(target.ConfigPath, text);
        var checks = ConnectionCheck.Clients([target, target with { InstallProbe = temporary.Combine("absent") }], McpServerSpec.Uvx);
        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(checks[0].Level).IsEqualTo(ConnectionCheckLevel.Ok);
        await Assert.That(File.ReadAllText(target.ConfigPath)).IsEqualTo(text);
        await Assert.That(Directory.GetFiles(temporary.Path).Length).IsEqualTo(1);
        File.Delete(target.ConfigPath);
        await Assert.That(ConnectionCheck.Clients([target], McpServerSpec.Uvx)[0].Level).IsEqualTo(ConnectionCheckLevel.NotConnected);
        await Assert.That(File.Exists(target.ConfigPath)).IsFalse();
    }

    [Test]
    public async Task CancelledProbeDoesNotLaunchTheExecutable()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var result = await ConnectionServerProbe.CheckAsync(McpServerSpec.ForExecutable(Environment.ProcessPath!), "2.0.0", cancellation.Token);
        await Assert.That(result.Level).IsEqualTo(ConnectionCheckLevel.Problem);
        await Assert.That(result.Advice).Contains("cancelled");
    }

    [Test]
    public async Task LocalChannelUsesLiveState()
    {
        await Assert.That(ConnectionCheck.LocalChannel(true).Level).IsEqualTo(ConnectionCheckLevel.Ok);
        await Assert.That(ConnectionCheck.LocalChannel(false).Level).IsEqualTo(ConnectionCheckLevel.Problem);
    }

    [Test]
    public async Task ServerDistinguishesMissingExecutableAndOfflineUvx()
    {
        await Assert.That(ConnectionCheck.Server(null, false).Level).IsEqualTo(ConnectionCheckLevel.Problem);
        await Assert.That(ConnectionCheck.Server(McpServerSpec.ForExecutable("missing.exe"), false).Level).IsEqualTo(ConnectionCheckLevel.Problem);
        await Assert.That(ConnectionCheck.Server(McpServerSpec.ForExecutable("server.exe"), true).Level).IsEqualTo(ConnectionCheckLevel.Ok);
        await Assert.That(ConnectionCheck.Server(McpServerSpec.Uvx, true).Level).IsEqualTo(ConnectionCheckLevel.Warning);
        await Assert.That(ConnectionCheck.Server(McpServerSpec.Uvx, true).Advice).Contains("cannot be checked offline");
    }

    [Test]
    public async Task MissingServerWarnsOnlyAppsThatHaveTheEntry()
    {
        foreach (var target in new[] { ConnectTestSupport.Desktop, ConnectTestSupport.Codex })
        {
            var text = target.Format == McpConfigFormat.Toml ? TomlConfigEditor.Add(string.Empty)! : JsonConfigEditor.Add(target, string.Empty)!;
            await Assert.That(ConnectionCheck.Client(target, text, null).Level).IsEqualTo(ConnectionCheckLevel.Warning);
            await Assert.That(ConnectionCheck.Client(target, "broken", null).Level).IsEqualTo(ConnectionCheckLevel.Problem);
        }
        using var temporary = new TempDirectory();
        var app = ConnectTestSupport.Desktop with { InstallProbe = temporary.Path, ConfigPath = temporary.Combine("config.json") };
        await Assert.That(ConnectionCheck.Clients([app], null)[0].Level).IsEqualTo(ConnectionCheckLevel.NotConnected);
        File.WriteAllText(app.ConfigPath, "{\"mcpServers\":{\"other\":{\"command\":\"npx\"}}}");
        await Assert.That(ConnectionCheck.Clients([app], null)[0].Level).IsEqualTo(ConnectionCheckLevel.NotConnected);
    }

    [Test]
    public async Task ExactWrittenConfigurationsPassWithoutChanges()
    {
        foreach (var target in new[] { ConnectTestSupport.Desktop, ConnectTestSupport.VsCode, ConnectTestSupport.Codex })
        {
            var spec = McpServerSpec.ForExecutable(@"C:\Model MCP\server.exe");
            var text = target.Format == McpConfigFormat.Toml
                ? TomlConfigEditor.Add(string.Empty, spec)!
                : JsonConfigEditor.Add(target, string.Empty, spec)!;
            await Assert.That(ConnectionCheck.Client(target, text, spec).Level).IsEqualTo(ConnectionCheckLevel.Ok);
            await Assert.That(ConnectionCheck.Client(target, text.Replace("local", "remote"), spec).Level).IsEqualTo(ConnectionCheckLevel.Warning);
            // The row of the app shows no update button for the same command, so the advice must not name it.
            var settings = ConnectionCheck.Client(target, text.Replace("REDACT_PATHS", "OTHER_SETTING"), spec);
            await Assert.That(settings.Level).IsEqualTo(ConnectionCheckLevel.Warning);
            await Assert.That(settings.Advice).Contains("Open settings file");
            await Assert.That(settings.Advice.Contains("Update connection")).IsFalse();
            var command = ConnectionCheck.Client(target, text, McpServerSpec.Uvx);
            await Assert.That(command.Level).IsEqualTo(ConnectionCheckLevel.Warning);
            await Assert.That(command.Advice).Contains("Update connection");
        }
    }

    [Test]
    public async Task MissingInvalidAndForeignConfigurationsHaveAdvice()
    {
        foreach (var target in new[] { ConnectTestSupport.Desktop, ConnectTestSupport.Codex })
        {
            var missing = ConnectionCheck.Client(target, string.Empty, McpServerSpec.Uvx);
            await Assert.That(missing.Level).IsEqualTo(ConnectionCheckLevel.NotConnected);
            await Assert.That(missing.Advice).Contains("Choose Connect");
            await Assert.That(ConnectionCheck.Client(target, "broken", McpServerSpec.Uvx).Level).IsEqualTo(ConnectionCheckLevel.Problem);
        }
        const string foreign = "{\"mcpServers\":{\"revit-model-mcp\":{\"url\":\"https://example.com\"}}}";
        await Assert.That(ConnectionCheck.Client(ConnectTestSupport.Desktop, foreign, McpServerSpec.Uvx).Level).IsEqualTo(ConnectionCheckLevel.Warning);
    }

    [Test]
    [Arguments(ConnectionCheckLevel.Ok, "ok: App: Advice.")]
    [Arguments(ConnectionCheckLevel.NotConnected, "not connected: App: Advice.")]
    [Arguments(ConnectionCheckLevel.Warning, "warning: App: Advice.")]
    [Arguments(ConnectionCheckLevel.Problem, "problem: App: Advice.")]
    public async Task EveryResultLineStartsWithItsStatusWord(ConnectionCheckLevel level, string expected) =>
        await Assert.That(new ConnectionCheckResult("App", level, "Advice.").ToString()).IsEqualTo(expected);

    [Test]
    public async Task JsonRejectsMissingEnvironmentExtraOverridesAndDisabledEntries()
    {
        var target = ConnectTestSupport.Desktop;
        var text = JsonConfigEditor.Add(target, string.Empty)!;
        await Assert.That(ConnectionCheck.Client(target, text.Replace("\"local\"", "\"local\",\"REVIT_MCP_TRANSPORT\":\"http\""), McpServerSpec.Uvx).Level).IsEqualTo(ConnectionCheckLevel.Warning);
        await Assert.That(ConnectionCheck.Client(target, text.Replace("\"command\"", "\"disabled\":true,\"command\""), McpServerSpec.Uvx).Level).IsEqualTo(ConnectionCheckLevel.Warning);
        await Assert.That(ConnectionCheck.Client(target, "{\"mcpServers\":{\"revit-model-mcp\":{\"command\":\"uvx\",\"args\":[\"revit-model-mcp\"]}}}", McpServerSpec.Uvx).Level).IsEqualTo(ConnectionCheckLevel.Warning);
    }

    [Test]
    public async Task TomlRejectsExtraEnvironmentAndDisabledEntry()
    {
        var target = ConnectTestSupport.Codex;
        var text = TomlConfigEditor.Add(string.Empty)!;
        await Assert.That(ConnectionCheck.Client(target, text + "REVIT_MCP_TRANSPORT = 'http'\n", McpServerSpec.Uvx).Level).IsEqualTo(ConnectionCheckLevel.Warning);
        await Assert.That(ConnectionCheck.Client(target, text.Replace("command =", "enabled = false\ncommand ="), McpServerSpec.Uvx).Level).IsEqualTo(ConnectionCheckLevel.Warning);
    }

    [Test]
    [Arguments("REVIT_MCP_NO_UPDATE_CHECK", ConnectionCheckLevel.Ok)]
    [Arguments("REVIT_MCP_TOOLSETS", ConnectionCheckLevel.Ok)]
    [Arguments("REVIT_MCP_OUTPUT_ROOT", ConnectionCheckLevel.Ok)]
#if STORE_CHANNEL
    [Arguments("REVIT_MCP_PACK_CATALOG_URL", ConnectionCheckLevel.Warning)]
#else
    [Arguments("REVIT_MCP_PACK_CATALOG_URL", ConnectionCheckLevel.Ok)]
#endif
    [Arguments("REVIT_MCP_SSH_OPTIONS", ConnectionCheckLevel.Warning)]
    [Arguments("REVIT_MCP_READ_ONLY", ConnectionCheckLevel.Warning)]
    public async Task SupportedUserOptionsAreNotStaleInAnyFormat(string option, ConnectionCheckLevel expected)
    {
        foreach (var target in new[] { ConnectTestSupport.Desktop, ConnectTestSupport.Desktop with { RootKey = "mcp", Format = McpConfigFormat.OpenCode } })
        {
            var text = JsonConfigEditor.Add(target, string.Empty)!.Replace("\"REVIT_MCP_HOST\"", $"\"{option}\": \"x\", \"REVIT_MCP_HOST\"");
            await Assert.That(ConnectionCheck.Client(target, text, McpServerSpec.Uvx).Level).IsEqualTo(expected);
        }
        await Assert.That(ConnectionCheck.Client(ConnectTestSupport.Codex, TomlConfigEditor.Add(string.Empty)! + option + " = 'x'\n", McpServerSpec.Uvx).Level).IsEqualTo(expected);
    }

    [Test]
    [Arguments("MY_KEY = \"\"\"\nfirst\nREVIT_MCP_HOST = 'x'\n\"\"\"\n", ConnectionCheckLevel.Ok)]
    [Arguments("MY_KEY = '''\nfirst\n'''\n", ConnectionCheckLevel.Ok)]
    [Arguments("MY_KEY = \"\"\"\nfirst\n\"\"\"\nREVIT_MCP_SSH_MUX = '0'\n", ConnectionCheckLevel.Warning)]
    [Arguments("MY_KEY = \"\"\"\nfirst\n\"\"\"\nMY_KEY = 'x'\n", ConnectionCheckLevel.Warning)]
    [Arguments("MY_KEY = [\n'a'\n]\n", ConnectionCheckLevel.Warning)]
    public async Task TomlReadsCompleteMultilineEnvironmentValues(string lines, ConnectionCheckLevel expected) =>
        await Assert.That(ConnectionCheck.Client(ConnectTestSupport.Codex, TomlConfigEditor.Add(string.Empty)! + lines, McpServerSpec.Uvx).Level).IsEqualTo(expected);

    [Test]
    public async Task TomlReportsAnInvalidLineInsteadOfThrowing() =>
        await Assert.That(ConnectionCheck.Client(ConnectTestSupport.Codex, TomlConfigEditor.Add(string.Empty)! + "garbage\n", McpServerSpec.Uvx).Level).IsNotEqualTo(ConnectionCheckLevel.Ok);

    [Test]
    public async Task VersionIgnoresBuildMetadataButNotReleaseOrPrerelease()
    {
        await Assert.That(ConnectionCheck.VersionsMatch("2.0.0+sha", "2.0.0")).IsTrue();
        await Assert.That(ConnectionCheck.VersionsMatch("2.0.0", "2.0.1")).IsFalse();
        await Assert.That(ConnectionCheck.VersionsMatch("2.0.0", "2.0.0-rc.1")).IsFalse();
    }

    [Test]
    public async Task SuccessfulStartupSpeaksOnlyAboutTheServer()
    {
        var result = ConnectionCheck.ServerStarted("2.0.0+sha", Initialize, Tools);
        await Assert.That(result.Level).IsEqualTo(ConnectionCheckLevel.Ok);
        await Assert.That(result.Advice).IsEqualTo("The server starts and offers its tools.");
    }

    [Test]
    public async Task StartupRejectsWrongVersionErrorEmptyToolsAndWrongResponseId()
    {
        await Assert.That(ConnectionCheck.ServerStarted("2.0.1", Initialize, Tools).Level).IsEqualTo(ConnectionCheckLevel.Problem);
        await Assert.That(ConnectionCheck.ServerStarted("2.0.0", "{\"id\":1,\"error\":{\"code\":-1}}", Tools).Level).IsEqualTo(ConnectionCheckLevel.Problem);
        await Assert.That(ConnectionCheck.ServerStarted("2.0.0", Initialize, "{\"id\":2,\"result\":{\"tools\":[]}}").Level).IsEqualTo(ConnectionCheckLevel.Problem);
        await Assert.That(ConnectionCheck.ServerStarted("2.0.0", Initialize, Tools.Replace("\"id\":2", "\"id\":3")).Level).IsEqualTo(ConnectionCheckLevel.Problem);
    }

    [Test]
    public async Task ProbeNeverStartsUvxOrMissingExecutable()
    {
        var uvx = await ConnectionServerProbe.CheckAsync(McpServerSpec.Uvx, "2.0.0", CancellationToken.None);
        var missing = await ConnectionServerProbe.CheckAsync(McpServerSpec.ForExecutable("missing.exe"), "2.0.0", CancellationToken.None);
        await Assert.That(uvx.Level).IsEqualTo(ConnectionCheckLevel.Warning);
        await Assert.That(missing.Level).IsEqualTo(ConnectionCheckLevel.Warning);
    }
}
