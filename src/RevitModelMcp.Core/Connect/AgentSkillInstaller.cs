namespace RevitModelMcp.Core.Connect;

/// <summary>What happened to one client's <c>SKILL.md</c>.</summary>
public enum AgentSkillStatus
{
    /// <summary>The file was created.</summary>
    Installed,

    /// <summary>A modified file was replaced because force was set.</summary>
    Updated,

    /// <summary>The file already has the bundled content.</summary>
    UpToDate,

    /// <summary>The file differs from the bundled content and was left alone.</summary>
    SkippedModified,

    /// <summary>The file could not be written safely.</summary>
    Failed
}

/// <summary>The outcome for one client.</summary>
/// <param name="Client">Client id (<c>claude</c>, <c>codex</c>, <c>cursor</c>, <c>antigravity</c>, <c>vscode</c>).</param>
/// <param name="Status">What happened.</param>
/// <param name="Path">The <c>SKILL.md</c> path.</param>
/// <param name="Detail">Why it failed; otherwise null.</param>
public sealed record AgentSkillResult(string Client, AgentSkillStatus Status, string Path, string? Detail = null);

/// <summary>Installs the bundled Model MCP agent skill into AI client skill folders. The content is shared with the Python package.</summary>
public sealed class AgentSkillInstaller(string home, string? codexHome = null)
{
    /// <summary>The supported client ids.</summary>
    public static IReadOnlyList<string> Clients { get; } = ["claude", "codex", "cursor", "antigravity", "vscode"];

    private const string SkillName = "revit-model-mcp";
    private readonly string _codexFolder = McpClientLocator.CodexFolder(home, codexHome);

    /// <summary>The bundled skill bytes.</summary>
    public static byte[] Content()
    {
        using var stream = typeof(AgentSkillInstaller).Assembly.GetManifestResourceStream("RevitModelMcp.Core.Connect.SKILL.md")
            ?? throw new InvalidOperationException("The bundled agent skill is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>Resolves the <c>SKILL.md</c> path for a client.</summary>
    public string SkillPath(string client)
    {
        var parts = client switch
        {
            "claude" => new[] { ".claude", "skills" },
            "codex" => ["skills"],
            "cursor" => [".cursor", "skills"],
            "antigravity" => [".gemini", "antigravity", "skills"],
            "vscode" => [".copilot", "skills"],
            _ => throw new ArgumentException("Unknown client: " + client, nameof(client))
        };
        return Path.Combine([client == "codex" ? _codexFolder : home, .. parts, SkillName, "SKILL.md"]);
    }

    /// <summary>Installs the skill for one client. Never overwrites a modified file unless forced; never follows links.</summary>
    public AgentSkillResult Install(string client, bool force = false)
    {
        var target = SkillPath(client);
        try
        {
            var content = Content();
            RejectLinks(client, target);
            var exists = File.Exists(target);
            if (exists)
            {
                if (File.ReadAllBytes(target).SequenceEqual(content)) return new(client, AgentSkillStatus.UpToDate, target);
                if (!force) return new(client, AgentSkillStatus.SkippedModified, target);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            RejectLinks(client, target);
            var temporary = Path.Combine(Path.GetDirectoryName(target)!, ".SKILL-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllBytes(temporary, content);
                if (exists) File.Replace(temporary, target, null);
                else File.Move(temporary, target);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            return new(client, exists ? AgentSkillStatus.Updated : AgentSkillStatus.Installed, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(client, AgentSkillStatus.Failed, target, exception.Message);
        }
    }

    private void RejectLinks(string client, string target)
    {
        var root = Path.GetFullPath(client == "codex" && !string.IsNullOrEmpty(codexHome) ? _codexFolder : home).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = Path.GetFullPath(target);
        while (current.Length > root.Length && current.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(current + " is a symbolic link or reparse point.");
            current = Path.GetDirectoryName(current) ?? string.Empty;
        }
    }

    /// <summary>One calm sentence for the dialog.</summary>
    public static string Describe(AgentSkillResult result) => result.Status switch
    {
        AgentSkillStatus.Installed => $"Agent skill installed for {result.Client}.",
        AgentSkillStatus.Updated => $"Agent skill updated for {result.Client}.",
        AgentSkillStatus.UpToDate => $"Agent skill for {result.Client} is up to date.",
        AgentSkillStatus.SkippedModified => $"Agent skill for {result.Client} was edited by you and was left unchanged.",
        _ => $"Agent skill for {result.Client} was not installed: {result.Detail}"
    };
}
