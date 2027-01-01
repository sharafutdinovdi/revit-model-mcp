using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitModelMcp.Activity;
using RevitModelMcp.Capture;
using RevitModelMcp.Consent;
using RevitModelMcp.Core.Activity;
using RevitModelMcp.Core.Batch;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Diagnostics;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;
using RevitModelMcp.Output;
using RevitModelMcp.PackCommands;
using RevitModelMcp.Policy;

namespace RevitModelMcp.Control;

internal sealed class ControlChannel
{
    private readonly string _channelDirectory;
    private readonly JobScheduler _scheduler;
    private readonly ControlExecutionDeferral _executionDeferral = new();
    private readonly TabActivityVisuals _tabActivity = new();
    private readonly object _filesSync = new();
    private readonly Dictionary<string, TaskCompletionSource<string>> _httpCompletions = new();
    private IControlSession? _session;
    private ScheduledJob? _current;
    private ControlJobParseResult? _currentJob;
    private string? _currentModel;
    private DateTimeOffset _currentStartedAt;
    private long _currentQueuedMs;
    private string? _httpResponse;
    private readonly Stopwatch _fileProgressWrite = new();
    private DateTimeOffset? _responseDeliveredAt;
    private volatile bool _stopped;
    private readonly HashSet<string> _saveReminderJobs = [];
    private readonly PackBridge _packs = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Started, long QueuedMs,
        Action<UIApplication> Continue)> _packContinuations = new(StringComparer.Ordinal);
    private bool _suspendedPackRun;
    internal ConsentSession Consent { get; } = new();
    internal Action? ConsentRibbonRefresh { get; set; }
    internal Action? RequestExecution { get; set; }
    private string? _visibleApproval;
    private string? _requestedApproval;

    public ControlChannel(string channelDirectory)
    {
        _channelDirectory = channelDirectory;
        _scheduler = new JobScheduler(resultDirectory: Path.Combine(channelDirectory, "jobs"), log: PluginLog.Warn);
    }

    public void ConfigureTabActivity(bool enabled) => _tabActivity.Configure(enabled);

    public JobScheduler Scheduler => _scheduler;
    public bool HasPendingWork => _session is not null || _scheduler.HasPending ||
        (_visibleApproval is null && _scheduler.HasWaitingApproval);
    public bool FileChannelEnabled { get; set; }
    internal bool HasPackRoutes => _packs.Available;

    internal string? AdmissionRefusal(ControlJobParseResult job, JobOrigin origin) =>
        ConsentSession.EntryRefusal(job, origin) ?? (job.Kind == ControlJobKind.Pack ? _packs.Refusal(job, origin) : null);

    private JobSubmission Submit(ControlJobParseResult job, string jobId, string payload, JobOrigin origin)
    {
        var waiting = ConsentSession.Mode == CodeConsentMode.Ask && (ConsentSession.ContainsCode(job) ||
            job.Kind == ControlJobKind.Pack && _packs.NeedsConsent(job, origin));
        var submitted = _scheduler.Submit(jobId, job.ClientId, job.ClientName, job.Command, payload, job.Retry, job.TargetDocument, origin, waiting, job.CorrelationId);
        if (submitted is { Job: not null, IsRepeat: false })
            PluginLog.Info(RequestLog.Received(jobId, job.Command, job.ClientName, origin, waiting));
        return submitted;
    }

    internal static void LogRefused(ControlJobParseResult job, JobOrigin origin, string reason, string? jobId = null) =>
        PluginLog.Warn(RequestLog.Refused(jobId ?? job.JobId, job.Command, job.ClientName, origin, RequestLog.RefusalReason(job, reason)));

    internal JobSubmission SubmitTransport(ControlJobParseResult job, string payload, JobOrigin origin, out Task<string>? completion)
    {
        completion = null;
        lock (_httpCompletions)
        {
            if (_stopped) return new(null, "shutting_down", 0);
            var jobId = string.IsNullOrWhiteSpace(job.JobId) ? Guid.NewGuid().ToString("N") : job.JobId!;
            var submitted = Submit(job, jobId, payload, origin);
            if (submitted.Job is null) return submitted;
            if (_httpCompletions.TryGetValue(jobId, out var existing))
            {
                completion = existing.Task;
                return submitted;
            }
            if (submitted.Job.State is JobState.Done or JobState.Failed or JobState.Cancelled or JobState.Abandoned)
            {
                completion = Task.FromResult(submitted.Job.Result!);
                return submitted;
            }
            var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _httpCompletions.Add(jobId, source);
            completion = source.Task;
            return submitted;
        }
    }

    internal void ReviewWaitingJob(UIApplication application, string jobId)
    {
        if (_scheduler.Status(jobId)?.State != JobState.WaitingApproval) return;
        if (_visibleApproval == jobId)
        {
            Consent.ActivateWindow();
            return;
        }
        _requestedApproval = jobId;
        PumpConsent(application);
    }

    private void PumpConsent(UIApplication application)
    {
        var active = _scheduler.ActiveJobs().Where(job => job.State == JobState.WaitingApproval).ToArray();
        foreach (var job in active)
        {
            if (!File.Exists(Path.Combine(_channelDirectory, "jobs", $"{job.JobId}.cancel"))) continue;
            CancelJob(job.JobId, job.ClientId, false);
        }
        if (_visibleApproval is string current && _scheduler.Status(current)?.State != JobState.WaitingApproval)
        {
            _visibleApproval = null;
            Consent.DismissWindow();
        }
        if (_visibleApproval is not null && (ConsentSession.Mode != CodeConsentMode.Ask || ActionCommandExecutor.ReadOnlyMode))
            Consent.DismissWindow();
        if (_visibleApproval is null)
        {
            Consent.Pump(application, _scheduler,
                job => ConsentSession.Mode != CodeConsentMode.Ask ? Loc.Source("Code approval policy changed. Request a fresh review.") :
                    AdmissionRefusal(ControlJobParser.Parse(job.Payload), _scheduler.Origin(job.JobId) ?? JobOrigin.Http),
                job =>
                {
                    var parsed = ControlJobParser.Parse(job.Payload);
                    if (!MatchesCurrentInstance(application, parsed)) throw new InvalidOperationException(Loc.Source("The target process or document changed."));
                    var review = parsed.Kind == ControlJobKind.Pack
                        ? _packs.PrepareConsent(application, parsed, _scheduler.Origin(job.JobId) ?? JobOrigin.Http)
                        : CodeReviews.Prepare(application, parsed);
                    _visibleApproval = job.JobId;
                    if (_requestedApproval == job.JobId) _requestedApproval = null;
                    return review;
                }, EndApproval, () => { _visibleApproval = null; RequestExecution?.Invoke(); }, RequestExecution, _requestedApproval);
        }
        ConsentRibbonRefresh?.Invoke();
    }

    private void EndApproval(ScheduledJob job, string status, string message)
    {
        var parsed = ControlJobParser.Parse(job.Payload);
        var result = ConsentSession.Terminal(job, status, message, parsed.CorrelationId);
        if (!_scheduler.EndApproval(job.JobId, result)) return;
        PluginLog.Info(RequestLog.About(job.JobId, $"approval ended without a run ({status})."));
        lock (_httpCompletions)
        {
            if (_httpCompletions.Remove(job.JobId, out var completion))
            {
                completion.TrySetResult(result);
                return;
            }
        }
        var path = CommandResponseJsonFile.CreatePath(ChannelDirectory.OutputDirectory, DateTime.Now, job.Command, parsed.CorrelationId);
        CommandResponseJsonFile.WriteContent(path, result);
    }

    internal void OnDialog(object? sender, DialogBoxShowingEventArgs arguments)
    {
        BatchDialogGuard.Run(() =>
        {
            if (DismissSaveReminder(arguments.DialogId, arguments.GetType().Name, arguments.OverrideResult)) return;
            JobDialogScope.Current?.ReportDialog(arguments);
        }, exception => PluginLog.Warn($"A Revit dialog could not be handled ({exception.GetType().Name}). Close it in Revit."));
    }

    internal bool DismissSaveReminder(string? dialogId, string runtimeType, Func<int, bool> overrideResult)
    {
        if (!BatchDialogPolicy.IsSaveReminder(dialogId, runtimeType)) return false;
        var job = _scheduler.ActiveJobs().Where(candidate => candidate.State != JobState.WaitingApproval)
            .OrderBy(candidate => candidate.State == JobState.Running ? 0 : 1).ThenBy(candidate => candidate.Position).FirstOrDefault();
        if (!BatchDialogPolicy.IsSaveReminder(dialogId, runtimeType, job is not null) ||
            !overrideResult((int)TaskDialogResult.Cancel)) return false;
        _saveReminderJobs.Add(job!.JobId);
        PluginLog.Info(RequestLog.About(job.JobId, "the Revit save reminder was closed with Cancel. Nothing was saved."));
        if (_current?.JobId == job.JobId) JobDialogScope.Current?.RecordDismissal();
        return true;
    }

    public void ScanPendingFiles(UIApplication? application = null)
    {
        lock (_filesSync)
        {
            if (_stopped || !FileChannelEnabled) return;
            var directory = _channelDirectory;
            if (!Directory.Exists(directory)) return;
            var files = Directory.GetFiles(directory, "job_*.json").OrderBy(File.GetCreationTimeUtc).ToList();
            foreach (var path in files)
            {
                string content;
                try
                {
                    if (new FileInfo(path).Length > PipeProtocol.MaxMessageBytes)
                    {
                        File.Delete(path);
                        PluginLog.Warn($"Request file {Path.GetFileName(path)} was refused: larger than 1 MB.");
                        continue;
                    }
                    content = File.ReadAllText(path);
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                var parsed = ControlJobParser.Parse(content);
                if (!MatchesFileTarget(parsed, application)) continue;
                var claimedPath = $"{path}.{Guid.NewGuid():N}.claimed";
                try { File.Move(path, claimedPath); }
                catch (IOException) { continue; }
                try
                {
                    if (new FileInfo(claimedPath).Length > PipeProtocol.MaxMessageBytes)
                    {
                        File.Delete(claimedPath);
                        PluginLog.Warn($"Request file {Path.GetFileName(path)} was refused: larger than 1 MB.");
                        continue;
                    }
                    content = File.ReadAllText(claimedPath);
                }
                catch (IOException)
                {
                    File.Move(claimedPath, Path.Combine(directory, $"job_{Guid.NewGuid():N}.json"));
                    continue;
                }
                parsed = ControlJobParser.Parse(content);
                if (!MatchesFileTarget(parsed, application))
                {
                    File.Move(claimedPath, Path.Combine(directory, $"job_{Guid.NewGuid():N}.json"));
                    continue;
                }
                var jobId = string.IsNullOrWhiteSpace(parsed.JobId) ? Guid.NewGuid().ToString("N") : parsed.JobId!;
                var refusal = AdmissionRefusal(parsed, JobOrigin.File);
                var submitted = refusal is null ? Submit(parsed, jobId, content, JobOrigin.File) : new JobSubmission(null, "submission_refused", 0);
                if (submitted.Job is null)
                {
                    if (submitted.Error is not null)
                    {
                        var message = refusal ?? JobScheduler.SubmissionMessage(submitted.Error);
                        var response = CommandResponse<object>.Fail(parsed.Command, message ?? submitted.Error, 0, parsed.CorrelationId);
                        response.Error = submitted.Error;
                        response.RetryAfterMs = submitted.RetryAfterMs;
                        response.Client = new ClientIdentity
                        {
                            Name = parsed.ClientName,
                            Id = parsed.ClientId
                        };
                        response.JobId = jobId;
                        response.Responder.ProcessId = Process.GetCurrentProcess().Id;
                        var responsePath = CommandResponseJsonFile.CreatePath(ChannelDirectory.OutputDirectory,
                            DateTime.Now, parsed.Command, parsed.CorrelationId);
                        CommandResponseJsonFile.Write(responsePath, response);
                    }
                    LogRefused(parsed, JobOrigin.File, refusal ?? JobScheduler.SubmissionMessage(submitted.Error) ?? submitted.Error ?? "not given.", jobId);
                }
                if (submitted.Job is { State: JobState.Done or JobState.Failed or JobState.Cancelled or JobState.Abandoned or JobState.WaitingApproval, Result: not null } completed)
                {
                    var responsePath = CommandResponseJsonFile.CreatePath(ChannelDirectory.OutputDirectory,
                        DateTime.Now, parsed.Command, parsed.CorrelationId);
                    CommandResponseJsonFile.WriteContent(responsePath, completed.Result);
                }
                try { File.Delete(claimedPath); }
                catch (IOException) { PluginLog.Warn(RequestLog.About(jobId, "its request file could not be deleted. It does not run again.")); }
            }
        }
    }

    private static bool MatchesFileTarget(ControlJobParseResult job, UIApplication? application)
    {
        if (application is not null) return MatchesCurrentInstance(application, job);
        if (job.TargetProcessId is int target) return target == Process.GetCurrentProcess().Id;
        return job.TargetDocument is null;
    }

    public void Tick(UIApplication application, bool fromIdling)
    {
        try
        {
            if (_stopped) return;
            if (!fromIdling) _executionDeferral.Reset();
            ScanPendingFiles(application);
            if (_scheduler.HasWaitingApproval || _visibleApproval is not null)
            {
                ActionCommandExecutor.ReadOnlyLock.Refresh();
                PumpConsent(application);
            }
            else ConsentRibbonRefresh?.Invoke();
            if (_session is null)
            {
                _current = _executionDeferral.TakeNext(_scheduler, fromIdling);
                if (_current is null) return;
                _currentJob = ControlJobParser.Parse(_current.Payload);
                _currentStartedAt = DateTimeOffset.Now;
                _currentModel = ModelTitle(application, _currentJob);
                _fileProgressWrite.Reset();
                _currentQueuedMs = Math.Max(0,
                    (long)(DateTimeOffset.UtcNow - _current.SubmittedUtc).TotalMilliseconds);
                if (_packContinuations.TryGetValue(_current.JobId, out var continuation))
                    (_currentStartedAt, _currentQueuedMs) = (continuation.Started, continuation.QueuedMs);
            }
            if (_current is null || _currentJob is null) return;
            ConsentSession.Current = Consent;
            ConsentSession.CurrentJob = _current;
            ConsentSession.CurrentOrigin = _scheduler.Origin(_current.JobId);
            ConsentSession.CurrentRequiresNative = _scheduler.AwaitedApproval(_current.JobId);
            JobResponseMetadata.Current = new JobResponseMetadata(
                new ClientIdentity
                {
                    Name = _current.ClientName,
                    Id = _current.ClientId
                },
                _current.JobId,
                _currentQueuedMs);
            var isHttp = HasHttpCompletion(_current.JobId);
            var deliveredCommand = _current.Command;
            ResponseDelivery.Current = content =>
            {
                content = CommandResponseJsonSerializer.RedactForDelivery(deliveredCommand, content);
                var firstResponse = _httpResponse is null;
                _httpResponse = content;
                _responseDeliveredAt = DateTimeOffset.UtcNow;
                _tabActivity.Progress(_current.JobId, content);
                _scheduler.PublishProgress(_current.JobId, content,
                    persist: firstResponse && ActionJobParser.IsAction(_current.Command));
                if (!isHttp)
                {
                    if (_current.Command == "batch" && _fileProgressWrite.IsRunning &&
                        _fileProgressWrite.Elapsed < TimeSpan.FromMilliseconds(500)) return;
                    var path = CommandResponseJsonFile.CreatePath(ChannelDirectory.OutputDirectory,
                        _currentStartedAt.LocalDateTime, _currentJob.Command, _currentJob.CorrelationId);
                    CommandResponseJsonFile.WriteContent(path, content);
                    _fileProgressWrite.Restart();
                }
            };
            // Script tasks can call this after _current moved on, so it must keep asking about its own job.
            var cancelJobId = _current.JobId;
            var cancelClientId = _current.ClientId;
            ResponseDelivery.CancellationRequested = () =>
            {
                StopByFile(cancelJobId, cancelClientId, deliveredCommand);
                return _scheduler.IsCancellationRequested(cancelJobId);
            };
            var dialogDelivery = ResponseDelivery.Current;
            var dialogCommand = _current.Command;
            var dialogCorrelationId = _currentJob.CorrelationId;
            var dialogResponder = ReadCommandReader.ReadResponder(application);
            var dialogJob = _current;
            var dialogQueuedMs = _currentQueuedMs;
            using var dialogs = new JobDialogScope(_current.JobId, _saveReminderJobs.Contains(_current.JobId), dialog =>
            {
                var progress = CommandResponse<JobDialogProgress>.PartialResult(dialogCommand,
                    new JobDialogProgress { Dialog = dialog }, $"waiting for dialog {dialog.DialogId}", 0);
                progress.CorrelationId = dialogCorrelationId;
                progress.Responder = dialogResponder;
                progress.JobId = dialogJob.JobId;
                progress.Client = new ClientIdentity { Name = dialogJob.ClientName, Id = dialogJob.ClientId };
                progress.QueuedMs = dialogQueuedMs;
                dialogDelivery(CommandResponseJsonSerializer.Serialize(progress));
            });
            if (_session is not null)
            {
                if (_scheduler.IsCancellationRequested(_current.JobId))
                {
                    _session.Abort(new OperationCanceledException(Loc.Source("Read job cancelled by its client.")));
                    _session = null;
                }
                else ProcessActiveSession(application);
            }
            else if (_packContinuations.TryRemove(_current.JobId, out var continuation))
                continuation.Continue(application);
            else if (!MatchesCurrentInstance(application, _currentJob))
                TryWriteError(application, _currentJob.Command,
                    Loc.Source("The target document or process does not match this endpoint."), _currentStartedAt,
                    _currentJob.CorrelationId);
            else ProcessJob(application, _currentJob);
        }
        catch (Exception exception)
        {
            HandleUnhandledException(application, exception);
        }
        finally
        {
            ResponseDelivery.Current = null;
            ResponseDelivery.CancellationRequested = null;
            JobResponseMetadata.Current = null;
            ConsentSession.Current = null;
            ConsentSession.CurrentJob = null;
            ConsentSession.CurrentOrigin = null;
            ConsentSession.CurrentInputs = null;
            ConsentSession.CurrentRequiresNative = false;
            if (_suspendedPackRun)
            {
                _suspendedPackRun = false;
                _current = null;
                _currentJob = null;
                _httpResponse = null;
                _responseDeliveredAt = null;
            }
            if (_current is not null && _session is null)
            {
                var fallback = CommandResponse<object>.Fail(_current.Command,
                    Loc.Source("The command ended without a response."), 0, _currentJob?.CorrelationId);
                fallback.Error = fallback.Message;
                fallback.Client = new ClientIdentity
                {
                    Name = _current.ClientName,
                    Id = _current.ClientId
                };
                fallback.JobId = _current.JobId;
                fallback.QueuedMs = _currentQueuedMs;
                fallback.Responder.ProcessId = Process.GetCurrentProcess().Id;
                var response = _httpResponse ?? ReadFileResult() ?? CommandResponseJsonSerializer.Serialize(fallback);
                if (_current.Command == "batch" && !HasHttpCompletion(_current.JobId))
                {
                    try
                    {
                        var path = CommandResponseJsonFile.CreatePath(ChannelDirectory.OutputDirectory,
                            _currentStartedAt.LocalDateTime, _currentJob!.Command, _currentJob.CorrelationId);
                        CommandResponseJsonFile.WriteContent(path, response);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        PluginLog.Error(RequestLog.About(_current.JobId, "the final batch answer could not be written."), exception);
                    }
                }
                var result = RequestResult.Read(response, _currentJob is not null && ConsentSession.ContainsCode(_currentJob) ||
                    _current.Command == "compile-code" || ControlExecutionPolicy.IsManagedRun(_current.Command)) with
                {
                    Preview = _currentJob?.Action is { } action && (action.DryRun || action.ProcessModels?.DryRun == true)
                };
                _scheduler.Complete(_current.JobId, response, result.Success || result.Partial);
                Consent.Forget(_current.JobId);
                PluginLog.RequestFinished(new RequestRun(_current.JobId, _current.Command, _current.ClientName, _currentModel,
                    Math.Max(0, (long)(DateTimeOffset.Now - _currentStartedAt).TotalMilliseconds), _currentQueuedMs), result);
                _tabActivity.End(_current.JobId, HasHttpCompletion(_current.JobId)
                    ? DateTimeOffset.UtcNow : _responseDeliveredAt ?? DateTimeOffset.UtcNow);
                lock (_httpCompletions)
                {
                    if (_httpCompletions.Remove(_current.JobId, out var completion)) completion.TrySetResult(response);
                }
                _saveReminderJobs.Remove(_current.JobId);
                _current = null;
                _currentJob = null;
                _httpResponse = null;
                _responseDeliveredAt = null;
            }
        }
    }

    private void StartTabActivity(UIApplication application, ScheduledJob job, ControlJobParseResult parsed)
    {
        try
        {
            var document = FindTarget(application, parsed.TargetDocument);
            if (document is null) return;
            var pointer = IntPtr.Zero;
            try
            {
                var nativeDocument = document.GetType().GetMethod("getMFCDoc", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.Invoke(document, null);
                var value = nativeDocument?.GetType().GetMethod("GetPointerValue", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.Invoke(nativeDocument, null);
                if (value is IntPtr address) pointer = address;
            }
            catch (Exception exception) { PluginLog.Debug("Document tab native identity is unavailable.", exception); }
            _tabActivity.Start(job, document, document.Title, pointer, parsed.Action?.Detail);
        }
        catch (Exception exception) { _tabActivity.ReportFailure(exception); }
    }

    private static Autodesk.Revit.DB.Document? FindTarget(UIApplication application, string? reference)
    {
        if (reference is null) return application.ActiveUIDocument?.Document;
        var matches = ActionCommandExecutor.FindDocuments(application, reference);
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>The model name for the log, taken before the run because a command can close the model.</summary>
    private static string? ModelTitle(UIApplication application, ControlJobParseResult parsed)
    {
        // These commands do not work on the model that is active when they start.
        if (parsed.Command is "ping" or "jobs" or "open-document" or "new-document" or "process-models") return null;
        // The parser keeps the document of a family audit only in the coordinator job.
        var reference = parsed.Command == "family-audit" ? parsed.CoordinatorJob.TargetDocument?.Trim() : parsed.TargetDocument;
        try { return FindTarget(application, reference is { Length: > 0 } ? reference : null)?.Title; }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    private void StopByFile(string jobId, string clientId, string command)
    {
        if (!File.Exists(Path.Combine(_channelDirectory, "jobs", $"{jobId}.cancel"))) return;
        var alreadyRequested = _scheduler.IsCancellationRequested(jobId);
        _scheduler.Cancel(jobId, clientId, true);
        if (!alreadyRequested && _scheduler.IsCancellationRequested(jobId))
            PluginLog.Info(RequestLog.StopRequested(jobId, command));
    }

    private bool HasHttpCompletion(string jobId)
    {
        lock (_httpCompletions) return _httpCompletions.ContainsKey(jobId);
    }

    private string? ReadFileResult()
    {
        if (_currentJob?.CorrelationId is null) return null;
        var path = CommandResponseJsonFile.CreatePath(ChannelDirectory.OutputDirectory,
            _currentStartedAt.LocalDateTime, _currentJob.Command, _currentJob.CorrelationId);
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    public JobCancellation CancelJob(string jobId, string clientId) => CancelJob(jobId, clientId, true);

    public JobCancellation CancelJobById(string jobId, string clientId) => CancelJob(jobId, clientId, true, byId: true);

    private JobCancellation CancelJob(string jobId, string clientId, bool isAction, bool byId = false)
    {
        var job = _scheduler.Status(jobId);
        if (job is not null && job.State != JobState.WaitingApproval && ReadOnlyGatePolicy.RefusesSubmission(job.Command) && ActionCommandExecutor.ReadOnlyMode)
            return new(false, job.State, PolicyProvider.ReadOnlyMessage);
        var alreadyRequested = _scheduler.IsCancellationRequested(jobId);
        var cancellation = _scheduler.Cancel(jobId, clientId,
            isAction && job is not null && ActionJobParser.IsAction(job.Command), byId);
        if (cancellation.Cancelled && job is not null && !alreadyRequested && job.State != JobState.Cancelled)
            PluginLog.Info(cancellation.State == JobState.Cancelled
                ? RequestLog.Cancelled(jobId, job.Command, job.ClientName)
                : RequestLog.StopRequested(jobId, job.Command));
        if (!cancellation.Cancelled || cancellation.State != JobState.Cancelled || job is null)
            return cancellation;
        Consent.Forget(jobId);
        var parsed = ControlJobParser.Parse(job.Payload);
        var response = CommandResponse<ActionResultData>.Fail(job.Command, Loc.Source("Job cancelled by its client."), 0, parsed.CorrelationId);
        if (job.Command == "process-models") response.Data = new ActionResultData
        {
            Cancelled = true,
            Models = []
        };
        response.Client = new ClientIdentity
        {
            Name = job.ClientName,
            Id = job.ClientId
        };
        response.JobId = job.JobId;
        response.QueuedMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - job.SubmittedUtc).TotalMilliseconds);
        response.Responder.ProcessId = Process.GetCurrentProcess().Id;
        var json = CommandResponseJsonSerializer.Serialize(response);
        _scheduler.SetCancelledResult(jobId, json);
        lock (_httpCompletions)
        {
            if (_httpCompletions.Remove(jobId, out var completion))
            {
                completion.TrySetResult(json);
                return cancellation;
            }
        }
        var path = CommandResponseJsonFile.CreatePath(ChannelDirectory.OutputDirectory,
            DateTime.Now, job.Command, parsed.CorrelationId);
        CommandResponseJsonFile.Write(path, response);
        return cancellation;
    }

    private void ProcessJob(UIApplication application, ControlJobParseResult parsed)
    {
        var startedAt = _currentStartedAt;
        ActionCommandExecutor.ReadOnlyLock.Refresh();
        if (Environment.GetEnvironmentVariable("REVIT_MCP_BATCH_WORKER") == "1" &&
            parsed.Command != "set-read-only" && !BatchReadOnlyPolicy.Allows(parsed.Command))
        {
            TryWriteError(application, parsed.Command, Loc.Source("read-only batch mode"), startedAt, parsed.CorrelationId);
            return;
        }
        if (ConsentSession.Refusal(parsed.Command, ConsentSession.ContainsCode(parsed)) is { } policyRefusal)
        {
            TryWriteError(application, parsed.Command, policyRefusal, startedAt, parsed.CorrelationId);
            return;
        }
        var document = application.ActiveUIDocument?.Document;
        if (!MatchesCurrentInstance(application, parsed))
        {
            TryWriteError(application, parsed.Command,
                Loc.Source("Target process or document '{0}' is not open in this Revit instance; the active document is '{1}'. Pass `document` or call revit_activate_document.",
                    parsed.TargetDocument, document?.Title ?? "<none>"),
                startedAt, parsed.CorrelationId);
            return;
        }
        if (parsed.Kind == ControlJobKind.Jobs)
        {
            var data = new JobListData
            {
                Jobs = _scheduler.RecentJobs().Select(job => new JobSummary
                {
                    JobId = job.JobId,
                    ClientName = job.ClientName,
                    Command = job.Command,
                    State = StateName(job.State),
                    Position = job.Position,
                    TargetDocument = job.TargetDocument,
                    FinishedUtc = job.CompletedUtc?.ToString("O"),
                    AgeMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - job.SubmittedUtc).TotalMilliseconds)
                }).ToList()
            };
            var response = CommandResponse<JobListData>.Ok("jobs", data, 0);
            CommandResponseFileWriter.Create(startedAt.LocalDateTime, parsed.Command,
                ReadCommandReader.ReadResponder(application), parsed.CorrelationId).Write(response);
            return;
        }
        if (parsed.Kind == ControlJobKind.Pack)
        {
            if (parsed.Command == PackBridgeRoutes.Apply) _scheduler.MarkCancellable(_current!.JobId);
            _packs.Execute(application, parsed, _current!, _scheduler.Origin(_current!.JobId) ?? JobOrigin.Http, startedAt, RunPackWork);
            return;
        }
        if (_current is not null && parsed.Kind != ControlJobKind.Invalid) StartTabActivity(application, _current, parsed);
        if (ActionJobParser.IsAction(parsed.Command))
        {
            if (parsed.Command == "process-models") _scheduler.MarkCancellable(_current!.JobId);
            ActionCommandExecutor.Execute(application, parsed, startedAt);
            return;
        }
        if (parsed.Kind is ControlJobKind.BatchSupervisorStart or ControlJobKind.BatchPrePass or
            ControlJobKind.BatchOpen or ControlJobKind.BatchSnapshot or ControlJobKind.BatchClose)
        {
            BatchCommands.Execute(application, parsed, startedAt);
            return;
        }
        if (parsed.Kind == ControlJobKind.Invalid)
        {
            TryWriteError(application, parsed.Command, parsed.Error ?? Loc.Source("Invalid job."), startedAt, parsed.CorrelationId);
            return;
        }
        if (parsed.Kind == ControlJobKind.ViewElements)
            StartSession(new ViewElementsSession(application, parsed, startedAt), application);
        else ReadCommandExecutor.Execute(application, parsed, startedAt);
    }

    private void RunPackWork(Func<CancellationToken, Action<UIApplication>> work)
    {
        var job = _current!;
        var parsed = _currentJob!;
        var started = _currentStartedAt;
        var queuedMs = _currentQueuedMs;
        _scheduler.SuspendPackRun(job.JobId);
        _suspendedPackRun = true;
        _ = Task.Run(() =>
        {
            using var cancellation = new CancellationTokenSource();
            using var timer = new Timer(_ =>
            {
                StopByFile(job.JobId, job.ClientId, job.Command);
                if (_stopped || _scheduler.IsCancellationRequested(job.JobId))
                {
                    try { cancellation.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(100));
            Action<UIApplication> continuation;
            try { continuation = work(cancellation.Token); }
            catch (Exception exception)
            {
                continuation = application => TryWriteError(application, parsed.Command,
                    exception is OperationCanceledException ? Loc.Source("Managed file run cancelled.") :
                    exception is InvalidDataException ? exception.Message : Loc.Source("Managed file processing failed."),
                    started, parsed.CorrelationId);
            }
            if (_stopped) return;
            _packContinuations[job.JobId] = (started, queuedMs, continuation);
            if (_scheduler.ResumePackRun(job.JobId)) RequestExecution?.Invoke();
            else _packContinuations.TryRemove(job.JobId, out _);
        });
    }

    private void StartSession(IControlSession session, UIApplication application)
    {
        _session = session;
        _scheduler.MarkCancellable(_current!.JobId);
        ProcessActiveSession(application);
    }

    private void ProcessActiveSession(UIApplication application)
    {
        try { _session!.ProcessTick(application); }
        catch (Exception exception)
        {
            PluginLog.Error(RequestLog.About(_current?.JobId, "unexpected error while reading elements."), exception);
            _session!.Abort(exception);
        }
        if (_session!.IsFinished) _session = null;
    }

    public void Shutdown()
    {
        _stopped = true;
        Consent.Stop();
        _packs.Dispose();
        _tabActivity.Stop();
        lock (_httpCompletions)
        {
            foreach (var job in _scheduler.ActiveJobs())
                PluginLog.Warn(RequestLog.Unfinished(job.JobId, job.Command, job.ClientName, job.State));
            var abandoned = _scheduler.AbandonUnfinished(ShutdownResults.Running, ShutdownResults.Queued);
            foreach (var completion in _httpCompletions)
            {
                var job = abandoned.FirstOrDefault(item => item.JobId == completion.Key);
                completion.Value.TrySetResult(job?.Result ?? ShutdownResults.Unknown);
            }
            _httpCompletions.Clear();
        }
        if (_session is not null)
        {
            try { _session.Abort(new OperationCanceledException(Loc.Source("Revit is shutting down."))); }
            catch (Exception exception)
            {
                PluginLog.Warn(RequestLog.About(_current?.JobId, "the read could not be stopped cleanly while Revit was closing."), exception);
            }
            _session = null;
        }
    }

    public void HandleUnhandledException(UIApplication application, Exception exception)
    {
        PluginLog.Error(_current is null
            ? "Unexpected error while taking a request."
            : RequestLog.UnexpectedError(_current.JobId, _current.Command), exception);
        if (_session is not null)
        {
            try { _session.Abort(exception); }
            catch (Exception abortException)
            {
                PluginLog.Error(RequestLog.About(_current?.JobId, "the last answer could not be written."), abortException);
            }
            _session = null;
            return;
        }
        TryWriteError(application, _currentJob?.Command ?? "invalid",
            Loc.Source("Job processing failed ({0}).", exception.GetType().Name),
            _currentStartedAt, _currentJob?.CorrelationId);
    }

    private static void TryWriteError(UIApplication application, string command, string message,
        DateTimeOffset startedAt, string? correlationId = null)
    {
        try { ReadCommandExecutor.WriteError(application, command, message, startedAt, correlationId); }
        catch (Exception exception)
        {
            PluginLog.Error(RequestLog.About(JobResponseMetadata.Current?.JobId, $"the error answer to {command} could not be sent."), exception);
        }
    }

    private static bool MatchesCurrentInstance(UIApplication application, ControlJobParseResult job)
    {
        if (job.TargetDocument is null)
            return JobTargetMatcher.Matches(job, null, null, Process.GetCurrentProcess().Id);
        return JobTargetMatcher.CanDispatch(job, Process.GetCurrentProcess().Id,
            application.Application.Documents.Cast<Autodesk.Revit.DB.Document>()
                .Select(document => ((string?)document.Title, (string?)document.PathName,
                    (string?)ReadCommandReader.DocumentId(document))));
    }

    internal static string StateName(JobState state) => state switch
    {
        JobState.WaitingRevit => "waiting_revit",
        JobState.WaitingApproval => "waiting_approval",
        JobState.Abandoned => "abandoned",
        _ => state.ToString().ToLowerInvariant()
    };
}

internal interface IControlSession
{
    bool IsFinished { get; }
    void ProcessTick(UIApplication application);
    void RejectJobWhileBusy();
    void Abort(Exception exception);
}

internal sealed class TabActivityVisuals
{
    private readonly TabActivityTracker _tracker = new(() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, TabDocument> _documents = new();
    private readonly Dictionary<TabItem, SavedTab> _tabs = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private DispatcherTimer? _timer;
    private DispatcherTimer? _layoutTimer;
    private FrameworkElement? _root;
    private int _failures;
    private bool _disabled;
    private bool _queued;
    private bool _refreshQueued;
    private bool _stopped;

    public void Configure(bool enabled)
    {
        _tracker.Configure(enabled);
        Dispatch(Refresh);
    }

    public void Start(ScheduledJob job, object document, string title, IntPtr pointer, string? detail)
    {
        try
        {
            if (_disabled || _stopped) return;
            _dispatcher.VerifyAccess();
            var existing = _documents.FirstOrDefault(pair => ReferenceEquals(pair.Value.Reference, document));
            var documentId = existing.Key ?? Guid.NewGuid().ToString("N");
            _documents[documentId] = new TabDocument(document, title, pointer);
            _tracker.Start(job.JobId, documentId, job.ClientName, job.Command,
                ActionJobParser.IsAction(job.Command) ? ActivityTitleBuilder.BuildRunning(job.Command) : null, detail);
            Refresh();
            if (_tabs.Count > 0) _dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
            _failures = 0;
        }
        catch (Exception exception) { Failed(exception); }
    }

    public void Progress(string jobId, string response)
    {
        try
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(response),
                System.Xml.XmlDictionaryReaderQuotas.Max);
            var envelope = XElement.Load(reader);
            var data = envelope.Element("data");
            int? Counter(string name) => int.TryParse(data?.Element(name)?.Value, out var value) ? value : null;
            _tracker.Progress(jobId, Counter("currentIndex") ?? Counter("processed"), Counter("total"),
                data?.Element("summary") is { HasElements: false } summary ? summary.Value : null);
            if (!_refreshQueued)
            {
                _refreshQueued = true;
                Dispatch(() => { _refreshQueued = false; RefreshToolTips(); });
            }
        }
        catch (Exception exception) { ReportFailure(exception); }
    }

    public void End(string jobId, DateTimeOffset responseDeliveredAt)
    {
        try
        {
            _dispatcher.VerifyAccess();
            _tracker.End(jobId, responseDeliveredAt);
            ScheduleTimer();
        }
        catch (Exception exception) { ReportFailure(exception); }
    }

    public void Stop() => Dispatch(() =>
    {
        _stopped = true;
        _tracker.Configure(false);
        _timer?.Stop();
        _layoutTimer?.Stop();
        if (_root is not null) _root.LayoutUpdated -= OnLayoutUpdated;
        RestoreAll();
        _documents.Clear();
    });

    public void ReportFailure(Exception exception) => Dispatch(() => Failed(exception), resetFailures: false);

    private void Failed(Exception exception)
    {
        PluginLog.Debug("Document tab activity could not be applied.", exception);
        if (++_failures < 3) return;
        _disabled = true;
        try
        {
            _timer?.Stop();
            _layoutTimer?.Stop();
            if (_root is not null) _root.LayoutUpdated -= OnLayoutUpdated;
            RestoreAll();
            _documents.Clear();
        }
        catch (Exception restoreException) { PluginLog.Debug("Document tab activity restore failed.", restoreException); }
    }

    private void Dispatch(Action action, bool resetFailures = true)
    {
        if (_disabled || _stopped) return;
        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                try
                {
                    if (_disabled || _stopped) return;
                    action();
                    if (resetFailures) _failures = 0;
                }
                catch (Exception exception) { Failed(exception); }
            }));
        }
        catch (Exception exception) { PluginLog.Debug("Document tab dispatcher is unavailable.", exception); }
    }

    private void Refresh()
    {
        _timer?.Stop();
        var active = _tracker.Snapshot().ToDictionary(state => state.DocumentId);
        if (active.Count == 0)
        {
            RestoreAll();
            _documents.Clear();
            _layoutTimer?.Stop();
            if (_root is not null) _root.LayoutUpdated -= OnLayoutUpdated;
            _root = null;
            _queued = false;
            return;
        }
        if (_root is null)
        {
            _root = HwndSource.FromHwnd(Autodesk.Windows.ComponentManager.ApplicationWindow)?.RootVisual as FrameworkElement
                ?? System.Windows.Application.Current?.MainWindow;
            if (_root is not null)
            {
                _layoutTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(100)
                };
                _layoutTimer.Tick += OnLayoutTimer;
                _root.LayoutUpdated += OnLayoutUpdated;
            }
        }
        if (_root is not null)
        {
            var present = new HashSet<TabItem>();
            foreach (var tab in Descendants(_root).OfType<TabItem>().Where(IsDocumentTab))
            {
                present.Add(tab);
                var documentId = Match(tab);
                if (_tabs.TryGetValue(tab, out var saved) && saved.DocumentId != documentId)
                {
                    Restore(tab, saved);
                    _tabs.Remove(tab);
                }
                if (documentId is null || !active.TryGetValue(documentId, out var state)) continue;
                if (!_tabs.TryGetValue(tab, out saved))
                {
                    saved = new SavedTab(documentId, tab);
                    _tabs.Add(tab, saved);
                    _tracker.MarkVisible(documentId);
                    var color = PaneTheme.IsDark ? System.Windows.Media.Color.FromRgb(0x1F, 0x4E, 0x79) : System.Windows.Media.Color.FromRgb(0x2F, 0x6D, 0xB5);
                    saved.Brush = new SolidColorBrush(color);
                    saved.Brush.Freeze();
                    saved.TextBrush = new SolidColorBrush(Colors.White);
                    saved.TextBrush.Freeze();
                    tab.SetCurrentValue(System.Windows.Controls.Control.BackgroundProperty, saved.Brush);
                    tab.SetCurrentValue(System.Windows.Controls.Control.ForegroundProperty, saved.TextBrush);
                }
                if (saved.ToolTip is null || ReferenceEquals(tab.ToolTip, saved.ToolTip))
                {
                    if (!ReferenceEquals(tab.ToolTip, saved.ToolTip) || !Equals(tab.ToolTip, state.ToolTip))
                    {
                        saved.ToolTip = state.ToolTip;
                        tab.SetCurrentValue(FrameworkElement.ToolTipProperty, saved.ToolTip);
                    }
                }
            }
            foreach (var pair in _tabs.ToArray())
                if (!present.Contains(pair.Key) || !active.ContainsKey(pair.Value.DocumentId))
                {
                    Restore(pair.Key, pair.Value);
                    _tabs.Remove(pair.Key);
                }
        }
        ScheduleTimer();
    }

    private void RefreshToolTips()
    {
        var active = _tracker.Snapshot().ToDictionary(state => state.DocumentId);
        foreach (var pair in _tabs)
        {
            if (!active.TryGetValue(pair.Value.DocumentId, out var state)) continue;
            var saved = pair.Value;
            if (saved.ToolTip is not null && !ReferenceEquals(pair.Key.ToolTip, saved.ToolTip)) continue;
            if (Equals(pair.Key.ToolTip, state.ToolTip)) continue;
            saved.ToolTip = state.ToolTip;
            pair.Key.SetCurrentValue(FrameworkElement.ToolTipProperty, saved.ToolTip);
        }
    }

    private void ScheduleTimer()
    {
        _timer?.Stop();
        if (_tracker.NextChange is not { } delay) return;
        _timer ??= new DispatcherTimer(DispatcherPriority.Normal, _dispatcher);
        _timer.Tick -= OnTimer;
        _timer.Tick += OnTimer;
        _timer.Interval = delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1);
        _timer.Start();
    }

    private void OnTimer(object? sender, EventArgs args)
    {
        try
        {
            _timer?.Stop();
            if (_disabled || _stopped) return;
            Refresh();
            _failures = 0;
        }
        catch (Exception exception) { Failed(exception); }
    }

    private void OnLayoutUpdated(object? sender, EventArgs args)
    {
        try
        {
            if (_queued || _disabled || _stopped) return;
            _queued = true;
            _layoutTimer?.Start();
        }
        catch (Exception exception)
        {
            PluginLog.Debug("Document tab layout scheduling failed.", exception);
            ReportFailure(exception);
        }
    }

    private void OnLayoutTimer(object? sender, EventArgs args)
    {
        try
        {
            _layoutTimer?.Stop();
            if (_disabled || _stopped) return;
            Refresh();
            _failures = 0;
        }
        catch (Exception exception) { Failed(exception); }
        finally { _queued = false; }
    }

    private string? Match(TabItem tab)
    {
        // pyRevit dev/pyRevitLabs.PyRevit.Runtime/EventHandling.cs, TabColoringTheme.GetTabDocumentId:
        // LayoutDocument.Content -> MFCMDIChildFrameControl.Content -> MFCMDIFrameHost.document.
        // https://github.com/pyrevitlabs/pyRevit/blob/develop/dev/pyRevitLabs.PyRevit.Runtime/EventHandling.cs
        foreach (var initial in new[] { tab.Content, tab.DataContext, tab.Header })
        {
            var value = initial;
            for (var depth = 0; value is not null && depth < 4; depth++)
            {
                foreach (var pair in _documents)
                {
                    if (ReferenceEquals(value, pair.Value.Reference) || ReferenceEquals(Property(value, "Document"), pair.Value.Reference)) return pair.Key;
                }
                if (Property(value, "document") is IntPtr pointer && pointer != IntPtr.Zero)
                    return _documents.FirstOrDefault(candidate => candidate.Value.Pointer == pointer).Key;
                value = Property(value, "Content");
            }
        }
        var title = Property(tab.Content, "Title") as string ?? Property(tab.Header, "Title") as string;
        var matches = _documents.Where(pair => pair.Value.Title == title).ToArray();
        return matches.Length == 1 ? matches[0].Key : null;
    }

    private static object? Property(object? value, string name) => value?.GetType().GetProperty(name)?.GetValue(value);

    private static bool IsDocumentTab(TabItem tab)
    {
        if (tab.GetType().Name == "LayoutDocumentTabItem") return true;
        for (DependencyObject? parent = tab; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent.GetType().Name == "LayoutDocumentPaneControl") return true;
        return false;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private void RestoreAll()
    {
        foreach (var pair in _tabs) Restore(pair.Key, pair.Value);
        _tabs.Clear();
    }

    private static void Restore(TabItem tab, SavedTab saved)
    {
        if (TabActivitySettings.ShouldRestore(tab.Background, saved.Brush))
            tab.SetCurrentValue(System.Windows.Controls.Control.BackgroundProperty, saved.PreviousBackground);
        if (TabActivitySettings.ShouldRestore(tab.Foreground, saved.TextBrush))
            tab.SetCurrentValue(System.Windows.Controls.Control.ForegroundProperty, saved.PreviousForeground);
        if (ReferenceEquals(tab.ToolTip, saved.ToolTip)) tab.SetCurrentValue(FrameworkElement.ToolTipProperty, saved.PreviousToolTip);
    }

    private sealed record TabDocument(object Reference, string Title, IntPtr Pointer);

    private sealed class SavedTab(string documentId, TabItem tab)
    {
        public string DocumentId { get; } = documentId;
        public Brush PreviousBackground { get; } = tab.Background;
        public Brush PreviousForeground { get; } = tab.Foreground;
        public object PreviousToolTip { get; } = tab.ToolTip;
        public SolidColorBrush? Brush { get; set; }
        public SolidColorBrush? TextBrush { get; set; }
        public string? ToolTip { get; set; }
    }
}
