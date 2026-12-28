using System.Security.Cryptography;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Connect;

/// <summary>What happened to one client's <c>SKILL.md</c>.</summary>
public enum AgentSkillStatus
{
    /// <summary>The file was created.</summary>
    Installed,

    /// <summary>A file of an earlier release was replaced, or a modified one because force was set.</summary>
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

    // SHA-256 of the skill in every release, also in install_skills.py. A file with one of these was not edited by the user.
    // When SKILL.md changes, add its hash and keep the earlier ones.
    private static readonly string[] ReleasedContent =
    [
        "9C0B24007DA97B4CDF9CCB9029E535215F084E0B2503C2754A6D9B8B7D8BF7C6", // 3.1.0
        "0BA35DD787E6ED434B07977ABF43760800A1011D827F322470CFBC2E5179DF50", // 3.2.0
        "005326EBCA25375DAA288F9BA6704D31E28024A937C3FC21DCBF46C653F260F5" // 4.0.0
    ];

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

    /// <summary>Whether these bytes are the skill of some release, so replacing them loses no user change.</summary>
    internal static bool IsReleased(byte[] content)
    {
        using var sha = SHA256.Create();
        return ReleasedContent.Contains(BitConverter.ToString(sha.ComputeHash(content)).Replace("-", ""));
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

    /// <summary>Installs the skill for one client. Replaces a file of an earlier release. Never overwrites a modified file unless forced; never follows links.</summary>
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
                var current = File.ReadAllBytes(target);
                if (current.SequenceEqual(content)) return new(client, AgentSkillStatus.UpToDate, target);
                if (!force && !IsReleased(current)) return new(client, AgentSkillStatus.SkippedModified, target);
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
                throw new IOException(Loc.Source("{0} is a symbolic link or reparse point.", current));
            current = Path.GetDirectoryName(current) ?? string.Empty;
        }
    }

    /// <summary>One calm sentence for the dialog.</summary>
    public static string Describe(AgentSkillResult result) => result.Status switch
    {
        AgentSkillStatus.Installed => Loc.F("Agent skill installed for {0}.", DisplayName(result.Client)),
        AgentSkillStatus.Updated => Loc.F("Agent skill updated for {0}.", DisplayName(result.Client)),
        AgentSkillStatus.UpToDate => Loc.F("Agent skill for {0} is up to date.", DisplayName(result.Client)),
        AgentSkillStatus.SkippedModified => Loc.F("You changed the agent skill for {0}, so it was not updated.", DisplayName(result.Client)),
        _ => Loc.F("Agent skill for {0} was not installed: {1}", DisplayName(result.Client), Loc.Message(result.Detail))
    };

    private static string DisplayName(string client) => client switch
    {
        "claude" => "Claude",
        "codex" => "Codex",
        "cursor" => "Cursor",
        "antigravity" => "Antigravity",
        "vscode" => "Visual Studio Code",
        _ => client
    };
}
