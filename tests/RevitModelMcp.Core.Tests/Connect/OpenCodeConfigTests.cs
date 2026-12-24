using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class OpenCodeConfigTests
{
    private static readonly DateTime Now = new(2026, 10, 10, 20, 30, 15);
    private static readonly McpServerSpec Exe = McpServerSpec.ForExecutable(@"C:\Model MCP\server\revit-model-mcp.exe");

    private static McpClientTarget Target(TempDirectory temp) =>
        McpClientLocator.Discover(temp.Combine("Roaming"), temp.Combine("Local"), temp.Combine("home")).Single(t => t.Id == "opencode");

    private static string Folder(TempDirectory temp) => temp.Combine("home", ".config", "opencode");

    [Test]
    public async Task MissingFolderIsNotInstalledAndNothingIsCreated()
    {
        using var temp = new TempDirectory();
        var target = Target(temp);
        var configurator = new McpClientConfigurator(() => Now);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.NotInstalled);
        Assert.Throws<McpConfigException>(() => configurator.Add(target));
        await Assert.That(Directory.Exists(temp.Combine("home", ".config"))).IsFalse();
    }

    [Test]
    public async Task ExistingFolderIsNotConfigured()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Folder(temp));
        await Assert.That(new McpClientConfigurator(() => Now).Inspect(Target(temp)).State).IsEqualTo(McpClientState.NotConfigured);
    }

    [Test]
    public async Task JsoncIsUsedOnlyWhenJsonIsMissing()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Folder(temp));
        File.WriteAllText(Path.Combine(Folder(temp), "opencode.jsonc"), "{}");
        await Assert.That(Target(temp).ConfigPath).IsEqualTo(Path.Combine(Folder(temp), "opencode.jsonc"));
        File.WriteAllText(Path.Combine(Folder(temp), "opencode.json"), "{}");
        await Assert.That(Target(temp).ConfigPath).IsEqualTo(Path.Combine(Folder(temp), "opencode.json"));
    }

    [Test]
    public async Task AddWritesTheOpenCodeEntryAndKeepsOtherKeys()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Folder(temp));
        var target = Target(temp);
        File.WriteAllText(target.ConfigPath, "{\n  \"theme\": \"dark\"\n}\n");
        var configurator = new McpClientConfigurator(() => Now, Exe);
        var change = configurator.Add(target);
        await Assert.That(change.Changed).IsTrue();
        await Assert.That(change.BackupPath).IsNotNull();
        var text = File.ReadAllText(target.ConfigPath);
        await Assert.That(text).Contains("\"theme\": \"dark\"");
        await Assert.That(text).Contains("\"mcp\": {");
        await Assert.That(text).Contains("\"type\": \"local\"");
        await Assert.That(text).Contains("\"command\": [\"C:\\\\Model MCP\\\\server\\\\revit-model-mcp.exe\"]");
        await Assert.That(text).Contains("\"REVIT_MCP_HOST\": \"local\"");
        await Assert.That(text).Contains("\"REVIT_MCP_REDACT_PATHS\": \"1\"");
        await Assert.That(text).Contains("\"enabled\": true");
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.Configured);
        await Assert.That(configurator.Add(target).Changed).IsFalse();
    }

    [Test]
    public async Task UvxFallbackIsAnArray()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Folder(temp));
        var target = Target(temp);
        new McpClientConfigurator(() => Now).Add(target);
        await Assert.That(File.ReadAllText(target.ConfigPath)).Contains("\"command\": [\"uvx\", \"revit-model-mcp\"]");
    }

    [Test]
    public async Task DifferentCommandIsUpdatedAndThenRemoved()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Folder(temp));
        var target = Target(temp);
        new McpClientConfigurator(() => Now).Add(target);
        var configurator = new McpClientConfigurator(() => Now, Exe);
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.ConfiguredDifferentCommand);
        await Assert.That(configurator.Update(target).Changed).IsTrue();
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.Configured);
        await Assert.That(configurator.Update(target).Changed).IsFalse();
        await Assert.That(configurator.Remove(target).Changed).IsTrue();
        await Assert.That(configurator.Inspect(target).State).IsEqualTo(McpClientState.NotConfigured);
        await Assert.That(configurator.Remove(target).Changed).IsFalse();
    }

    [Test]
    public async Task DisabledEntryIsFlaggedByTheConnectionCheck()
    {
        using var temp = new TempDirectory();
        var target = Target(temp);
        var text = JsonConfigEditor.Add(target, string.Empty, Exe)!.Replace("\"enabled\": true", "\"enabled\": false");
        await Assert.That(ConnectionCheck.Client(target, text, Exe).Level).IsEqualTo(ConnectionCheckLevel.Warning);
        await Assert.That(ConnectionCheck.Client(target, JsonConfigEditor.Add(target, string.Empty, Exe)!, Exe).Level)
            .IsEqualTo(ConnectionCheckLevel.Ok);
    }

    [Test]
    [Arguments("opencode.jsonc")]
    [Arguments("opencode.json")]
    public async Task FilesWithCommentsAreNeverRewritten(string file)
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Folder(temp));
        var path = Path.Combine(Folder(temp), file);
        var original = "{\n  // my settings\n  \"theme\": \"dark\"\n}\n";
        File.WriteAllText(path, original);
        var target = Target(temp);
        var configurator = new McpClientConfigurator(() => Now, Exe);
        var exception = Assert.Throws<McpConfigException>(() => configurator.Add(target));
        await Assert.That(exception.Message).Contains("\"enabled\": true");
        await Assert.That(exception.Message).Contains("\"mcp\": {");
        await Assert.That(File.ReadAllText(path)).IsEqualTo(original);
        await Assert.That(Directory.GetFiles(Folder(temp)).Length).IsEqualTo(1);
    }

    [Test]
    public async Task CommentedFileWithAnEntryRefusesUpdateAndRemove()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Folder(temp));
        var target = Target(temp);
        var original = JsonConfigEditor.Add(target, "{\n  // note\n}\n", new McpServerSpec("other", []))!;
        File.WriteAllText(target.ConfigPath, original);
        var configurator = new McpClientConfigurator(() => Now, Exe);
        Assert.Throws<McpConfigException>(() => configurator.Update(target));
        Assert.Throws<McpConfigException>(() => configurator.Remove(target));
        await Assert.That(File.ReadAllText(target.ConfigPath)).IsEqualTo(original);
    }

    [Test]
    public async Task SlashesInsideStringsAreNotComments()
    {
        await Assert.That(JsonConfigEditor.HasComments("{\"url\": \"https://example.com/a\"}")).IsFalse();
        await Assert.That(JsonConfigEditor.HasComments("{\"a\": \"x\\\"//\"}")).IsFalse();
        await Assert.That(JsonConfigEditor.HasComments("{ /* c */ }")).IsTrue();
    }
}
