using RevitModelMcp.Core.Connect;
using TUnit.Core.Enums;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class McpClientLocatorTests
{
    [Test]
    public async Task ListsClassicClientsInDialogOrder()
    {
        using var temp = new TempDirectory();
        var targets = McpClientLocator.Discover(temp.Combine("Roaming"), temp.Combine("Local"), temp.Combine("home"));
        await Assert.That(targets.Select(target => target.Id).ToArray())
            .IsEquivalentTo(new[] { "claude-desktop", "cursor", "vscode", "codex", "opencode" });
        await Assert.That(targets[0].ConfigPath).IsEqualTo(temp.Combine("Roaming", "Claude", "claude_desktop_config.json"));
        await Assert.That(targets[1].ConfigPath).IsEqualTo(temp.Combine("home", ".cursor", "mcp.json"));
        await Assert.That(targets[2].ConfigPath).IsEqualTo(temp.Combine("Roaming", "Code", "User", "mcp.json"));
        await Assert.That(targets[2].RootKey).IsEqualTo("servers");
        await Assert.That(targets[2].IncludeType).IsTrue();
        await Assert.That(targets[3].ConfigPath).IsEqualTo(temp.Combine("home", ".codex", "config.toml"));
        await Assert.That(targets[3].Format).IsEqualTo(McpConfigFormat.Toml);
        await Assert.That(targets[4].ConfigPath).IsEqualTo(temp.Combine("home", ".config", "opencode", "opencode.json"));
        await Assert.That(targets[4].RootKey).IsEqualTo("mcp");
    }

    [Test]
    public async Task CodexHomeMovesOnlyTheCodexConfiguration()
    {
        using var temp = new TempDirectory();
        var moved = McpClientLocator.Discover("r", "l", "h", temp.Path);
        var codex = moved.Single(target => target.Id == "codex");
        await Assert.That(codex.InstallProbe).IsEqualTo(temp.Path);
        await Assert.That(codex.ConfigPath).IsEqualTo(temp.Combine("config.toml"));
        var usual = McpClientLocator.Discover("r", "l", "h", "");
        await Assert.That(usual.Single(target => target.Id == "codex").ConfigPath).IsEqualTo(Path.Combine("h", ".codex", "config.toml"));
        await Assert.That(moved.Where(target => target.Id != "codex")).IsEquivalentTo(usual.Where(target => target.Id != "codex"));
        var installer = new InstallerConnect(temp.Combine("r"), temp.Combine("l"), temp.Combine("h"), McpServerSpec.Uvx, null, codexHome: temp.Path);
        await Assert.That(installer.Targets.Single().ConfigPath).IsEqualTo(temp.Combine("config.toml"));
    }

    [Test]
    public async Task NetworkCodexHomeIsNotProbedAutomatically()
    {
        var targets = McpClientLocator.Discover("r", "l", "h", @"\\server\share\codex");
        await Assert.That(targets.Where(target => McpClientLocator.IsNetworkCodex(target, @"\\server\share\codex")).Select(target => target.Id)).IsEquivalentTo(["codex"]);
        await Assert.That(targets.Any(target => McpClientLocator.IsNetworkCodex(target, null))).IsFalse();
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task CodexHomeInANetworkFolderIsNotATarget()
    {
        using var temp = new TempDirectory();
        // Unix resolves a doubled leading separator to the local folder, so only the path check can reject it.
        var installer = new InstallerConnect(temp.Combine("r"), temp.Combine("l"), temp.Combine("h"), McpServerSpec.Uvx, null, codexHome: "/" + temp.Path);
        await Assert.That(installer.Targets).IsEmpty();
    }

    [Test]
    public async Task AddsTheMicrosoftStorePackageOnlyWhenItExists()
    {
        using var temp = new TempDirectory();
        var package = temp.Combine("Local", "Packages", "Claude_pzs8sxrjxfjjc");
        Directory.CreateDirectory(package);
        Directory.CreateDirectory(temp.Combine("Local", "Packages", "Other_abc"));
        var targets = McpClientLocator.Discover(temp.Combine("Roaming"), temp.Combine("Local"), temp.Combine("home"));
        var store = targets.Single(target => target.Id == "claude-desktop-store");
        await Assert.That(store.InstallProbe).IsEqualTo(package);
        await Assert.That(store.ConfigPath).IsEqualTo(Path.Combine(package, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json"));
    }
}
