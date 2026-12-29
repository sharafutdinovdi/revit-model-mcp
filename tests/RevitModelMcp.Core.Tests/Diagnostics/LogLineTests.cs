using RevitModelMcp.Core.Diagnostics;

namespace RevitModelMcp.Core.Tests.Diagnostics;

public sealed class LogLineTests
{
    private static readonly DateTimeOffset Time = new(2026, 12, 24, 14, 3, 7, 215, TimeSpan.FromHours(2));

    [Test]
    public async Task Format_StartsWithTimeAndNamesRevitAndProcess()
    {
        var line = LogLine.Format(Time, "INF", LogLine.Prefix("2026", 13472), "Model MCP stopped.", redactPaths: false);

        await Assert.That(line).IsEqualTo("2026-12-24 14:03:07.215 +02:00 [INF] R26 pid 13472 | Model MCP stopped.");
    }

    [Test]
    [Arguments("a\r\n2026-12-24 00:00:00.000 +02:00 [ERR] pid 1 | forged")]
    [Arguments("a\u2028b\u2029c\u0085d\u000be")]
    public async Task Format_TextOfACallerCannotStartANewLine(string message)
    {
        var line = LogLine.Format(Time, "INF", "pid 1", message, redactPaths: false);

        await Assert.That(line.Any(character => char.IsControl(character) || character is '\u2028' or '\u2029')).IsFalse();
    }

    [Test]
    [Arguments(@"Cannot open C:\Clients\Secret\Tower.rvt.", "Cannot open Tower.rvt.")]
    [Arguments(@"Cannot open 'C:\Clients\Smith, Jones; Co\Tower.rvt'.", "Cannot open 'Tower.rvt'.")]
    [Arguments(@"Cannot open C:\O'Brien\Secret\Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"Copy C:\Secret\A.rvt to D:\Private\B.rvt", "Copy A.rvt to B.rvt")]
    [Arguments(@"Copy \\server\Secret\A.rvt to \\other\Private\B.rvt", "Copy A.rvt to B.rvt")]
    [Arguments(@"Copy \\server\Secret\A.rvt to \\other\Private\Folder\B.rvt", "Copy A.rvt to B.rvt")]
    [Arguments("Open RSN://server/Secret/A.rvt", "Open A.rvt")]
    [Arguments(@"Open \\?\C:\Secret\A.rvt", "Open A.rvt")]
    [Arguments("{\"file\":\"C:\\\\Secret\\\\A.rvt\"}", "{\"file\":\"A.rvt\"}")]
    [Arguments("C:/Secret/A.rvt", "A.rvt")]
    [Arguments("Document '//server/Client/Tower.rvt' is not open.", "Document 'Tower.rvt' is not open.")]
    [Arguments("Copy //server/Client/A.rvt to //other/Client/B.rvt", "Copy A.rvt to B.rvt")]
    [Arguments("Open Autodesk Docs://Client/Model.rvt", "Open Model.rvt")]
    [Arguments("Open BIM 360://Client/Model.rvt", "Open Model.rvt")]
    [Arguments("Open file:///C:/Secret/A.rvt", "Open A.rvt")]
    [Arguments("HTTP is on at http://127.0.0.1:8765/.", "HTTP is on at http://127.0.0.1:8765/.")]
    public async Task Format_WithRedactionLeavesOnlyFileNames(string message, string expected)
    {
        var line = LogLine.Format(Time, "WRN", "pid 1", message, redactPaths: true);

        await Assert.That(line).EndsWith("| " + expected);
    }

    [Test]
    public async Task Format_LongTextDoesNotKeepPartOfAHiddenFolder()
    {
        var message = new string('x', 1995) + @" C:\Clients\Secret\Tower.rvt";

        var line = LogLine.Format(Time, "WRN", "pid 1", message, redactPaths: true);

        await Assert.That(line).DoesNotContain("Cli");
        await Assert.That(line).EndsWith("...");
    }

    [Test]
    public async Task FormatDetails_IndentsEveryLineAndHidesFolders()
    {
        var exception = new InvalidOperationException("Cannot read C:\\Secret\\A.rvt\nsecond line");

        var lines = LogLine.FormatDetails(Time, "pid 1", exception, redactPaths: true).Split(Environment.NewLine);

        await Assert.That(lines[0]).EndsWith("[DBG] pid 1 | Details of the line above:");
        await Assert.That(lines.Skip(1).All(line => line.StartsWith("    ", StringComparison.Ordinal))).IsTrue();
        await Assert.That(string.Concat(lines)).DoesNotContain("Secret");
    }
}
