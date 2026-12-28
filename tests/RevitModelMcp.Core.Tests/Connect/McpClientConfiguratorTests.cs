using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class McpClientConfiguratorTests
{
    private static readonly DateTime Now = new(2026, 10, 10, 20, 30, 15);

    private static McpClientTarget Json(TempDirectory temp) => new("cursor", "Cursor", temp.Combine(".cursor"),
        temp.Combine(".cursor", "mcp.json"), McpConfigFormat.Json);

    private static McpClientTarget Toml(TempDirectory temp) => new("codex", "Codex", temp.Combine(".codex"),
        temp.Combine(".codex", "config.toml"), McpConfigFormat.Toml);

    [Test]
    public async Task MissingFolderIsNotInstalledAndAddRefuses()
    {
        using var temp = new TempDirectory();
        var configurator = new McpClientConfigurator(() => Now);
        await Assert.That(configurator.Inspect(Json(temp)).State).IsEqualTo(McpClientState.NotInstalled);
        Assert.Throws<McpConfigException>(() => configurator.Add(Json(temp)));
        await Assert.That(Directory.Exists(temp.Combine(".cursor"))).IsFalse();
    }

    [Test]
    public async Task InstalledWithoutFileIsNotConfiguredAndAddCreatesIt()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".cursor"));
        var target = Json(temp);
        var configurator = new McpClientConfigurator(() => Now);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.NotConfigured);
        var change = configurator.Add(target);
        await Assert.That(change.Changed).IsTrue();
        await Assert.That(change.BackupPath).IsNull();
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.Configured);
        await Assert.That(configurator.Remove(target).Changed).IsTrue();
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.NotConfigured);
    }

    [Test]
    public async Task ChangingAnExistingFileWritesATimestampedBackupOfTheOldContent()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".codex"));
        var target = Toml(temp);
        const string original = "# mine\nmodel = \"x\"\n";
        File.WriteAllText(target.ConfigPath, original);
        var configurator = new McpClientConfigurator(() => Now);
        var change = configurator.Add(target);
        await Assert.That(change.BackupPath).IsEqualTo(target.ConfigPath + ".20261010-203015.bak");
        await Assert.That(File.ReadAllText(change.BackupPath!)).IsEqualTo(original);
        await Assert.That(File.ReadAllText(target.ConfigPath).StartsWith(original, StringComparison.Ordinal)).IsTrue();
        var second = configurator.Remove(target);
        await Assert.That(second.BackupPath).IsEqualTo(target.ConfigPath + ".20261010-203015-2.bak");
        await Assert.That(File.ReadAllText(target.ConfigPath)).IsEqualTo(original);
        await Assert.That(Directory.GetFiles(temp.Combine(".codex")).Any(path => path.EndsWith(".tmp", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task NoOpDoesNotTouchOrBackUpTheFile()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".cursor"));
        var target = Json(temp);
        File.WriteAllText(target.ConfigPath, "{}");
        var configurator = new McpClientConfigurator(() => Now);
        var change = configurator.Remove(target);
        await Assert.That(change.Changed).IsFalse();
        await Assert.That(Directory.GetFiles(temp.Combine(".cursor")).Length).IsEqualTo(1);
    }

    [Test]
    public async Task UnreadableFileIsReportedAndLeftByteForByteAlone()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".cursor"));
        var target = Json(temp);
        File.WriteAllText(target.ConfigPath, "{ broken");
        var configurator = new McpClientConfigurator(() => Now);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.Unreadable);
        Assert.Throws<McpConfigException>(() => configurator.Add(target));
        await Assert.That(File.ReadAllText(target.ConfigPath)).IsEqualTo("{ broken");
        await Assert.That(Directory.GetFiles(temp.Combine(".cursor")).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Utf8BomIsPreserved()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".cursor"));
        var target = Json(temp);
        File.WriteAllBytes(target.ConfigPath, [0xEF, 0xBB, 0xBF, .. "{\"a\": 1}"u8.ToArray()]);
        var configurator = new McpClientConfigurator(() => Now);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.NotConfigured);
        configurator.Add(target);
        var bytes = File.ReadAllBytes(target.ConfigPath);
        await Assert.That(bytes[0]).IsEqualTo((byte)0xEF);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.Configured);
    }

    [Test]
    public async Task FileThatIsNotUtf8IsRefusedAndLeftByteForByteAlone()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".cursor"));
        var target = Json(temp);
        // "é" in Windows-1252.
        byte[] original = [.. "{\"name\": \"caf"u8.ToArray(), 0xE9, .. "\"}"u8.ToArray()];
        File.WriteAllBytes(target.ConfigPath, original);
        var configurator = new McpClientConfigurator(() => Now);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.Unreadable);
        Assert.Throws<McpConfigException>(() => configurator.Add(target));
        await Assert.That(ConnectionCheck.Clients([target], McpServerSpec.Uvx)[0].Level).IsEqualTo(ConnectionCheckLevel.Problem);
        await Assert.That(File.ReadAllBytes(target.ConfigPath).SequenceEqual(original)).IsTrue();
        await Assert.That(Directory.GetFiles(temp.Combine(".cursor")).Length).IsEqualTo(1);
    }

    private const string BundledPath = @"C:\Program Files\Model MCP\server\revit-model-mcp.exe";

    private static readonly McpServerSpec Bundled = McpServerSpec.ForExecutable(BundledPath);

    [Test]
    public async Task JsonEntryWithAnotherCommandIsDifferentAndUpdateReplacesOnlyIt()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".cursor"));
        var target = Json(temp);
        const string original =
            "{\n  // mine\n  \"theme\": \"dark\",\n  \"mcpServers\": {\n    \"other\": { \"command\": \"npx\", \"args\": [\"x\"] },\n" +
            "    \"revit-model-mcp\": { \"command\": \"uvx\", \"args\": [\"revit-model-mcp==0.6.0\"] }\n  }\n}\n";
        File.WriteAllText(target.ConfigPath, original);
        var configurator = new McpClientConfigurator(() => Now, Bundled);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.ConfiguredDifferentCommand);
        await Assert.That(configurator.Add(target).Changed).IsFalse();

        var change = configurator.Update(target);
        await Assert.That(change.Changed).IsTrue();
        await Assert.That(File.ReadAllText(change.BackupPath!)).IsEqualTo(original);
        var text = File.ReadAllText(target.ConfigPath);
        await Assert.That(text).Contains("// mine");
        await Assert.That(text).Contains("\"other\": { \"command\": \"npx\", \"args\": [\"x\"] }");
        await Assert.That(text).Contains(BundledPath.Replace("\\", "\\\\"));
        await Assert.That(text).DoesNotContain("0.6.0");
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.Configured);
        await Assert.That(configurator.Update(target).Changed).IsFalse();
    }

    [Test]
    public async Task TomlEntryWithAnotherCommandIsDifferentAndUpdateReplacesOnlyIt()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".codex"));
        var target = Toml(temp);
        const string original =
            "# mine\nmodel = \"x\"\n\n[mcp_servers.other]\ncommand = \"npx\"\nargs = [\"x\"]\n\n" +
            "[mcp_servers.revit-model-mcp]\ncommand = \"uvx\"\nargs = [\"revit-model-mcp==0.6.0\"]\n\n" +
            "[mcp_servers.revit-model-mcp.env]\nREVIT_MCP_HOST = \"local\"\n\n[tui]\nnotifications = true\n";
        File.WriteAllText(target.ConfigPath, original);
        var configurator = new McpClientConfigurator(() => Now, Bundled);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.ConfiguredDifferentCommand);

        var change = configurator.Update(target);
        await Assert.That(change.Changed).IsTrue();
        await Assert.That(File.ReadAllText(change.BackupPath!)).IsEqualTo(original);
        var text = File.ReadAllText(target.ConfigPath);
        await Assert.That(text).Contains("# mine\nmodel = \"x\"");
        await Assert.That(text).Contains("[mcp_servers.other]\ncommand = \"npx\"\nargs = [\"x\"]");
        await Assert.That(text).Contains("[tui]\nnotifications = true");
        await Assert.That(text).DoesNotContain("0.6.0");
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.Configured);
        await Assert.That(configurator.Update(target).Changed).IsFalse();
    }

    [Test]
    [Arguments("mcpServers", "env", McpConfigFormat.Json)]
    [Arguments("mcp", "environment", McpConfigFormat.OpenCode)]
    public async Task JsonUpdateKeepsUserVariablesAndResetsOurs(string rootKey, string envKey, McpConfigFormat format)
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".cursor"));
        var target = Json(temp) with { Format = format, RootKey = rootKey };
        var command = format == McpConfigFormat.OpenCode ? "[\"old\"]" : "\"old\"";
        File.WriteAllText(target.ConfigPath,
            $"{{ \"{rootKey}\": {{ \"revit-model-mcp\": {{ \"command\": {command}, \"{envKey}\": " +
            "{ \"HTTPS_PROXY\": \"http://proxy:1/\\u00e9\", \"REVIT_MCP_HOST\": \"LOCAL\", \"MY_KEY\": \"a\\\\b\" } } } }");
        var configurator = new McpClientConfigurator(() => Now, Bundled);
        await Assert.That(configurator.Update(target).Changed).IsTrue();
        var text = File.ReadAllText(target.ConfigPath);
        await Assert.That(text).Contains("\"HTTPS_PROXY\": \"http://proxy:1/\\u00e9\"");
        await Assert.That(text).Contains("\"MY_KEY\": \"a\\\\b\"");
        await Assert.That(text).Contains("\"REVIT_MCP_HOST\": \"local\"");
        await Assert.That(text).DoesNotContain("LOCAL");
        await Assert.That(ConnectionCheck.Client(target, text, Bundled).Level).IsEqualTo(ConnectionCheckLevel.Ok);
    }

    [Test]
    [Arguments("[mcp_servers.revit-model-mcp]\ncommand = \"old\"\n\n[mcp_servers.revit-model-mcp.env]\n# proxy\nHTTPS_PROXY = 'http://proxy:1' # mine\nREVIT_MCP_HOST = \"LOCAL\"\nMY_KEY = \"a,}b\"\n")]
    [Arguments("[mcp_servers.revit-model-mcp]\ncommand = \"old\"\nenv = { HTTPS_PROXY = 'http://proxy:1', \"REVIT_MCP_HOST\" = \"LOCAL\", MY_KEY = \"a,}b\" }\n")]
    [Arguments("[mcp_servers.revit-model-mcp]\ncommand = \"old\"\nenv.HTTPS_PROXY = 'http://proxy:1'\nenv.REVIT_MCP_HOST = \"LOCAL\"\nenv.MY_KEY = \"a,}b\"\n")]
    public async Task TomlUpdateKeepsUserVariablesAndResetsOurs(string original)
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".codex"));
        var target = Toml(temp);
        File.WriteAllText(target.ConfigPath, original + "\n[tui]\nnotifications = true\n");
        var configurator = new McpClientConfigurator(() => Now, Bundled);
        await Assert.That(configurator.Update(target).Changed).IsTrue();
        var text = File.ReadAllText(target.ConfigPath);
        await Assert.That(text).Contains("\nHTTPS_PROXY = 'http://proxy:1'");
        await Assert.That(text).Contains("\nMY_KEY = \"a,}b\"\n");
        await Assert.That(text).Contains("\nREVIT_MCP_HOST = \"local\"\n");
        await Assert.That(text).DoesNotContain("LOCAL");
        await Assert.That(text).Contains("[tui]\nnotifications = true");
        await Assert.That(ConnectionCheck.Client(target, text, Bundled).Level).IsEqualTo(ConnectionCheckLevel.Ok);
    }

    [Test]
    [Arguments("env = { KEY = \"\\uD800\" }")]
    [Arguments("env = { KEY = \"\\U00110000\" }")]
    [Arguments("env = { KEY = \"\\UFFFFFFFF\" }")]
    [Arguments("env.KEY = \"\\uDFFF\"")]
    [Arguments("env.\"\\uD800\" = \"value\"")]
    public async Task TomlUpdateRefusesInvalidUnicodeEscapes(string env)
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".codex"));
        var target = Toml(temp);
        var original = "[mcp_servers.revit-model-mcp]\ncommand = \"old\"\n" + env + "\n";
        File.WriteAllText(target.ConfigPath, original);
        Assert.Throws<McpConfigException>(() => new McpClientConfigurator(() => Now, Bundled).Update(target));
        await Assert.That(File.ReadAllText(target.ConfigPath)).IsEqualTo(original);
    }

    [Test]
    [Arguments("[mcp_servers.revit-model-mcp]\ncommand = \"old\"\n[mcp_servers.revit-model-mcp.\"e\\u006Ev\"]\n\"MY\\u005FKEY\" = \"value\"\n\"REVIT_MCP\\u005FHOST\" = \"LOCAL\"\n\"a\\\"b\\tc\" = \"q\"\n")]
    [Arguments("[mcp_servers.\"revit\\u002Dmodel-mcp\"]\ncommand = \"old\"\n\"\\u0065nv\" = { \"MY\\u005FKEY\" = \"value\", \"REVIT_MCP\\u005FHOST\" = \"LOCAL\", \"a\\\"b\\tc\" = \"q\" }\n")]
    public async Task TomlUpdateKeepsTheNamesOfEscapedKeys(string original)
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".codex"));
        var target = Toml(temp);
        File.WriteAllText(target.ConfigPath, original);
        await Assert.That(new McpClientConfigurator(() => Now, Bundled).Update(target).Changed).IsTrue();
        var text = File.ReadAllText(target.ConfigPath);
        await Assert.That(text).Contains("\nMY_KEY = \"value\"\n");
        await Assert.That(text).Contains("\n\"a\\\"b\\u0009c\" = \"q\"\n");
        await Assert.That(text).Contains("\nREVIT_MCP_HOST = \"local\"\n");
        await Assert.That(text).DoesNotContain("LOCAL");
        await Assert.That(ConnectionCheck.Client(target, text, Bundled).Level).IsEqualTo(ConnectionCheckLevel.Ok);
    }

    [Test]
    public async Task TomlUpdateRefusesVariablesItCannotKeep()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".codex"));
        var target = Toml(temp);
        const string original = "[mcp_servers.revit-model-mcp]\ncommand = \"old\"\nenv = { NESTED = { a = \"b\" } }\n";
        File.WriteAllText(target.ConfigPath, original);
        Assert.Throws<McpConfigException>(() => new McpClientConfigurator(() => Now, Bundled).Update(target));
        await Assert.That(File.ReadAllText(target.ConfigPath)).IsEqualTo(original);
        await Assert.That(Directory.GetFiles(temp.Combine(".codex")).Length).IsEqualTo(1);
    }

    [Test]
    public async Task UpdateDoesNothingWithoutAnEntryOrFile()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(".cursor"));
        var target = Json(temp);
        var configurator = new McpClientConfigurator(() => Now, Bundled);
        await Assert.That(configurator.Update(target).Changed).IsFalse();
        await Assert.That(File.Exists(target.ConfigPath)).IsFalse();
        File.WriteAllText(target.ConfigPath, "{ \"mcpServers\": {} }");
        await Assert.That(configurator.Update(target).Changed).IsFalse();
    }

    [Test]
    public async Task TomlLiteralStringAndMultilineArgsAreRecognizedAsTheSameCommand()
    {
        var spec = McpServerSpec.Uvx;
        var text = "[mcp_servers.revit-model-mcp]\ncommand = 'uvx'\nargs = [\n  \"revit-model-mcp\", # pinned by name\n]\n";
        await Assert.That(TomlConfigEditor.Inspect(ConnectTestSupport.Codex, text, spec).State).IsEqualTo(McpClientState.Configured);
        await Assert.That(TomlConfigEditor.Inspect(ConnectTestSupport.Codex, text, Bundled).State)
            .IsEqualTo(McpClientState.ConfiguredDifferentCommand);
    }

    [Test]
    public async Task JsonEntryWithoutCommandCountsAsDifferent()
    {
        const string text = "{ \"mcpServers\": { \"revit-model-mcp\": { \"args\": [] } } }";
        await Assert.That(JsonConfigEditor.Inspect(ConnectTestSupport.Desktop, text, McpServerSpec.Uvx).State)
            .IsEqualTo(McpClientState.ConfiguredDifferentCommand);
        await Assert.That(JsonConfigEditor.Inspect(ConnectTestSupport.Desktop, text).State).IsEqualTo(McpClientState.Configured);
    }

    [Test]
    [Arguments("{\"mcpServers\":{\"revit-model-mcp\":{\"url\":\"http://x\"}}}")]
    [Arguments("{\"mcpServers\":{\"revit-model-mcp\":{\"type\":\"http\"}}}")]
    [Arguments("{\"mcpServers\":{\"revit-model-mcp\":{\"command\":\"uvx\",\"args\":[\"revit-model-mcp\"],\"env\":{\"REVIT_MCP_HOST\":\"ssh:bim\"}}}}")]
    [Arguments("[mcp_servers.revit-model-mcp]\nurl = \"http://x\"\n")]
    [Arguments("[mcp_servers.revit-model-mcp]\ncommand = \"uvx\"\nargs = [\"revit-model-mcp\"]\n[mcp_servers.revit-model-mcp.env]\nREVIT_MCP_HOST = \"http://bim:8765\"\n")]
    [Arguments("[mcp_servers.revit-model-mcp]\ncommand = \"old\"\nenv = { MY_KEY = \"a\", REVIT_MCP_HOST = \"ssh:bim\" }\n")]
    public async Task EntryForAnotherComputerIsNeverReplaced(string text)
    {
        using var temporary = new TempDirectory();
        var target = (text[0] == '{' ? ConnectTestSupport.Desktop : ConnectTestSupport.Codex) with
        { InstallProbe = temporary.Path, ConfigPath = temporary.Combine("config") };
        File.WriteAllText(target.ConfigPath, text);
        var configurator = new McpClientConfigurator(null, McpServerSpec.Uvx);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.RemoteServer);
        await Assert.That(configurator.Update(target).Changed).IsFalse();
        await Assert.That(configurator.Add(target).Changed).IsFalse();
        await Assert.That(File.ReadAllText(target.ConfigPath)).IsEqualTo(text);
        await Assert.That(configurator.Remove(target).Changed).IsTrue();
    }
}
