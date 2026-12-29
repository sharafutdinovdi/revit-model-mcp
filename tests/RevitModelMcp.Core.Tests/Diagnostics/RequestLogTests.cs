using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Diagnostics;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Diagnostics;

public sealed class RequestLogTests
{
    private const string Id = "9f31c2d47a5b4e6f8a90b1c2d3e4f506";

    /// <summary>The log of one short session, as a person reads it.</summary>
    [Test]
    public async Task Session_ReadsAsOneStory()
    {
        var read = new RequestRun(Id, "query-elements", "Claude", "Tower A", 412, 35);
        var failed = new RequestRun("b7", "create-sheets", "Claude", "Tower A", 88, 12);
        string[] lines =
        [
            RequestLog.Ready(RequestLog.Changes(new ReadOnlyLockState()), "ask", pipe: true, file: true, "off", redactPaths: false),
            RequestLog.Received(Id, "query-elements", "Claude", JobOrigin.Pipe, waitsForApproval: false),
            RequestLog.Finished(read, RequestResult.Read(Json(CommandResponse<object>.Ok("query-elements", new object(), 1)), false)).Text,
            RequestLog.Received("b7", "create-sheets", "Claude", JobOrigin.Pipe, waitsForApproval: false),
            RequestLog.Finished(failed, RequestResult.Read(Json(CommandResponse<object>.Fail("create-sheets", "Title block 'A9' is not loaded.", 1)), false)).Text,
            RequestLog.ReadOnlyChanged(new ReadOnlyLockState { IsLocked = true, LockedBy = "ribbon" }),
            RequestLog.Refused("c8", "delete", "Claude", JobOrigin.Http, "Read-only is on."),
            RequestLog.WaitsForDialog("d9", "TaskDialog_Unresolved_References"),
            RequestLog.Unfinished("d9", "sync-document", "Claude", JobState.Running)
        ];

        await Assert.That(string.Join("\n", lines)).IsEqualTo(
            """
            Model MCP is ready. Changes: allowed. C# code: ask. Connections: pipe on, file on, HTTP off. Path redaction: off.
            Request 9f31c2d47a5b4e6f8a90b1c2d3e4f506 received: query-elements from Claude over pipe.
            Request 9f31c2d47a5b4e6f8a90b1c2d3e4f506 done: query-elements from Claude, model 'Tower A', 412 ms (waited 35 ms).
            Request b7 received: create-sheets from Claude over pipe.
            Request b7 failed: create-sheets from Claude, model 'Tower A', 88 ms (waited 12 ms). Reason: Title block 'A9' is not loaded.
            Read-only turned on (set by ribbon).
            Request c8 refused: delete from Claude over HTTP. Reason: Read-only is on.
            Request d9: Revit shows a dialog (TaskDialog_Unresolved_References). The work waits until the dialog is closed in Revit.
            Request d9 was not finished when Revit closed: sync-document from Claude (running).
            """.ReplaceLineEndings("\n"));
    }

    [Test]
    [Arguments("{\"success\":false,\"error\":\"approval_expired\",\"message\":\"Approval in Revit expired.\"}", "Approval in Revit expired.")]
    [Arguments("{\"success\":false,\"error\":\"The wall is pinned.\",\"message\":\"Failed\"}", "The wall is pinned.")]
    [Arguments("{\"success\":false,\"data\":{\"message\":\"inner\"},\"message\":\"outer\"}", "outer")]
    [Arguments("{\"success\":false,\"message\":{\"text\":\"object\"}}", null)]
    [Arguments("{\"success\":true,\"message\":\"note\"}", null)]
    public async Task Read_TakesTheReasonThatExplainsTheFailure(string json, string? reason)
    {
        await Assert.That(RequestResult.Read(json, containsCode: false).Reason).IsEqualTo(reason);
    }

    [Test]
    [Arguments("{\"success\":false,\"partial\":true,\"message\":\"Stopped at 10 of 20.\"}", false, "done in part")]
    [Arguments("{\"success\":false,\"partial\":false}", true, "Reason: not given.")]
    [Arguments("not json", true, "failed")]
    public async Task Finished_ShowsPartialAndMissingResults(string json, bool isProblem, string text)
    {
        var line = RequestLog.Finished(new RequestRun(Id, "views", "", null, 1, 0), RequestResult.Read(json, containsCode: false));

        await Assert.That(line.IsProblem).IsEqualTo(isProblem);
        await Assert.That(line.Text).Contains(text);
        await Assert.That(line.Text).Contains("from an unknown app");
    }

    [Test]
    public async Task Finished_ScriptTextStaysOutOfTheLog()
    {
        var compile = CommandResponse<ActionResultData>.Fail("execute-code", "CompilationException: 'secretName' does not exist", 1);
        var thrown = CommandResponse<ActionResultData>.Fail("execute-code", "The client password is 1234", 1);
        var run = new RequestRun(Id, "execute-code", "Claude", null, 1, 0);

        var compileLine = RequestLog.Finished(run, RequestResult.Read(Json(compile), containsCode: true)).Text;
        var thrownLine = RequestLog.Finished(run, RequestResult.From(thrown, containsCode: true)).Text;

        await Assert.That(compileLine).Contains("The request failed (CompilationException).");
        await Assert.That(compileLine + thrownLine).DoesNotContain("secretName");
        await Assert.That(thrownLine).DoesNotContain("password");
        await Assert.That(thrownLine).EndsWith("Reason: The request failed. See the answer in the AI app or in Revit.");
    }

    [Test]
    public async Task Finished_SaysThatAPreviewChangedNothing()
    {
        var run = new RequestRun(Id, "delete", "Claude", "Tower A", 5, 0);

        var waiting = RequestResult.Read("{\"success\":true,\"data\":{\"needsConfirmation\":true}}", false) with { Preview = true };
        var quoted = RequestResult.Read("{\"success\":true,\"data\":{\"result\":{\"needsConfirmation\":true}}}", false);

        await Assert.That(RequestLog.Finished(run, waiting).Text).EndsWith("Nothing changed yet: the AI app must confirm it first.");
        await Assert.That(RequestLog.Finished(run, quoted with { Preview = true }).Text).EndsWith("It was a preview: nothing changed.");
        await Assert.That(RequestLog.Finished(run, quoted).Text).EndsWith("(waited 0 ms).");
    }

    [Test]
    public async Task Submit_MarksOnlyARepeatedJob()
    {
        var scheduler = new JobScheduler();

        var first = scheduler.Submit("a", "client", "Claude", "delete", "{}");
        var second = scheduler.Submit("a", "client", "Claude", "delete", "{}", retry: true);

        await Assert.That(first.IsRepeat).IsFalse();
        await Assert.That(second.Job).IsNotNull();
        await Assert.That(second.IsRepeat).IsTrue();
    }

    [Test]
    public async Task RefusalReason_BrokenJsonDoesNotShowItsValues()
    {
        var broken = ControlJobParser.Parse("{\"command\":\"views\",\"targetProcessId\":\"secret value\"}");
        var unknown = ControlJobParser.Parse("{\"command\":\"no-such-command\"}");

        await Assert.That(RequestLog.RefusalReason(broken, broken.Error!)).IsEqualTo("The job JSON is not valid.");
        await Assert.That(RequestLog.RefusalReason(unknown, unknown.Error!)).IsEqualTo(unknown.Error);
    }

    private static string Json<T>(CommandResponse<T> response) => CommandResponseJsonSerializer.Serialize(response);
}
