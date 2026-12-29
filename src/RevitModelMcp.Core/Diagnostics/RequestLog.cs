using System.Text.RegularExpressions;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Diagnostics;

/// <summary>Who asked for what, in which model, and how long it took.</summary>
internal sealed record RequestRun(string? Id, string Command, string Client, string? Model, long ElapsedMs, long WaitedMs);

/// <summary>How a request ended. The reason never holds script text.</summary>
internal sealed record RequestResult(bool Success, bool Partial, string? Reason)
{
    /// <summary>True when nothing happened yet and the AI app must confirm the action first.</summary>
    public bool NeedsConfirmation { get; init; }

    /// <summary>True when the request only previewed the change.</summary>
    public bool Preview { get; init; }

    public static RequestResult Read(string response, bool containsCode)
    {
        if (!ResultEnvelope.TryRead(response, out var success, out var partial, out var reason, out var needsConfirmation))
            return new(false, false, "The answer could not be read.");
        return new(success, partial, SafeReason(reason, containsCode))
        {
            NeedsConfirmation = success && needsConfirmation
        };
    }

    public static RequestResult From<T>(CommandResponse<T> response, bool containsCode) =>
        new(response.Success, response.Partial, SafeReason(ResultEnvelope.ChooseReason(response.Error, response.Message), containsCode));

    private static string? SafeReason(string? reason, bool containsCode)
    {
        if (!containsCode || reason is null) return reason;
        var type = Regex.Match(reason, @"\A(?:\w+\.)*(\w+Exception)\b");
        return type.Success
            ? $"The request failed ({type.Groups[1].Value}). See the answer in the AI app or in Revit."
            : "The request failed. See the answer in the AI app or in Revit.";
    }
}

/// <summary>The log texts of one request. Each text starts with the request id, so one search shows the whole story.</summary>
internal static class RequestLog
{
    private const int MaximumNameLength = 80;

    public static string Received(string id, string command, string client, JobOrigin origin, bool waitsForApproval) =>
        $"Request {id} received: {From(command, client)} over {Transport(origin)}." +
        (waitsForApproval ? " It waits for approval in Revit." : string.Empty);

    public static string Refused(string? id, string command, string client, JobOrigin origin, string reason) =>
        $"{Subject(id)} refused: {From(command, client)} over {Transport(origin)}. Reason: {reason}";

    /// <summary>The error of a JSON reader can quote a value from the request, so the log gets a fixed text.</summary>
    public static string RefusalReason(ControlJobParseResult job, string reason) =>
        job.Cause is null ? reason : "The job JSON is not valid.";

    /// <summary>The one result line of a request. IsProblem is true for a failure.</summary>
    public static (bool IsProblem, string Text) Finished(RequestRun run, RequestResult result)
    {
        var state = result.Success ? "done" : result.Partial ? "done in part" : "failed";
        var model = string.IsNullOrEmpty(run.Model) ? string.Empty : $", model '{run.Model}'";
        var text = $"{Subject(run.Id)} {state}: {From(run.Command, run.Client)}{model}, {run.ElapsedMs} ms (waited {run.WaitedMs} ms).";
        if (result.NeedsConfirmation) text += " Nothing changed yet: the AI app must confirm it first.";
        else if (result is { Success: true, Preview: true }) text += " It was a preview: nothing changed.";
        if (!result.Success) text += $" Reason: {(string.IsNullOrWhiteSpace(result.Reason) ? "not given." : result.Reason)}";
        return (!result.Success && !result.Partial, text);
    }

    public static string Cancelled(string id, string command, string client) =>
        $"Request {id} cancelled before it started: {From(command, client)}.";

    public static string StopRequested(string id, string command) =>
        $"Request {id}: stop requested for the running {Short(command)}.";

    public static string Unfinished(string id, string command, string client, JobState state) =>
        $"Request {id} was not finished when Revit closed: {From(command, client)} (" + state switch
        {
            JobState.Running => "running",
            JobState.WaitingApproval => "waiting for approval",
            _ => "queued"
        } + ").";

    public static string WaitsForDialog(string? id, string? dialogId) =>
        About(id, $"Revit shows a dialog{(string.IsNullOrWhiteSpace(dialogId) ? string.Empty : $" ({Short(dialogId!)})")}. The work waits until the dialog is closed in Revit.");

    public static string ToolRun(string? id, string name, string revision, IEnumerable<string> inputNames, bool fromRibbon)
    {
        var inputs = string.Join(", ", inputNames);
        return About(id, $"Saved tool {name}, revision {(revision.Length > 12 ? revision[..12] : revision)}, " +
            $"inputs: {(inputs.Length == 0 ? "none" : inputs)}, started from {(fromRibbon ? "the ribbon" : "the AI app")}.");
    }

    public static string UnexpectedError(string? id, string command) => About(id, $"Unexpected error in {Short(command)}.");

    /// <summary>A sentence about one request. Without an id only the sentence stays.</summary>
    public static string About(string? id, string sentence) =>
        string.IsNullOrWhiteSpace(id) ? sentence : $"Request {Short(id!)}: {sentence}";

    public static string Ready(string changes, string code, bool pipe, bool file, string http, bool redactPaths) =>
        $"Model MCP is ready. Changes: {changes}. C# code: {code}. " +
        $"Connections: pipe {Switch(pipe)}, file {Switch(file)}, HTTP {http}. Path redaction: {Switch(redactPaths)}.";

    public static string ReadOnlyChanged(ReadOnlyLockState state) =>
        state.IsLocked ? $"Read-only turned on (set by {SetBy(state)})." : "Read-only turned off.";

    public static string Changes(ReadOnlyLockState state) => state.IsLocked ? $"read-only (set by {SetBy(state)})" : "allowed";

    private static string SetBy(ReadOnlyLockState state) => state.Source == "user" ? state.LockedBy ?? "file" : state.Source;

    private static string Switch(bool on) => on ? "on" : "off";

    private static string Subject(string? id) => string.IsNullOrWhiteSpace(id) ? "Request without an id" : $"Request {Short(id!)}";

    private static string From(string command, string client) =>
        $"{Short(command)} from {(string.IsNullOrWhiteSpace(client) ? "an unknown app" : Short(client))}";

    private static string Transport(JobOrigin origin) => origin switch
    {
        JobOrigin.Pipe => "pipe",
        JobOrigin.File => "file",
        JobOrigin.Http => "HTTP",
        _ => "the ribbon"
    };

    private static string Short(string text) => text.Length > MaximumNameLength ? text[..MaximumNameLength] + "..." : text;
}
