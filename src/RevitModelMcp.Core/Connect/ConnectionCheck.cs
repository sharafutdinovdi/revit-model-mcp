using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Connect;

public enum ConnectionCheckLevel { Ok, NotConnected, Warning, Problem }

public sealed record ConnectionCheckResult(string Step, ConnectionCheckLevel Level, string Advice)
{
    public string Status => Level switch
    {
        ConnectionCheckLevel.Ok => Loc.T("ok"),
        ConnectionCheckLevel.NotConnected => Loc.T("not connected"),
        ConnectionCheckLevel.Warning => Loc.T("warning"),
        _ => Loc.T("problem")
    };

    public override string ToString() => $"{Status}: {Step}: {Advice}";
}

public static class ConnectionCheck
{
    public static ConnectionCheckResult LocalChannel(bool listening) => listening
        ? new(Loc.T("This Revit"), ConnectionCheckLevel.Ok, Loc.T("The add-in is loaded and its local channel is available."))
        : new(Loc.T("This Revit"), ConnectionCheckLevel.Problem, Loc.T("The add-in is loaded but its local channel is unavailable; use Repair connection permissions or restart Revit."));

    public static ConnectionCheckResult Server(McpServerSpec? spec, bool exists) => spec is null
        ? new(Loc.T("Server"), ConnectionCheckLevel.Problem, Loc.T("The bundled server is missing; reinstall Model MCP."))
        : spec == McpServerSpec.Uvx
            ? new(Loc.T("Server"), ConnectionCheckLevel.Warning, Loc.T("The uvx version cannot be checked offline; install the bundled server for an offline check."))
            : exists
                ? new(Loc.T("Server file"), ConnectionCheckLevel.Ok, Loc.T("The bundled executable exists; its version is checked when it starts below."))
                : new(Loc.T("Server file"), ConnectionCheckLevel.Problem, Loc.T("The configured executable is missing; reinstall Model MCP."));

    /// <param name="targets">The apps to check.</param>
    /// <param name="spec">The expected entry.</param>
    /// <param name="claudeConfigFolder">The <c>CLAUDE_CONFIG_DIR</c> folder, or null. A network folder is not read.</param>
    public static IReadOnlyList<ConnectionCheckResult> Clients(IEnumerable<McpClientTarget> targets, McpServerSpec? spec, string? claudeConfigFolder = null)
    {
        var results = new List<ConnectionCheckResult>();
        foreach (var target in targets.Where(target => Directory.Exists(target.InstallProbe)))
        {
            if (McpClientLocator.IsNetworkClaudeCode(target, claudeConfigFolder))
            {
                results.Add(new(target.DisplayName, ConnectionCheckLevel.Warning, Loc.T("CLAUDE_CONFIG_DIR is a network folder, so the settings were not read; run claude mcp list to check them.")));
                continue;
            }
            try
            {
                var text = File.Exists(target.ConfigPath) ? McpClientConfigurator.Read(target.ConfigPath).Text : string.Empty;
                results.Add(Client(target, text, spec));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                results.Add(new(target.DisplayName, ConnectionCheckLevel.Problem, Loc.T("The configuration cannot be read; check its permissions.")));
            }
            catch (McpConfigException exception)
            {
                results.Add(new(target.DisplayName, ConnectionCheckLevel.Problem, Loc.Message(exception.Message)));
            }
        }
        return results;
    }

    public static ConnectionCheckResult Client(McpClientTarget target, string text, McpServerSpec? spec)
    {
        var status = (target.Format, spec) switch
        {
            (McpConfigFormat.Toml, null) => TomlConfigEditor.Inspect(target, text),
            (McpConfigFormat.Toml, _) => TomlConfigEditor.CheckSettings(target, text, spec),
            (_, null) => JsonConfigEditor.Inspect(target, text),
            _ => JsonConfigEditor.CheckSettings(target, text, spec)
        };
        // The row of an app compares only the command, so its button is offered only for another command.
        var sameCommand = spec is not null && (target.Format == McpConfigFormat.Toml
            ? TomlConfigEditor.Inspect(target, text, spec) : JsonConfigEditor.Inspect(target, text, spec)).State == McpClientState.Configured;
        return status.State switch
        {
            McpClientState.Configured when spec is null => new(target.DisplayName, ConnectionCheckLevel.Warning, Loc.T("Reinstall the missing bundled server before comparing this entry.")),
            McpClientState.Configured => new(target.DisplayName, ConnectionCheckLevel.Ok, Loc.T("The configuration parses and its server, local host and redaction settings match.")),
            McpClientState.NotConfigured => new(target.DisplayName, ConnectionCheckLevel.NotConnected, Loc.T("Choose Connect if you want to use this app.")),
            McpClientState.Unreadable => new(target.DisplayName, ConnectionCheckLevel.Problem, Loc.T("The configuration cannot be parsed safely; fix it manually before connecting.")),
            McpClientState.RemoteServer => new(target.DisplayName, ConnectionCheckLevel.Warning, Loc.T("Connected to a remote server. This check covers only this computer.")),
            _ when sameCommand => new(target.DisplayName, ConnectionCheckLevel.Warning, Loc.T("Some settings of this entry are different. To check them, open the ⋯ menu of the app and choose Open settings file.")),
            _ => new(target.DisplayName, ConnectionCheckLevel.Warning, Loc.T("The entry uses other Model MCP settings. Check it before you choose Update connection."))
        };
    }

    public static bool VersionsMatch(string expected, string actual) =>
        string.Equals(expected.Split('+')[0], actual.Split('+')[0], StringComparison.Ordinal);

    public static XElement ParseResponse(string text)
    {
        using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(text), XmlDictionaryReaderQuotas.Max);
        return XElement.Load(reader);
    }

    public static ConnectionCheckResult ServerStarted(string expectedVersion, string initializeResponse, string toolsResponse)
    {
        var initialize = ParseResponse(initializeResponse);
        var tools = ParseResponse(toolsResponse);
        var version = initialize.Element("result")?.Element("serverInfo")?.Element("version")?.Value;
        if (initialize.Element("id")?.Value != "1" || version is null || !VersionsMatch(expectedVersion, version))
            return new(Loc.T("Server starts"), ConnectionCheckLevel.Problem, Loc.T("The server version does not match this add-in; reinstall the matching release."));
        if (tools.Element("id")?.Value != "2" || tools.Element("result")?.Element("tools")?.Elements().Any() != true)
            return new(Loc.T("Server starts"), ConnectionCheckLevel.Problem, Loc.T("The server did not advertise tools; reinstall Model MCP."));
        return new(Loc.T("Server starts"), ConnectionCheckLevel.Ok, Loc.T("The server starts and offers its tools."));
    }
}
