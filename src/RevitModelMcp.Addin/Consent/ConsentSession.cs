using System.Diagnostics;
using System.IO;
using System.Windows;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitModelMcp.Activity;
using RevitModelMcp.Capture;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Policy;
using RevitModelMcp.Core.Serialization;
using RevitModelMcp.Core.Updates;
using RevitModelMcp.Output;
using RevitModelMcp.Policy;

namespace RevitModelMcp.Consent;

internal sealed class ConsentSession
{
    private readonly CodeConsent _grants = new();
    private readonly HashSet<string> _ribbonBindings = new(StringComparer.Ordinal);
    private ConsentWindow? _window;
    private bool _stopping;
    private volatile int _generation;
    private volatile bool _enabled;
    [ThreadStatic] internal static ConsentSession? Current;
    [ThreadStatic] internal static ScheduledJob? CurrentJob;
    [ThreadStatic] internal static JobOrigin? CurrentOrigin;
    [ThreadStatic] internal static string? CurrentInputs;
    [ThreadStatic] internal static string? CurrentRibbonBinding;
    [ThreadStatic] internal static bool CurrentRequiresNative;
    private static volatile ConsentSession? _active;

    internal ConsentSession() => _active = this;
    internal static int Generation => _active?._generation ?? 0;
    internal bool Enabled => _enabled;
    internal static bool IsBatchWorker => Environment.GetEnvironmentVariable("REVIT_MCP_BATCH_WORKER") == "1";
    internal static CodeConsentMode Mode => CodeConsent.Mode(PolicyProvider.Channel, PolicyProvider.Current, _active?.Enabled == true);

    internal static Dictionary<string, string> Summary()
    {
        var summary = PolicyProvider.Summary();
        if (Mode == CodeConsentMode.Ask)
        {
            summary["executeCode"] = "ask";
            summary["executeCodeSource"] = "session";
        }
        return summary;
    }

    internal static string? Refusal(string command, bool containsCode = false)
    {
        var policy = PolicyProvider.Current;
        if (policy.Refusal(command) is string refusal) return refusal;
        if (!containsCode && command is not ("execute-code" or "run-tool" or "save-tool")) return null;
        if (policy.Refusal("execute-code") is string codeRefusal) return codeRefusal;
        return Mode != CodeConsentMode.Off ? null : policy.CodeStepRefusal() ?? CodeConsent.SwitchOff;
    }

    internal static bool ContainsCode(ControlJobParseResult parsed) => parsed.Command is "execute-code" or "run-tool" or "save-tool" ||
        parsed.Command == "process-models" && parsed.Action?.ProcessModels?.Code is not null;

    internal static string? EntryRefusal(ControlJobParseResult parsed, JobOrigin origin)
    {
        ActionCommandExecutor.ReadOnlyLock.Refresh();
        if (parsed.Error is not null) return parsed.Error;
        if (parsed.ClientName.Trim().Equals("ribbon", StringComparison.OrdinalIgnoreCase) ||
            parsed.ClientName.Trim().Equals("import", StringComparison.OrdinalIgnoreCase)) return Loc.Source("The client name is reserved by Model MCP.");
        if (ReadOnlyGatePolicy.RefusesSubmission(parsed.Command) && ActionCommandExecutor.ReadOnlyMode)
            return PolicyProvider.ReadOnlyMessage;
        var code = ContainsCode(parsed);
        if (code && IsBatchWorker) return PolicyProvider.ReadOnlyMessage;
        return Refusal(parsed.Command, code) ?? (code && Mode == CodeConsentMode.Ask
            ? CodeConsent.AskRefusal(parsed.Command, origin, IsBatchWorker) : null);
    }

    internal string? SwitchRefusal()
    {
        var policy = PolicyProvider.Current;
        if (PolicyProvider.Channel != UpdateChannel.Store) return Loc.Source("This switch applies to the Store distribution.");
        if (IsBatchWorker) return PolicyProvider.ReadOnlyMessage;
        if (policy.Unreadable || policy.ExecuteCode is not null)
            return policy.CodeStepRefusal() ?? Loc.Source("Code execution is managed by the administrator's ExecuteCode policy.");
        return policy.Refusal("execute-code");
    }

    internal void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
        {
            unchecked { _generation++; }
            _grants.Clear();
            _ribbonBindings.Clear();
        }
        ActivityRecorder.RecordSystemNotice(enabled
            ? Loc.Source("Code turned on for this Revit session.")
            : Loc.Source("Code turned off for this Revit session."));
    }

    internal void Stop()
    {
        _stopping = true;
        _enabled = false;
        _grants.Clear();
        _ribbonBindings.Clear();
        _window?.Close();
        if (ReferenceEquals(_active, this)) _active = null;
    }

    internal void Forget(string jobId) => _grants.Forget(jobId);
    internal bool HasGrant(string jobId) => _grants.Has(jobId);

    internal void Pump(UIApplication application, JobScheduler scheduler, Func<ScheduledJob, string?> refusal,
        Func<ScheduledJob, ConsentReview?> prepare, Action<ScheduledJob, string, string> end, Action wake, Action? poll, string? requested)
    {
        if (_stopping) return;
        var pending = scheduler.ActiveJobs().Where(job => job.State == JobState.WaitingApproval)
            .OrderBy(job => job.JobId != requested);
        if (_window is not null) return;
        foreach (var job in pending)
        {
            var deadline = job.SubmittedUtc + CodeConsent.Lifetime;
            if (refusal(job) is string denied) { end(job, "denied_in_revit", denied); continue; }
            if (deadline <= DateTimeOffset.UtcNow) { end(job, "approval_expired", Loc.Source("Approval in Revit expired. Nothing ran.")); continue; }
            ConsentReview? review;
            try { review = prepare(job); }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException)
            {
                end(job, "approval_refused", exception.Message);
                continue;
            }
            if (review is null) continue;
            _window = new ConsentWindow(review, deadline, application.MainWindowHandle, poll: poll);
            ActivityPaneAutoShow.EnsureShown();
            Audit(Loc.Source("Code review: {0}; client {1}; request {2}; waiting for approval; binding {3}.",
                job.Command, job.ClientName, job.JobId, review.Binding[..12]));
            var window = _window;
            window.Closed += (_, _) =>
            {
                _window = null;
                if (_stopping || scheduler.Status(job.JobId)?.State != JobState.WaitingApproval) return;
                var changedGate = refusal(job);
                if (window.Approved && changedGate is null && _grants.Approve(job.JobId, review.Binding, deadline))
                {
                    if (scheduler.Approve(job.JobId))
                        Audit(Loc.Source("Code review: {0}; client {1}; request {2}; approved; binding {3}.",
                            job.Command, job.ClientName, job.JobId, review.Binding[..12]));
                    else _grants.Forget(job.JobId);
                }
                else
                {
                    var expired = window.Expired || DateTimeOffset.UtcNow >= deadline;
                    var outcome = expired ? "approval_expired" : "denied_in_revit";
                    Audit(Loc.Source("Code review: {0}; client {1}; request {2}; {3}; binding {4}.",
                        job.Command, job.ClientName, job.JobId, outcome, review.Binding[..12]));
                    end(job, outcome, changedGate ?? (expired
                        ? Loc.Source("Approval in Revit expired. Nothing ran.")
                        : Loc.Source("Approval was denied in Revit. Nothing ran.")));
                }
                wake();
            };
            window.Show();
            window.Activate();
            return;
        }
    }

    private static void Audit(string message) => ActivityRecorder.RecordSystemNotice(message);

    internal void DismissWindow() => _window?.Close();
    internal void ActivateWindow() => _window?.Activate();

    internal static Document? ResolveTarget(UIApplication application, string? reference)
    {
        if (reference is null) return application.ActiveUIDocument?.Document;
        var matches = application.Application.Documents.Cast<Document>().Where(document => document.IsValidObject &&
            JobTargetMatcher.MatchesDocument(document.Title, document.PathName, reference, ReadCommandReader.DocumentId(document))).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException(Loc.Source("The selected target document is no longer open or is ambiguous."));
        return matches[0];
    }

    internal static CodeConsentBinding Binding(string command, ActionJobContract action, Document? document, string? inputs = null) =>
        new(command, action.Code ?? "", action.ToolArgs, action.TransactionMode, action.DryRun, action.MaxSeconds,
            document is null ? "none" : ReadCommandReader.DocumentId(document), action.ToolName, action.ToolRevision,
            action.ToolName is null ? null : ExecutionBinding(action), inputs, action.Profile);

    internal static string? ExecutionRefusal(string command, JobOrigin origin)
    {
        ActionCommandExecutor.ReadOnlyLock.Refresh();
        if (ActionCommandExecutor.ReadOnlyMode || IsBatchWorker) return PolicyProvider.ReadOnlyMessage;
        return Refusal(command, containsCode: true) ?? (Mode == CodeConsentMode.Ask ? CodeConsent.AskRefusal(command, origin, IsBatchWorker) : null);
    }

    internal static void RequireExecutionAdmission(string command, bool ribbon)
    {
        var origin = ribbon ? JobOrigin.Ribbon : CurrentOrigin ?? JobOrigin.Http;
        if (ExecutionRefusal(command, origin) is string refusal) throw new InvalidOperationException(refusal);
        if (ribbon) return;
        var native = Mode == CodeConsentMode.Ask;
        if (CurrentRequiresNative && !native)
            throw new InvalidOperationException(Loc.Source("The execution policy changed after approval. Request a fresh review."));
        if (native && (CurrentJob is null || Current?.HasGrant(CurrentJob.JobId) != true))
            throw new InvalidOperationException(CodeConsent.ClickRequired);
    }

    internal static void RequireExecution(string command, ActionJobContract action, Document? document, bool ribbon)
    {
        var origin = ribbon ? JobOrigin.Ribbon : CurrentOrigin ?? JobOrigin.Http;
        var refusal = ExecutionRefusal(command, origin);
        if (refusal is not null) throw new InvalidOperationException(refusal);
        CodeSource.ValidateDisplayText(action.Code ?? "");
        var cancelled = ResponseDelivery.CancellationRequested?.Invoke() == true;
        if (cancelled) throw new OperationCanceledException(Loc.Source("Job cancelled before execution."));
        RequireExecutionAdmission(command, ribbon);
        if (ribbon)
        {
            var binding = RibbonBinding(ExecutionBinding(action), action.TransactionMode, CurrentRibbonBinding);
            if (_active?._ribbonBindings.Contains(binding) != true) throw new InvalidOperationException(CodeConsent.ClickRequired);
            return;
        }
        if (Mode != CodeConsentMode.Ask) return;
        Consume(Binding(command, action, document, CurrentInputs).Fingerprint(), document is null || document.IsValidObject);
    }

    internal static void Consume(string binding, bool targetOpen = true)
    {
        if (Current is null || CurrentJob is null || !Current._grants.Consume(CurrentJob.JobId, binding, Mode,
                ActionCommandExecutor.ReadOnlyMode, ResponseDelivery.CancellationRequested?.Invoke() == true, targetOpen))
            throw new InvalidOperationException(CodeConsent.ClickRequired);
    }

    internal static void MovePreparedGrant(string binding, DateTimeOffset deadline)
    {
        if (Mode != CodeConsentMode.Ask || Current is null || CurrentJob is null ||
            !Current._grants.Approve(CurrentJob.JobId, binding, deadline))
            throw new InvalidOperationException(CodeConsent.ClickRequired);
        CurrentRequiresNative = true;
    }

    internal static string ExecutionBinding(ToolDefinition tool, string transaction) => tool.ExecutionApprovalBinding(transaction);

    internal static string ExecutionBinding(ActionJobContract action) => action.ToolApprovalBinding ?? "";

    private static string RibbonBinding(string? definition, string transaction, string? inputs) =>
        new CodeConsentBinding("run-tool", "", "", transaction, false, null, "", Definition: definition, Inputs: inputs).Fingerprint();

    internal static bool ApproveRibbon(ToolDefinition tool, ToolPresentation presentation, string documentTitle,
        string? inputs, Window? owner, IntPtr handle)
    {
        if (_active is null) return false;
        var binding = RibbonBinding(ExecutionBinding(tool, presentation.TransactionMode), presentation.TransactionMode, inputs);
        if (_active._ribbonBindings.Contains(binding)) return true;
        CodeSource.ValidateDisplayText(tool.Code);
        var facts = new List<ConsentFact>
        {
            new(Loc.T("Tool ID"), tool.Name),
            new(Loc.T("Version ID"), tool.Revision),
            new(Loc.F("Transaction: {0}", presentation.TransactionMode)),
            // One approval covers both buttons of the form.
            tool.Mode == "read" ? CodeReviews.UndoFact(keepsChanges: false) : new(Loc.T("Run keeps the changes, and Undo in Revit takes them back in one step. Preview does not keep them. This covers only models that were open before the run."))
        };
        if (tool.Pack is not null)
        {
            facts.Add(CodeReviews.PackFact(tool.Pack.Name, tool.Pack.Version));
            facts.AddRange(CodeReviews.PublisherFacts(tool.Pack.Publisher, pinned: false));
        }
        if (inputs is not null) facts.Add(new(Loc.T("Input SHA-256 digests:"), DisplayText.Block(inputs), IsBlock: true));
        // An approval with input files covers these exact files, so other files need a new one.
        var review = new ConsentReview(Loc.F("Run {0}", DisplayText.Line(presentation.Label, DisplayText.NameLength)), DisplayText.Line(documentTitle),
            facts, tool.Code, Loc.T("Approve and run"), binding)
        { Remembered = inputs is null };
        var window = new ConsentWindow(review, DateTimeOffset.UtcNow + CodeConsent.Lifetime, handle, owner);
        window.ShowDialog();
        if (!window.Approved || ExecutionRefusal("run-tool", JobOrigin.Ribbon) is not null) return false;
        _active._ribbonBindings.Add(binding);
        return true;
    }

    internal static string InputBinding(IReadOnlyDictionary<string, string> hashes) =>
        string.Join("\n", hashes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}: {pair.Value}"));

    internal static string Terminal(ScheduledJob job, string status, string message, string? correlationId = null)
    {
        var response = CommandResponse<string>.Fail(job.Command, message, 0, correlationId);
        response.Error = status;
        response.JobId = job.JobId;
        response.Client = new ClientIdentity { Id = job.ClientId, Name = job.ClientName };
        response.Responder.ProcessId = Process.GetCurrentProcess().Id;
        return CommandResponseJsonSerializer.Serialize(response);
    }
}
