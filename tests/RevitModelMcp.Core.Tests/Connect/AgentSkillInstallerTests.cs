using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class AgentSkillInstallerTests
{
    [Test]
    [Arguments("claude", ".claude/skills")]
    [Arguments("codex", ".codex/skills")]
    [Arguments("cursor", ".cursor/skills")]
    [Arguments("antigravity", ".gemini/antigravity/skills")]
    [Arguments("vscode", ".copilot/skills")]
    public async Task ResolvesPathPerClient(string client, string root)
    {
        using var home = new TempDirectory();
        var expected = Path.Combine(home.Path, Path.Combine(root.Split('/')), "revit-model-mcp", "SKILL.md");
        await Assert.That(new AgentSkillInstaller(home.Path).SkillPath(client)).IsEqualTo(expected);
    }

    [Test]
    public async Task CodexHomeMovesOnlyTheCodexSkill()
    {
        using var home = new TempDirectory();
        using var codex = new TempDirectory();
        var installer = new AgentSkillInstaller(home.Path, codex.Path);
        var expected = codex.Combine("skills", "revit-model-mcp", "SKILL.md");
        await Assert.That(installer.SkillPath("codex")).IsEqualTo(expected);
        await Assert.That(installer.SkillPath("cursor")).IsEqualTo(new AgentSkillInstaller(home.Path).SkillPath("cursor"));
        await Assert.That(new AgentSkillInstaller(home.Path, "").SkillPath("codex")).IsEqualTo(home.Combine(".codex", "skills", "revit-model-mcp", "SKILL.md"));
        await Assert.That(installer.Install("codex").Status).IsEqualTo(AgentSkillStatus.Installed);
        await Assert.That(File.Exists(expected)).IsTrue();
    }

    [Test]
    public async Task LinkedSkillFileBelowCodexHomeIsRejected()
    {
        using var home = new TempDirectory();
        using var codex = new TempDirectory();
        var installer = new AgentSkillInstaller(home.Path, codex.Path);
        var outside = home.Combine("outside.md");
        File.WriteAllText(outside, "x");
        Directory.CreateDirectory(Path.GetDirectoryName(installer.SkillPath("codex"))!);
        LinkOrSkip(() => File.CreateSymbolicLink(installer.SkillPath("codex"), outside));
        await Assert.That(installer.Install("codex", force: true).Status).IsEqualTo(AgentSkillStatus.Failed);
        await Assert.That(File.ReadAllText(outside)).IsEqualTo("x");
    }

    [Test]
    public async Task RelativeCodexHomeUsesOneFolderForConfigurationAndSkill()
    {
        using var home = new TempDirectory();
        // Relative to the working directory of the test, not to the profile.
        var relative = "rmm-codex-" + Guid.NewGuid().ToString("N");
        var absolute = Path.GetFullPath(relative);
        var config = McpClientLocator.Discover("r", "l", home.Path, relative).Single(target => target.Id == "codex").ConfigPath;
        await Assert.That(config).IsEqualTo(Path.Combine(absolute, "config.toml"));
        await Assert.That(new AgentSkillInstaller(home.Path, relative).SkillPath("codex"))
            .IsEqualTo(Path.Combine(absolute, "skills", "revit-model-mcp", "SKILL.md"));
    }

    [Test]
    public async Task LinkBelowRelativeCodexHomeIsRejected()
    {
        using var home = new TempDirectory();
        var relative = "rmm-codex-" + Guid.NewGuid().ToString("N");
        var absolute = Path.GetFullPath(relative);
        try
        {
            var installer = new AgentSkillInstaller(home.Path, relative);
            Directory.CreateDirectory(absolute);
            LinkOrSkip(() => Directory.CreateSymbolicLink(Path.Combine(absolute, "skills"), home.Path));
            await Assert.That(installer.Install("codex").Status).IsEqualTo(AgentSkillStatus.Failed);
            await Assert.That(Directory.EnumerateFileSystemEntries(home.Path)).IsEmpty();
        }
        finally { if (Directory.Exists(absolute)) Directory.Delete(absolute, true); }
    }

    private static void LinkOrSkip(Action createLink)
    {
        try { createLink(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Skip.Test("Symbolic links are unavailable."); }
    }

    [Test]
    public async Task FileOfAnEarlierReleaseIsUpdatedAndAnEditedOneIsKept()
    {
        using var home = new TempDirectory();
        using var resource = typeof(AgentSkillInstallerTests).Assembly.GetManifestResourceStream("agent-skill-3.1.0.md")!;
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        var installer = new AgentSkillInstaller(home.Path);
        var target = installer.SkillPath("claude");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, [.. buffer.ToArray(), (byte)'x']);
        await Assert.That(installer.Install("claude").Status).IsEqualTo(AgentSkillStatus.SkippedModified);
        File.WriteAllBytes(target, buffer.ToArray());
        await Assert.That(installer.Install("claude").Status).IsEqualTo(AgentSkillStatus.Updated);
        await Assert.That(File.ReadAllBytes(target)).IsEquivalentTo(AgentSkillInstaller.Content());
    }

    [Test]
    public async Task CurrentSkillWillBeRecognisedByLaterReleases() =>
        await Assert.That(AgentSkillInstaller.IsReleased(AgentSkillInstaller.Content())).IsTrue();

    [Test]
    public async Task InstallsBundledContentForEveryClientThenReportsUpToDate()
    {
        using var home = new TempDirectory();
        var installer = new AgentSkillInstaller(home.Path);
        foreach (var client in AgentSkillInstaller.Clients)
        {
            var first = installer.Install(client);
            await Assert.That(first.Status).IsEqualTo(AgentSkillStatus.Installed);
            await Assert.That(File.ReadAllBytes(first.Path).SequenceEqual(AgentSkillInstaller.Content())).IsTrue();
            await Assert.That(installer.Install(client).Status).IsEqualTo(AgentSkillStatus.UpToDate);
        }
    }

    [Test]
    public async Task BundledSkillHasFrontmatterAndNoDashes()
    {
        var text = System.Text.Encoding.UTF8.GetString(AgentSkillInstaller.Content());
        await Assert.That(text.StartsWith("---", StringComparison.Ordinal)).IsTrue();
        await Assert.That(text.Contains("name: revit-model-mcp")).IsTrue();
        await Assert.That(text.Contains('\u2014') || text.Contains('\u2013')).IsFalse();
    }

    [Test]
    public async Task ModifiedFileIsKeptUnlessForced()
    {
        using var home = new TempDirectory();
        var installer = new AgentSkillInstaller(home.Path);
        var path = installer.Install("codex").Path;
        File.WriteAllText(path, "mine");
        await Assert.That(installer.Install("codex").Status).IsEqualTo(AgentSkillStatus.SkippedModified);
        await Assert.That(File.ReadAllText(path)).IsEqualTo("mine");
        await Assert.That(installer.Install("codex", force: true).Status).IsEqualTo(AgentSkillStatus.Updated);
        await Assert.That(File.ReadAllBytes(path).SequenceEqual(AgentSkillInstaller.Content())).IsTrue();
    }

    [Test]
    public async Task LinkedTargetIsRejected()
    {
        using var home = new TempDirectory();
        var installer = new AgentSkillInstaller(home.Path);
        var target = installer.SkillPath("cursor");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var outside = home.Combine("outside.md");
        File.WriteAllText(outside, "x");
        try { File.CreateSymbolicLink(target, outside); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }
        await Assert.That(installer.Install("cursor", force: true).Status).IsEqualTo(AgentSkillStatus.Failed);
        await Assert.That(File.ReadAllText(outside)).IsEqualTo("x");
    }
}
