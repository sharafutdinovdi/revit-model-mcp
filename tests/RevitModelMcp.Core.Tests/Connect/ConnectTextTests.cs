using RevitModelMcp.Connect;
using RevitModelMcp.Core.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class ConnectTextTests
{
    [Test]
    public async Task IntroIsOneShortSentenceWithoutDashes()
    {
        foreach (var spec in new[] { McpServerSpec.Uvx, McpServerSpec.ForExecutable(@"C:\Model MCP\server.exe") })
        {
            var intro = ConnectText.Intro(spec);
            await Assert.That(intro.Contains('\n')).IsFalse();
            await Assert.That(intro.Length <= 100).IsTrue();
            await Assert.That(intro.Contains('\u2014') || intro.Contains('\u2013')).IsFalse();
        }
    }

    [Test]
    public async Task DetailsNameTheServerAndTheBackup()
    {
        var spec = McpServerSpec.ForExecutable(@"C:\Model MCP\server.exe");
        var details = ConnectText.Details(spec);
        await Assert.That(details).Contains(spec.Display);
        await Assert.That(details).Contains("backed up");
        await Assert.That(details.Contains('\u2014') || details.Contains('\u2013')).IsFalse();
    }

    [Test]
    [Arguments(McpClientState.NotInstalled, "Not installed")]
    [Arguments(McpClientState.NotConfigured, "Installed")]
    [Arguments(McpClientState.Configured, "Connected")]
    public async Task ClaudeCodeStateNamesWhatIsKnown(McpClientState state, string expected) =>
        await Assert.That(ConnectText.ClaudeCodeState(state)).IsEqualTo(expected);

    [Test]
    public async Task EveryStateHasALabel()
    {
        foreach (var state in Enum.GetValues<McpClientState>())
            await Assert.That(string.IsNullOrWhiteSpace(ConnectText.State(state))).IsFalse();
    }
}
