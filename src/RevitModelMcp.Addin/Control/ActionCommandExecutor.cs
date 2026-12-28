using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Nice3point.Revit.Extensions;
using RevitModelMcp.Activity;
using RevitModelMcp.Capture;
using RevitModelMcp.Consent;
using RevitModelMcp.Core.Activity;
using RevitModelMcp.Core.Batch;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Diagnostics;
using RevitModelMcp.Core.Export;
using RevitModelMcp.Core.Formatting;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Output;
using RevitModelMcp.Policy;

namespace RevitModelMcp.Control;

internal static class ActionCommandExecutor
{
    internal static ReadOnlyLock ReadOnlyLock { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitModelMcp", "read-only"),
        () => PolicyProvider.Current.IsReadOnly);

    internal static bool ReadOnlyMode => ReadOnlyLock.IsLocked;

    private static void ExecuteReadOnly(UIApplication application, ControlJobParseResult job, DateTimeOffset startedAt)
    {
        CommandResponse<ActionResultData> response;
        ActionResultData? data = null;
        try
        {
            if (job.Error is not null) throw new ArgumentException(job.Error);
            if (PolicyProvider.Refusal(job.Command) is string refusal) throw new InvalidOperationException(refusal);
            var action = job.Action ?? throw new ArgumentException("Missing lock arguments.");
            data = ReadOnlyLock.SetFromChat(action.Enabled, action.ConfirmToken, ConfirmationStore.Tokens,
                Environment.UserName, Environment.MachineName);
            response = CommandResponse<ActionResultData>.Ok(job.Command, data, 0);
        }
        catch (Exception exception)
        {
            response = CommandResponse<ActionResultData>.Fail(job.Command, exception.Message, 0);
        }
        if (data?.NeedsConfirmation != true) ActivityRecorder.RecordAction(job, null, data, response, null);
        CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command,
            ReadCommandReader.ReadResponder(application), job.CorrelationId).Write(response);
    }

    public static void Execute(UIApplication application, ControlJobParseResult job, DateTimeOffset startedAt,
        RibbonToolApproval? ribbonApproval = null, Action<ActionJobContract>? managedGate = null,
        Action<CommandResponse<ActionResultData>>? managedCompleted = null)
    {
        ActivityPaneAutoShow.EnsureShown();
        if (job.Command is "save-tool" or "delete-tool" or "list-tools" or "get-tool")
        {
            MyTools.ExecuteCatalog(application, job, startedAt);
            return;
        }
        if (job.Command == "set-read-only")
        {
            ExecuteReadOnly(application, job, startedAt);
            return;
        }
        if (job.Command == "edit-families")
        {
            ExecuteFamilies(application, job, startedAt);
            return;
        }
        if (job.Command == "process-models")
        {
            ExecuteProcessModels(application, job, startedAt);
            return;
        }
        var stopwatch = Stopwatch.StartNew();
        CommandResponse<ActionResultData> response;
        var dialogsSuppressed = new List<string>();
        var openWarningsDismissed = new List<string>();
        var openWarningCount = 0;
        var openAttempted = false;
        var viewOpened = false;
        var failures = new ActionFailures();
        Document? document = null;
        var responder = ReadCommandReader.ReadResponder(application);
        ActionResultData? data = null;
        ChangeCapture? changes = null;
        void SuppressDialog(object? sender, DialogBoxShowingEventArgs arguments)
        {
            if (job.Command is not ("execute-code" or "run-tool")) SuppressTaskDialog(arguments, dialogsSuppressed);
        }
        void SuppressOpenWarnings(object? sender, FailuresProcessingEventArgs arguments)
        {
            openWarningCount += DismissOpenWarnings(arguments, openWarningsDismissed);
        }
        application.DialogBoxShowing += SuppressDialog;
        if (job.Command == "open-document") application.Application.FailuresProcessing += SuppressOpenWarnings;
        try
        {
            if (ReadOnlyMode || Environment.GetEnvironmentVariable("REVIT_MCP_BATCH_WORKER") == "1") throw new InvalidOperationException(PolicyProvider.ReadOnlyMessage);
            if (ConsentSession.Refusal(job.Command) is { } policyRefusal) throw new InvalidOperationException(policyRefusal);
            if (job.Error is not null) throw new ArgumentException(job.Error);
            if (job.Command is "open-document" or "close-document" or "save-document" or "sync-document" or "activate-document" or "activate-view" or "close-views" or "new-document")
            {
                var documentAction = job.Action ?? throw new ArgumentException("Missing document arguments.");
                documentAction.Document ??= job.TargetDocument;
                if (job.Command is not ("open-document" or "new-document"))
                    responder = ReadCommandReader.ReadResponder(application,
                        ResolveDocument(application, documentAction.Document));
                CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command, responder, job.CorrelationId)
                    .Write(CommandResponse<string>.PartialResult(job.Command, "accepted", "Command accepted and running.", stopwatch.ElapsedMilliseconds));
                if (job.Command == "open-document") openAttempted = true;
                var documentResult = DocumentActions.Execute(application, job.Command, documentAction);
                if (job.Command is "open-document" or "new-document")
                {
                    var opened = application.Application.Documents.Cast<Document>()
                        .Where(candidate => candidate.Title == documentResult.Title && candidate.PathName == documentResult.Path)
                        .ToList();
                    if (opened.Count == 1) responder = ReadCommandReader.ReadResponder(application, opened[0]);
                }
                RevitModelMcp.Application.RefreshDocumentList();
                documentResult.Summary = BuildDocumentSummary(job.Command, documentAction, documentResult);
                response = CommandResponse<ActionResultData>.Ok(job.Command, documentResult, stopwatch.ElapsedMilliseconds);
                response.DialogsSuppressed = dialogsSuppressed;
                response.WarningsDismissed = openWarningsDismissed;
                response.ActiveView = DocumentActions.CurrentView(application.ActiveUIDocument)?.Name ?? string.Empty;
                if (documentResult.NeedsConfirmation != true)
                    ActivityRecorder.RecordAction(job, null, documentResult, response, null);
                responder.ActiveDocument = ReadCommandReader.ReadResponder(application).ActiveDocument;
                CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command,
                    responder, job.CorrelationId).Write(response);
                return;
            }
            if (job.Command == "run-tool")
            {
                MyTools.PrepareRun(job.Action!);
                managedGate?.Invoke(job.Action!);
                if (ribbonApproval is null && PackForms.PackRunArguments.Active is null && MyTools.Store.Get(job.Action!.Name!).Form is { Length: > 0 })
                    throw new InvalidOperationException("This tool has a managed form. Use managed inputs or open the form in Revit.");
            }
            if (ribbonApproval is not null)
            {
                if (job.Command != "run-tool" || job.Action is null ||
                    ConsentSession.ExecutionBinding(job.Action) != ribbonApproval.Binding ||
                    job.Action.ToolRevision != ribbonApproval.Revision || ribbonApproval.RemainsVisibleAndBound?.Invoke() == false)
                    throw new InvalidOperationException("The tool changed. Review it again before running.");
            }
            document = job.Command is "execute-code" or "run-tool" && job.TargetDocument is null
                ? application.ActiveUIDocument?.Document
                : ResolveDocument(application, job.TargetDocument);
            responder = ReadCommandReader.ReadResponder(application, document);
            if (job.Command is "execute-code" or "run-tool")
                ConsentSession.RequireExecutionAdmission(job.Command, ribbonApproval is not null);
            CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command, responder, job.CorrelationId)
                .Write(CommandResponse<string>.PartialResult(job.Command, "accepted", "Command accepted and running.", stopwatch.ElapsedMilliseconds));
            if (document is not null && !(job.Command == "execute-code" && job.Action?.TransactionMode == "none"))
                changes = ChangeCapture.Start(application.Application, document);
            var activeUiDocument = application.ActiveUIDocument;
            var uiDocument = document is not null && activeUiDocument is not null
                             && activeUiDocument.Document.Equals(document)
                ? activeUiDocument : null;
            var action = job.Action ?? throw new ArgumentException("Missing action arguments.");
            if (job.Command is "export" or "export-nwc") action.ConfirmOverwrites = true;
            if (job.Command is "execute-code" or "run-tool")
            {
                var origin = ribbonApproval is not null ? JobOrigin.Ribbon : ConsentSession.CurrentOrigin ?? JobOrigin.Http;
                if (ConsentSession.ExecutionRefusal(job.Command, origin) is string refusal) throw new InvalidOperationException(refusal);
                var native = ConsentSession.Mode == CodeConsentMode.Ask;
                var definitionBinding = ConsentSession.ExecutionBinding(action);
                if (!native && ribbonApproval is null && managedGate is null && (action.ConfirmToken is not null || (job.Command == "run-tool"
                    ? MyTools.Session.RequiresConfirmation(action.ToolName!, definitionBinding, action.ToolMode, action.DryRun)
                    : !action.DryRun)))
                    data = ConfirmationStore.Gate(job.Command,
                        document is null ? "none" : DocumentConfirmationBinding.Identity(document.PathName, document.Title),
                        ToolArguments.ExecutionBinding(action), "", action.ConfirmToken,
                        (action.ToolConfirmationText ?? $"Run C# code (SHA-256 {DocumentConfirmationBinding.CodeHash(action.Code!)[..12]}, {action.Code!.Length} characters, transaction {action.TransactionMode}) on '{document?.Title ?? "no document"}'. The code has full Revit API access and the user's file and network rights. Review it before confirming.") +
                        (action.Profile ? " Profile: on." : ""),
                        action.ToolName is null ? "Needs confirmation to run C# code." : $"Needs confirmation to run {action.ToolName} ({action.ToolRevision}).",
                        "The confirmation state changed. Repeat the call without confirm_token to get a new one.");
                if (!native && ribbonApproval is null && job.Command == "run-tool" && data is null)
                    MyTools.Session.Confirm(action.ToolName!, definitionBinding);
                if (data is null)
                {
                    var output = CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command,
                        responder, job.CorrelationId);
                    var delivery = ResponseDelivery.Current;
                    void PublishDialog(BatchDialogRecord dialog)
                    {
                        var progress = CommandResponse<CallDialogProgress>.PartialResult(job.Command,
                            new CallDialogProgress { Dialog = dialog },
                            $"waiting for dialog {dialog.DialogId} / {dialog.Message}", stopwatch.ElapsedMilliseconds);
                        if (delivery is null) output.Write(progress);
                        else
                        {
                            progress.CorrelationId = job.CorrelationId;
                            progress.Responder = responder;
                            delivery(Core.Serialization.CommandResponseJsonSerializer.Serialize(progress));
                        }
                    }
                    using var dialogs = new CallDialogs(application, PublishDialog);
                    var previousRibbonBinding = ConsentSession.CurrentRibbonBinding;
                    ConsentSession.CurrentRibbonBinding = ribbonApproval?.InputBinding;
                    try
                    {
                        data = WorksharingRollbackHelper.Run(document, () => CodeExecution.Execute(application, document, uiDocument, action, failures, job.ClientName, job.JobId,
                            ribbonSource: ribbonApproval is not null, cooperativeCancellation: true,
                            remainsVisibleAndBound: ribbonApproval?.RemainsVisibleAndBound));
                    }
                    finally { ConsentSession.CurrentRibbonBinding = previousRibbonBinding; }
                    dialogs.Finish();
                    data.Dialogs = dialogs.Records.Count > 0 ? dialogs.Records.ToList() : null;
                }
            }
            else if (job.Command == "batch")
                data = WorksharingRollbackHelper.Run(document, () => BatchActionExecutor.Execute(document!, uiDocument, action, failures, job.ClientName));
            else
            {
                var opened = false;
                data = WorksharingRollbackHelper.Run(document, () =>
                    ExecuteStep(document!, uiDocument, job.Command, action, failures, job.ClientName, out opened));
                viewOpened = opened;
            }
            response = data.CodeError is not null
                ? CommandResponse<ActionResultData>.Fail(job.Command, data.CodeError, stopwatch.ElapsedMilliseconds)
                : data.Committed == false && data.FailedStep.HasValue
                ? CommandResponse<ActionResultData>.Fail(job.Command, data.Steps!.Last().Error!, stopwatch.ElapsedMilliseconds)
                : CommandResponse<ActionResultData>.Ok(job.Command, data, stopwatch.ElapsedMilliseconds);
            response.Data = data;
            if (data.CodeError is not null) response.Error = data.CodeError;
            if (data.FailedStep.HasValue) response.Error = data.Steps!.Last().Error;
            if (!data.FailedStep.HasValue) response.WarningsDismissed = failures.WarningsDismissed;
        }
        catch (Exception exception)
        {
            var error = job.Command is "open-document" or "close-document" or "save-document" or "sync-document" or "activate-document" or "activate-view" or "close-views" or "new-document"
                ? exception.GetType().Name switch
                {
                    "CentralModelContentionException" => "The central model is locked or busy.",
                    "CentralModelAccessDeniedException" => "Access to the central model was denied.",
                    "RevitServerCommunicationException" => "Revit Server could not be reached.",
                    "WrongUserException" => "The local model belongs to another user.",
                    "CannotOpenBothCentralAndLocalException" => "The central and its local copy cannot be open together.",
                    _ => exception.Message
                }
                : exception.Message;
            if (job.Command == "tag-elements" && exception is ActionMutations.MatchLimitException tagLimit)
                error = ActionJobParser.TagElementLimitError(tagLimit.Count, job.Action!.MaxElements)!;
            response = CommandResponse<ActionResultData>.Fail(job.Command, error, stopwatch.ElapsedMilliseconds);
            response.Error = error;
            if (exception is ActionMutations.FamilyNotLoadedException missing)
                response.Data = new ActionResultData { ClosestFamilies = missing.ClosestFamilies };
            if (exception is ActionMutations.MatchLimitException limit)
                response.Data = new ActionResultData { MatchedCount = limit.Count, Count = limit.Count };
            if (exception.Data[WorksharingRollbackHelper.WarningDataKey] is string rollbackWarning)
            {
                response.Data ??= new ActionResultData();
                response.Data.Warning = response.Data.Warning is null ? rollbackWarning : response.Data.Warning + " " + rollbackWarning;
            }
            if (job.Command == "tag-elements" && exception is OperationCanceledException)
                response.Data = new ActionResultData
                {
                    Count = exception.Data["processedCount"] is int processed ? processed : 0,
                    Cancelled = true,
                    RolledBack = true,
                    Committed = false,
                    ElapsedMs = stopwatch.ElapsedMilliseconds,
                    Warning = exception.Data[WorksharingRollbackHelper.WarningDataKey] as string
                };
            // The text of a script error can hold script text or model content.
            if (job.Command is not ("execute-code" or "run-tool")) PluginLog.RequestError(job.JobId, job.Command, exception);
        }
        finally
        {
            application.DialogBoxShowing -= SuppressDialog;
            changes?.Dispose();
            if (job.Command == "open-document") application.Application.FailuresProcessing -= SuppressOpenWarnings;
            if (openAttempted && openWarningCount > 0) PluginLog.Info($"Closed {openWarningCount} Revit warnings while the model opened.");
        }
        response.DialogsSuppressed = dialogsSuppressed;
        if (job.Command == "show") response.ViewOpened = viewOpened;
        response.ActiveView = DocumentActions.CurrentView(application.ActiveUIDocument)?.Name ?? string.Empty;
        if (data?.NeedsConfirmation != true)
            ActivityRecorder.RecordAction(job,
                job.Command == "execute-code" && job.Action?.TransactionMode == "none" ? null : document,
                data, response, changes);
        else if (changes is not null && UndoRestorePolicy.ShouldRestore(true, false, false, null, true))
            // A confirmation preview rolls its transactions back, so the previous undo entry stays on top.
            UndoTracker.Restore(changes.UndoStateAtStart);
        responder.ActiveDocument = ReadCommandReader.ReadResponder(application).ActiveDocument;
        ribbonApproval?.Completed(response);
        if (managedCompleted is not null)
        {
            managedCompleted(response);
            return;
        }
        CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command,
            responder, job.CorrelationId).Write(response);
    }

    internal static int DismissOpenWarnings(FailuresProcessingEventArgs arguments, ICollection<string>? descriptions = null)
    {
        var accessor = arguments.GetFailuresAccessor();
        var count = 0;
        foreach (var warning in accessor.GetFailureMessages().Where(message => message.GetSeverity() == FailureSeverity.Warning))
        {
            descriptions?.Add(warning.GetDescriptionText());
            accessor.DeleteWarning(warning);
            count++;
        }
        arguments.SetProcessingResult(FailureProcessingResult.Continue);
        return count;
    }

    private static void ExecuteProcessModels(UIApplication application, ControlJobParseResult job, DateTimeOffset startedAt)
    {
        var stopwatch = Stopwatch.StartNew();
        ActionResultData? data = null;
        CommandResponse<ActionResultData> response;
        try
        {
            if (ReadOnlyMode || Environment.GetEnvironmentVariable("REVIT_MCP_BATCH_WORKER") == "1")
                throw new InvalidOperationException(PolicyProvider.ReadOnlyMessage);
            if (job.Error is not null) throw new ArgumentException(job.Error);
            var request = job.Action?.ProcessModels ?? throw new ArgumentException("process is required.");
            if (PolicyProvider.Refusal("process-models") is { } processRefusal) throw new InvalidOperationException(processRefusal);
            if (request.Code is not null && ConsentSession.ExecutionRefusal("process-models", ConsentSession.CurrentOrigin ?? JobOrigin.Http) is { } codeRefusal)
                throw new InvalidOperationException(codeRefusal);
            foreach (var stepRefusal in (request.Steps ?? []).Select(step => PolicyProvider.Refusal(step.Command)))
                if (stepRefusal is not null) throw new InvalidOperationException(stepRefusal);
            var paths = request.Paths ?? Directory.EnumerateFiles(request.Folder!, request.Pattern ?? "*.rvt",
                request.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
            if (paths.Count is < 1 or > 500) throw new ArgumentException("The source must resolve to 1 to 500 models.");
            foreach (var path in paths) DocumentPathValidator.Validate(path);
            if (paths.Select(path => path.Replace('/', '\\')).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Count)
                throw new ArgumentException("The source contains duplicate models.");
            if (request.Save?.Mode == "output_dir" ||
                request.Exports?.Any(export => export.Folder is null || export.Folder.Contains("{model}")) == true)
            {
                var collisions = ProcessOutputCollisions.Find(paths);
                if (collisions.Count > 0) throw new ArgumentException(ProcessOutputCollisions.FormatError(collisions));
            }
            var refused = new List<ProcessModelResult>();
            if (request.Save?.Mode == "in_place" && !request.DryRun)
            {
                var (writable, readOnly) = ProcessModelsJob.SelectWritableInPlacePaths(paths,
                    path => new FileInfo(path).IsReadOnly);
                refused = readOnly.Select(path => new ProcessModelResult
                { Path = path, Status = "refused", Error = "read-only file" }).ToList();
                paths = writable;
                if (paths.Count == 0)
                {
                    data = new ActionResultData { Models = refused, Total = refused.Count };
                    response = CommandResponse<ActionResultData>.Fail(job.Command,
                        "All source models were refused: read-only file.", stopwatch.ElapsedMilliseconds);
                    response.Data = data;
                    WriteProcessResponse(application, job, startedAt, response);
                    return;
                }
            }
            if (!request.DryRun && (request.Save?.Mode == "in_place" || request.Code is not null))
            {
                var identity = string.Join("\n", paths);
                var arguments = ProcessConfirmationArguments(request);
                var state = string.Join("\n", paths.Select(path => File.Exists(path)
                    ? $"{new FileInfo(path).Length}:{File.GetLastWriteTimeUtc(path).Ticks}" : "missing"));
                var confirmationText = request.Save?.Mode == "in_place"
                    ? "Save in place will overwrite these source models: " + string.Join(", ", paths)
                    : string.Empty;
                if (request.Code is not null)
                {
                    var code = request.Code.Code!;
                    if (confirmationText.Length > 0) confirmationText += "\n";
                    confirmationText += $"Run C# code (SHA-256 {DocumentConfirmationBinding.CodeHash(code)[..12]}, {code.Length} characters, transaction {request.Code.Transaction ?? "auto"}) in each of these models: " + string.Join(", ", paths);
                }
                if (request.ConfirmToken is null)
                {
                    data = new ActionResultData
                    {
                        NeedsConfirmation = true,
                        Models = refused,
                        Total = paths.Count + refused.Count,
                        ConfirmationText = confirmationText,
                        ConfirmToken = ConfirmationStore.Tokens.Issue("process-models", identity, arguments, state),
                        // The English texts have one form. The plural call lets other languages have more.
                        Summary = request.Save?.Mode != "in_place"
                            ? Loc.SourceN("Needs confirmation to run code on {0} models.", "Needs confirmation to run code on {0} models.", paths.Count)
                            : request.Code is null
                            ? Loc.SourceN("Needs confirmation to save {0} models in place.", "Needs confirmation to save {0} models in place.", paths.Count)
                            : Loc.SourceN("Needs confirmation to save {0} models in place and run code.", "Needs confirmation to save {0} models in place and run code.", paths.Count)
                    };
                    response = CommandResponse<ActionResultData>.Ok(job.Command, data, stopwatch.ElapsedMilliseconds);
                    WriteProcessResponse(application, job, startedAt, response);
                    return;
                }
                var confirmation = ConfirmationStore.Tokens.Consume(request.ConfirmToken, "process-models", identity, arguments, state);
                if (confirmation != DocumentConfirmationResult.Valid)
                    throw new InvalidOperationException(ConfirmationStore.Rejection(confirmation,
                        "The source models changed on disk after the preview (size or modification time). The confirmation token is used up; run the call again without confirm_token to get a new one."));
            }
            else if (request.ConfirmToken is not null && request.Save?.Mode != "in_place" && request.Code is null)
                throw new ArgumentException("confirm_token applies only to in_place saves or C# code.");
            data = new ActionResultData { Models = refused, DryRun = request.DryRun, Total = paths.Count + refused.Count };
            for (var index = 0; index < paths.Count; index++)
            {
                if (ResponseDelivery.CancellationRequested?.Invoke() == true)
                {
                    ProcessModelsResultAssembler.AppendCancelled(data.Models, paths, index);
                    data.Cancelled = true;
                    break;
                }
                var path = paths[index];
                data.CurrentIndex = data.Models.Count + 1;
                data.CurrentPath = path;
                WriteProcessResponse(application, job, startedAt,
                    CommandResponse<ActionResultData>.PartialResult(job.Command, data,
                        "Command accepted and running.", stopwatch.ElapsedMilliseconds));
                var model = ProcessOneModel(application, job, request, path, paths);
                data.Models.Add(model);
                WriteProcessResponse(application, job, startedAt,
                    CommandResponse<ActionResultData>.PartialResult(job.Command, data,
                        "Command accepted and running.", stopwatch.ElapsedMilliseconds));
                if (model.Status == "failed" && request.StopOnError) break;
            }
            data.Done = data.Models.Count(model => model.Status == "done");
            data.Failed = data.Models.Count(model => model.Status == "failed");
            data.SkippedCount = data.Models.Count(model => model.Status == "skipped");
            data.Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
            {
                Command = "process-models",
                Count = data.Done.Value,
                ProcessTotal = paths.Count,
                ProcessFailed = (int)data.Failed!,
                ProcessSkipped = data.SkippedCount.Value,
                ProcessCancelled = data.Models.Count(model => model.Status == "cancelled"),
                DryRun = request.DryRun
            });
            if (data.Cancelled == true) data.Summary += " " + Loc.Source("Cancelled before the next model; completed changes remain committed.");
            response = (int)data.Failed! > 0 || data.Cancelled == true
                ? CommandResponse<ActionResultData>.PartialResult(job.Command, data, data.Summary, stopwatch.ElapsedMilliseconds)
                : CommandResponse<ActionResultData>.Ok(job.Command, data, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception)
        {
            response = CommandResponse<ActionResultData>.Fail(job.Command, exception.Message, stopwatch.ElapsedMilliseconds);
            response.Error = exception.Message;
            // A script can run on each model, and its error text can hold script text.
            if (!ConsentSession.ContainsCode(job)) PluginLog.RequestError(job.JobId, job.Command, exception);
        }
        if (data?.NeedsConfirmation != true)
            ActivityRecorder.RecordAction(job, null, data, response, null);
        WriteProcessResponse(application, job, startedAt, response);
    }

    private static string ProcessConfirmationArguments(ProcessModelsJob request)
    {
        var token = request.ConfirmToken;
        try
        {
            request.ConfirmToken = null;
            using var stream = new MemoryStream();
            new DataContractJsonSerializer(typeof(ProcessModelsJob)).WriteObject(stream, request);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        finally { request.ConfirmToken = token; }
    }

    private static void WriteProcessResponse(UIApplication application, ControlJobParseResult job,
        DateTimeOffset startedAt, CommandResponse<ActionResultData> response)
    {
        response.ActiveView = DocumentActions.CurrentView(application.ActiveUIDocument)?.Name ?? string.Empty;
        CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command,
            ReadCommandReader.ReadResponder(application), job.CorrelationId).Write(response);
    }

    private static ProcessModelResult ProcessOneModel(UIApplication application, ControlJobParseResult job,
        ProcessModelsJob request, string path, IReadOnlyCollection<string> sources)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ProcessModelResult { Path = path };
        var dismissedMessages = new List<string>();
        Document? document = null;
        ChangeCapture? changes = null;
        TransactionGroup? group = null;
        string? undoName = null;
        var failures = new ActionFailures();
        void SuppressDialog(object? sender, DialogBoxShowingEventArgs arguments) =>
            SuppressTaskDialog(arguments, dismissedMessages);
        void SuppressWarnings(object? sender, FailuresProcessingEventArgs arguments) =>
            DismissOpenWarnings(arguments, dismissedMessages);
        application.DialogBoxShowing += SuppressDialog;
        application.Application.FailuresProcessing += SuppressWarnings;
        try
        {
            if (application.Application.Documents.Cast<Document>().Any(item =>
                DocumentPathValidator.SamePath(item.PathName, path)))
            {
                result.Status = "skipped";
                result.Error = "The model is already open in this Revit session.";
                return result;
            }
            var opening = request.Open ?? new ControlJobContract();
            var (openedDocument, openedResult) = DocumentActions.OpenForProcessing(application, new ActionJobContract
            {
                DocumentPath = path,
                Mode = opening.Mode ?? "detached",
                Worksets = opening.Worksets ?? "all",
                WorksetsOpenNames = opening.WorksetsOpen,
                WorksetsCloseNames = opening.WorksetsClose,
                Audit = opening.Audit ?? false
            });
            document = openedDocument;
            result.Opened = new ProcessModelOpenedResult
            {
                Mode = openedResult.OpenedAs ?? opening.Mode ?? "detached",
                Worksets = openedResult.WorksetsOpen ?? [],
                Audited = openedResult.Audited ?? false,
                WorksetPatternsUnmatched = openedResult.WorksetPatternsUnmatched ?? [],
                Warning = openedResult.Warning
            };
            var save = request.Save ?? new ProcessSaveJob();
            save.EnsureInPlaceAllowed(document.IsWorkshared);
            var sourceFileName = Path.GetFileName(path.Replace('/', '\\'));
            var saveTarget = save.Mode == "output_dir" ? Path.Combine(save.OutputDir!, sourceFileName) : path;
            if (save.Mode == "output_dir" && sources.Any(source => DocumentPathValidator.SamePath(source, saveTarget)))
                throw new InvalidOperationException("The save target matches a source model.");
            changes = ChangeCapture.Start(application.Application, document);
            if (request.Steps is not null || request.Code is not null)
            {
                group = new TransactionGroup(document, "MCP process model");
                if (group.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("Could not start the model transaction group.");
            }
            if (request.Steps is not null)
            {
                var batch = ActionJobParser.Parse("batch", new ControlJobContract { Steps = request.Steps }).Action!;
                result.Steps = BatchActionExecutor.Execute(document, null, batch, failures, job.ClientName);
                if (result.Steps.FailedStep.HasValue)
                    throw new InvalidOperationException(result.Steps.Steps?.LastOrDefault()?.Error ?? "Model steps failed.");
            }
            if (request.Code is not null)
            {
                var codeAction = new ActionJobContract
                {
                    Code = request.Code.Code,
                    TransactionMode = request.Code.Transaction ?? "auto",
                    DryRun = request.DryRun
                };
                var code = CodeExecution.Execute(application, document, null, codeAction, failures, job.ClientName, job.JobId, processModels: true);
                result.Code = new ProcessModelCodeResult
                {
                    ReturnValue = code.ReturnValue,
                    ReturnValueMarker = Guid.NewGuid().ToString("N"),
                    Log = code.Log ?? [],
                    LogOmittedCount = code.LogOmittedCount,
                    DocumentReceipts = code.DocumentReceipts,
                    Warning = code.Warning
                };
                if (code.CodeError is not null) throw new InvalidOperationException(code.CodeError);
            }
            var modelName = Path.GetFileNameWithoutExtension(path.Replace('/', '\\'));
            if (request.Exports is not null)
            {
                result.Exports = [];
                foreach (var export in request.Exports)
                {
                    var baseFolder = request.Save?.OutputDir ?? Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitModelMcp", "exports");
                    var folder = export.Folder is null
                        ? Path.Combine(baseFolder, modelName)
                        : export.Folder.Replace("{model}", modelName);
                    var parsed = ActionJobParser.Parse("export", new ControlJobContract
                    {
                        Format = export.Format,
                        Views = export.Views,
                        Sheets = export.Sheets,
                        SheetSet = export.SheetSet,
                        AllSheets = export.AllSheets,
                        Folder = folder,
                        ExportOptions = export.ExportOptions,
                        Overwrite = export.Overwrite
                    });
                    if (parsed.Error is not null) throw new ArgumentException(parsed.Error);
                    var exportAction = parsed.Action!;
                    exportAction.DryRun = request.DryRun;
                    result.Exports.Add(ExecuteStep(document, null, "export", exportAction, failures,
                        job.ClientName, out _));
                }
            }
            if (group is not null)
            {
                if (request.DryRun)
                {
                    if (group.RollBack() != TransactionStatus.RolledBack)
                        throw new InvalidOperationException("Could not roll back the model preview.");
                    MarkProcessBatchRolledBack(result.Steps, document.Title, true);
                    if (result.Code?.DocumentReceipts is { Count: > 0 } previewReceipts)
                        previewReceipts[0].Outcome = "rolledBack";
                }
                else
                {
                    undoName = ActionSummaryBuilder.BuildGroupName(job.ClientName,
                        string.Format(CultureInfo.CurrentCulture, Loc.T("Process {0}", "undo entry"), modelName));
                    group.SetName(undoName);
                    if (group.Assimilate() != TransactionStatus.Committed)
                        throw new InvalidOperationException("Could not commit the model changes.");
                }
            }
            if (!request.DryRun && save.Mode is ("output_dir" or "in_place"))
            {
                if (save.Mode == "output_dir")
                    Directory.CreateDirectory(save.OutputDir!);
                DocumentActions.SaveForProcessing(application, document,
                    save.Mode == "output_dir" ? saveTarget : null, save.Compact ?? true, save.Overwrite);
                result.Saved = saveTarget;
            }
            result.Status = "done";
        }
        catch (Exception exception)
        {
            result.Error = exception.Message;
            if (group?.GetStatus() == TransactionStatus.Started)
            {
                try
                {
                    if (group.RollBack() != TransactionStatus.RolledBack)
                        throw new InvalidOperationException("Could not roll back the model changes.");
                    if (result.Code?.DocumentReceipts is { Count: > 0 } failedReceipts)
                        failedReceipts[0].Outcome = "rolledBack";
                    MarkProcessBatchRolledBack(result.Steps, document?.Title ?? string.Empty, request.DryRun);
                }
                catch (Exception rollbackException)
                {
                    result.Error += " Rollback failed: " + rollbackException.Message;
                    if (result.Code?.DocumentReceipts is { Count: > 0 } uncertainReceipts)
                        uncertainReceipts[0].Outcome = "unknown";
                }
            }
            result.Status = "failed";
        }
        finally
        {
            void Cleanup(string step, bool critical, Action action)
            {
                try { action(); }
                catch (Exception exception)
                {
                    var sentence = $"Cleanup failed ({step}): {exception.Message}";
                    if (critical)
                    {
                        result.Status = "failed";
                        result.Error = result.Error is null ? sentence : result.Error + " " + sentence;
                    }
                    else
                        (result.Warnings ??= []).Add(sentence);
                }
            }
            Cleanup("transaction group", false, () => group?.Dispose());
            dismissedMessages.AddRange(failures.WarningsDismissed);
            if (document is not null)
            {
                Cleanup("activity record", false, () =>
                {
                    var activity = new ActionResultData
                    {
                        Title = document.Title,
                        DryRun = request.DryRun,
                        UndoName = undoName,
                        Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
                        {
                            Command = "process-models",
                            DocumentTitle = document.Title,
                            DryRun = request.DryRun
                        })
                    };
                    var activityResponse = result.Status == "done"
                        ? CommandResponse<ActionResultData>.Ok(job.Command, activity, stopwatch.ElapsedMilliseconds)
                        : CommandResponse<ActionResultData>.Fail(job.Command, result.Error ?? "Model processing failed.", stopwatch.ElapsedMilliseconds);
                    ActivityRecorder.RecordAction(job, document, activity, activityResponse, changes);
                });
            }
            Cleanup("change capture", false, () => changes?.Dispose());
            if (document is not null)
                Cleanup("close", true, () => DocumentActions.CloseForProcessing(application, document));
            Cleanup("dialog handler", true, () => application.DialogBoxShowing -= SuppressDialog);
            Cleanup("warning handler", true, () => application.Application.FailuresProcessing -= SuppressWarnings);
            result.DialogsDismissed = ProcessDialogSummary.FromMessages(dismissedMessages);
            result.ElapsedMs = stopwatch.ElapsedMilliseconds;
        }
        return result;
    }

    private static void MarkProcessBatchRolledBack(ActionResultData? steps, string documentTitle, bool preview)
    {
        if (steps is null) return;
        steps.Committed = false;
        steps.RolledBack = true;
        steps.UndoName = null;
        steps.DryRun = preview;
        if (preview) steps.Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
        {
            Command = "batch",
            DocumentTitle = documentTitle,
            DryRun = true,
            BatchStepCount = steps.Steps?.Count ?? 0
        });
        foreach (var step in steps.Steps ?? [])
        {
            step.RolledBack = true;
            if (step.Data is not null) step.Data.RolledBack = true;
        }
    }

    private static void ExecuteFamilies(UIApplication application, ControlJobParseResult job, DateTimeOffset startedAt)
    {
        var stopwatch = Stopwatch.StartNew();
        var dialogsSuppressed = new List<string>();
        Document? document = null;
        FamilyEditData? result = null;
        ChangeCapture? changes = null;
        void SuppressDialog(object? sender, DialogBoxShowingEventArgs arguments)
        {
            SuppressTaskDialog(arguments, dialogsSuppressed);
        }
        application.DialogBoxShowing += SuppressDialog;
        CommandResponse<FamilyEditData>? response = null;
        try
        {
            if (ReadOnlyMode || Environment.GetEnvironmentVariable("REVIT_MCP_BATCH_WORKER") == "1")
                throw new InvalidOperationException(PolicyProvider.ReadOnlyMessage);
            if (PolicyProvider.Refusal("edit-families") is { } familiesRefusal) throw new InvalidOperationException(familiesRefusal);
            if (job.Error is not null) throw new ArgumentException(job.Error);
            document = ResolveDocument(application, job.TargetDocument);
            changes = ChangeCapture.Start(application.Application, document);
            var action = job.Action ?? throw new ArgumentException("Missing family arguments.");
            ActionJobParser.ValidateFamilyMode(action, document.IsFamilyDocument);
            var output = CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command,
                ReadCommandReader.ReadResponder(application, document), job.CorrelationId);
            output.Write(CommandResponse<string>.PartialResult(job.Command, "accepted", "Command accepted and running.", stopwatch.ElapsedMilliseconds));
            var failures = new ActionFailures();
            result = FamilyEditor.Execute(document, action, failures, application, job.ClientName);
            var failed = !result.Committed && result.FailedFamily is not null;
            var error = failed ? result.Families.First(family => family.Status == "failed").Reason ?? "Family edit failed." : null;
            response = failed
                ? CommandResponse<FamilyEditData>.Fail(job.Command, error!, stopwatch.ElapsedMilliseconds)
                : CommandResponse<FamilyEditData>.Ok(job.Command, result, stopwatch.ElapsedMilliseconds);
            response.Data = result;
            response.Error = error;
            response.DialogsSuppressed = dialogsSuppressed;
            response.WarningsDismissed = failures.WarningsDismissed;
            output.Write(response);
        }
        catch (Exception exception)
        {
            response = CommandResponse<FamilyEditData>.Fail(job.Command, exception.Message, stopwatch.ElapsedMilliseconds);
            response.Error = exception.Message;
            response.DialogsSuppressed = dialogsSuppressed;
            CommandResponseFileWriter.Create(startedAt.LocalDateTime, job.Command,
                ReadCommandReader.ReadResponder(application, document), job.CorrelationId).Write(response);
            PluginLog.RequestError(job.JobId, job.Command, exception);
        }
        finally
        {
            application.DialogBoxShowing -= SuppressDialog;
            changes?.Dispose();
        }
        ActivityRecorder.RecordFamilyEdit(job, document, result, response!, changes);
    }

    [DataContract]
    private sealed class CallDialogProgress
    {
        [DataMember(Name = "state")] public string State { get; init; } = "waiting_dialog";
        [DataMember(Name = "dialog")] public required BatchDialogRecord Dialog { get; init; }
    }

    private sealed class CallDialogs : IDisposable
    {
        [ThreadStatic] private static CallDialogs? _current;
        private readonly Action<BatchDialogRecord> _publish;
        private readonly CallDialogs? _previous;
        private readonly CancellationTokenSource _captureCancellation = new();
        private readonly List<Task> _captures = [];
        private readonly ScopedCallHandlers _handlers;
        private readonly List<BatchDialogRecord> _records = [];
        private bool _finished;
        private readonly object _sync = new();
        public IReadOnlyList<BatchDialogRecord> Records { get { lock (_sync) return _records.ToList(); } }

        public CallDialogs(UIApplication application, Action<BatchDialogRecord> publish)
        {
            _publish = publish;
            _previous = _current;
            _current = this;
            _handlers = new ScopedCallHandlers(() => application.DialogBoxShowing += OnDialog,
                () => application.DialogBoxShowing -= OnDialog);
        }

        private void OnDialog(object? sender, DialogBoxShowingEventArgs arguments)
        {
            if (_current != this) return;
            var record = new BatchDialogRecord
            {
                DialogId = arguments.DialogId ?? string.Empty,
                Type = arguments.GetType().Name,
                Message = BatchDialogText.Cap(arguments switch
                {
                    TaskDialogShowingEventArgs task => task.Message,
                    MessageBoxShowingEventArgs box => box.Message,
                    _ => null
                }),
                Decision = "unknown",
                ModelPath = string.Empty,
                Phase = "execute",
                TimeUtc = DateTimeOffset.UtcNow.ToString("O")
            };
            var decision = BatchDialogPolicy.Decide(record.DialogId, record.Type);
            if (decision.Allowed && decision.OverrideResult is int result && arguments.OverrideResult(result))
            {
                lock (_sync) _records.Add(record with { Decision = "allowed", Result = result });
                return;
            }
            int index;
            lock (_sync)
            {
                index = _records.Count;
                _records.Add(record);
            }
            _publish(record);
            var threadId = NativeDialogReader.CurrentThreadId;
            var existing = NativeDialogReader.VisibleWindows(threadId);
            _captures.Add(Task.Run(async () =>
            {
                try
                {
                    for (var attempt = 0; attempt < 50; attempt++)
                    {
                        _captureCancellation.Token.ThrowIfCancellationRequested();
                        var window = NativeDialogReader.FindNewWindow(threadId, existing);
                        if (window != IntPtr.Zero)
                        {
                            var (message, buttons) = BatchDialogText.Parse(NativeDialogReader.Read(window));
                            var captured = record with { Message = message ?? record.Message, Buttons = buttons.ToList() };
                            lock (_sync) _records[index] = captured;
                            _publish(captured);
                            return;
                        }
                        await Task.Delay(100, _captureCancellation.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    PluginLog.Debug($"The text of a Revit dialog could not be read ({exception.GetType().Name}).");
                }
            }));
        }

        public void Finish()
        {
            if (_finished) return;
            _finished = true;
            _handlers.Dispose();
            _current = _previous;
            _captureCancellation.Cancel();
            Task.WhenAll(_captures).GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            Finish();
            _captureCancellation.Dispose();
        }
    }

    private static void SuppressTaskDialog(DialogBoxShowingEventArgs arguments, List<string> dialogsSuppressed)
    {
        var decision = BatchDialogPolicy.Decide(arguments.DialogId, arguments.GetType().Name);
        if (decision.Allowed && decision.OverrideResult is int result && arguments.OverrideResult(result))
            dialogsSuppressed.Add(arguments is TaskDialogShowingEventArgs dialog ? dialog.Message : arguments.DialogId);
    }

    private static ActionResultData ExportFiles(Document document, ActionJobContract action)
    {
        if (document.IsFamilyDocument) throw new ArgumentException("File export requires a project document.");
        var request = action.Export;
        request.Validate();
        if (request.Format == "ifc")
            request.Options.ValidateIfcVersion(document.Application.VersionNumber, Enum.GetNames(typeof(IFCVersion)));
        var folder = request.Folder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitModelMcp", "exports",
            FileExportJob.FileName(document.Title, "tmp")[..^4], DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ"));
        var options = request.Options;
        var selected = new List<View>();
        void Add(View view)
        {
            if (view.IsTemplate || request.Format is "pdf" or "dwg" && !view.CanBePrinted)
                throw new ArgumentException($"View '{view.Name}' cannot be printed.");
            if (selected.All(existing => existing.Id != view.Id)) selected.Add(view);
        }
        foreach (var reference in request.Views ?? [])
            Add(ReadCommandReader.FindView(document, reference) ?? throw new ArgumentException($"View '{reference}' was not found."));
        using var sheetCollector = new FilteredElementCollector(document).OfClass(typeof(ViewSheet));
        var allSheets = sheetCollector.Cast<ViewSheet>().Where(sheet => !sheet.IsTemplate).ToList();
        foreach (var reference in request.Sheets ?? [])
        {
            var sheet = ViewReferenceMatcher.Find(allSheets, reference,
                item => RevitValueReader.GetId(item.Id), item => item.Name,
                item => item.SheetNumber, item => item.ViewType.ToString(), ReadCommandReader.SheetCollectionName);
            Add(sheet ?? throw new ArgumentException($"Sheet '{reference}' was not found."));
        }
        if (request.SheetSet is not null)
        {
            using var sets = new FilteredElementCollector(document).OfClass(typeof(ViewSheetSet));
            var set = sets.Cast<ViewSheetSet>().FirstOrDefault(item => item.Name == request.SheetSet)
                ?? throw new ArgumentException($"Sheet set '{request.SheetSet}' was not found.");
            foreach (View view in set.Views) Add(view);
        }
        if (request.AllSheets) foreach (var sheet in allSheets) Add(sheet);
        if (request.Format == "csv")
        {
            if (request.Views is null)
            {
                using var schedules = new FilteredElementCollector(document).OfClass(typeof(ViewSchedule));
                foreach (var schedule in schedules.Cast<ViewSchedule>().Where(item => !item.IsTemplate &&
                    !item.IsTitleblockRevisionSchedule && !item.IsInternalKeynoteSchedule)) Add(schedule);
            }
            if (selected.Any(view => view is not ViewSchedule))
                throw new ArgumentException("CSV targets must be schedules.");
        }
        if (request.Format == "ifc" && selected.Count > 1)
            throw new ArgumentException("IFC accepts at most one view.");
        if (request.Format is "pdf" or "dwg" && selected.Count == 0)
            throw new ArgumentException("No printable targets were resolved.");
        var extension = request.Format;
        var planned = request.Format switch
        {
            "ifc" => new List<string> { FileExportJob.FileName(options.FileName ?? document.Title, extension) },
            "pdf" when options.Combine ?? true => [FileExportJob.FileName(options.FileName ?? document.Title, extension)],
            _ => selected.Select(view => FileExportJob.FileName(
                view is ViewSheet sheet && options.Naming != "view_name" ? $"{sheet.SheetNumber}_{sheet.Name}" : view.Name,
                extension)).ToList()
        };
        if (planned.Count != planned.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new ArgumentException("Export targets produce duplicate file names.");
        if (Directory.Exists(folder) && !request.Overwrite && planned.Any(name => File.Exists(Path.Combine(folder, name))))
            throw new ArgumentException("An export file already exists; set overwrite=true.");
        if (request.Overwrite && !action.DryRun)
        {
            var locked = FileExportJob.FirstUnwritable(planned.Select(name => Path.Combine(folder, name)));
            if (locked is not null)
                throw new IOException($"'{Path.GetFileName(locked)}' is open in another program or is read-only. Close it and repeat the export.");
        }
        if (action.ConfirmOverwrites)
        {
            var paths = planned.Select(name => Path.Combine(folder, name)).ToList();
            var existing = paths.Where(File.Exists).ToList();
            if (action.ConfirmToken is not null || request.Overwrite && !action.DryRun && existing.Count > 0)
            {
                var gate = ConfirmationStore.Gate("export",
                    DocumentConfirmationBinding.Identity(document.PathName, document.Title),
                    request.ConfirmationArguments(paths, selected.Select(view => RevitValueReader.GetId(view.Id)), action.DryRun),
                    DocumentConfirmationBinding.FileState(paths), action.ConfirmToken,
                    "Exporting will overwrite these existing files: " + string.Join(", ", existing),
                    $"Needs confirmation to overwrite {existing.Count} export files.",
                    "The export targets changed on disk after the preview (size or modification time). The confirmation token is used up; repeat the call without confirm_token to get a new one.");
                if (gate is not null) return gate;
            }
        }
        var result = new ActionResultData
        {
            Folder = folder,
            Files = planned.Select(name => new ExportedFile { Name = name }).ToList(),
            Targets = selected.Select(view => view is ViewSheet sheet ? $"{sheet.SheetNumber}: {sheet.Name}" : view.Name).ToList(),
            Skipped = new List<string>(),
            DryRun = action.DryRun,
            ElapsedMs = 0,
            Summary = $"{(action.DryRun ? "Would export" : "Exported")} {planned.Count} {request.Format.ToUpperInvariant()} file(s) from {document.Title}."
        };
        if (action.DryRun) return result;
        Directory.CreateDirectory(folder);
        var pathsToWrite = planned.Select(name => Path.Combine(folder, name)).ToList();
        var before = FileExportJob.CaptureState(pathsToWrite);
        void RefuseUnchangedFile(string path)
        {
            if (FileExportJob.IsUnchanged(before, path))
                throw new InvalidOperationException($"Export did not replace '{Path.GetFileName(path)}'; the existing file is unchanged.");
        }
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (request.Format == "pdf")
            {
                foreach (var group in (options.Combine ?? true) ? new[] { selected } : selected.Select(view => new List<View> { view }))
                {
                    var name = planned[(options.Combine ?? true) ? 0 : selected.IndexOf(group[0])];
                    using var pdf = new PDFExportOptions
                    {
                        Combine = true,
                        FileName = Path.GetFileNameWithoutExtension(name),
                        ColorDepth = options.Color switch
                        {
                            "grayscale" => ColorDepthType.GrayScale,
                            "black_line" => ColorDepthType.BlackLine,
                            _ => ColorDepthType.Color
                        },
                        ZoomType = ZoomType.Zoom,
                        ZoomPercentage = options.ZoomPercent ?? 100,
                        HideCropBoundaries = options.HideCropBoundaries ?? true,
                        HideScopeBoxes = options.HideScopeBoxes ?? true
                    };
                    if (!document.Export(folder, group.Select(view => view.Id).ToList(), pdf))
                        throw new InvalidOperationException($"PDF export failed for '{name}'.");
                }
            }
            else if (request.Format == "dwg")
            {
                var setup = options.Setup;
                using var dwg = setup is null ? new DWGExportOptions() : DWGExportOptions.GetPredefinedOptions(document, setup)
                    ?? throw new ArgumentException($"DWG setup '{setup}' was not found.");
                dwg.MergedViews = options.MergedViews ?? false;
                if (options.FileVersion is not null)
                {
                    if (!Enum.TryParse<ACADVersion>(options.FileVersion, true, out var version) || !Enum.IsDefined(typeof(ACADVersion), version))
                        throw new ArgumentException("file_version is invalid.");
                    dwg.FileVersion = version;
                }
                for (var index = 0; index < selected.Count; index++)
                    if (!document.Export(folder, Path.GetFileNameWithoutExtension(planned[index]), [selected[index].Id], dwg))
                        throw new InvalidOperationException($"DWG export failed for '{planned[index]}'.");
            }
            else if (request.Format == "ifc")
            {
                using var ifc = new IFCExportOptions
                {
                    FileVersion = Enum.Parse<IFCVersion>(options.Version ?? "IFC2x3CV2"),
                    FilterViewId = selected.Count == 1 ? selected[0].Id : ElementId.InvalidElementId,
                    ExportBaseQuantities = options.ExportBaseQuantities ?? true,
                    SpaceBoundaryLevel = options.SpaceBoundaries ?? 0,
                    WallAndColumnSplitting = options.SplitWallsByLevel ?? false
                };
                using var scope = selected.Count == 1
                    ? new FilteredElementCollector(document, selected[0].Id)
                    : new FilteredElementCollector(document);
                var hasModelElements = scope.WhereElementIsNotElementType().Any(element =>
                {
                    var kind = element switch
                    {
                        RevitLinkInstance => IfcExportElementKind.Link,
                        ImportInstance => IfcExportElementKind.Import,
                        SpatialElement => IfcExportElementKind.Spatial,
                        CurveElement => IfcExportElementKind.Curve,
                        BasePoint or InternalOrigin or ReferencePoint => IfcExportElementKind.ReferencePoint,
                        Autodesk.Revit.DB.Architecture.TopographySurface => IfcExportElementKind.Terrain,
#if REVIT2024_OR_GREATER
                        Toposolid => IfcExportElementKind.Terrain,
#endif
#if REVIT2025_OR_GREATER
                        FaceToposolid => IfcExportElementKind.Terrain,
#endif
                        DatumPlane or SketchPlane or Sketch => IfcExportElementKind.Construction,
                        PointCloudInstance => IfcExportElementKind.PointCloud,
                        Group or PartMaker => IfcExportElementKind.Container,
                        _ => IfcExportElementKind.Physical
                    };
#if REVIT2023_OR_GREATER
                    if (element is Autodesk.Revit.DB.Structure.AnalyticalElement)
                        kind = IfcExportElementKind.Construction;
#endif
                    return IfcFileValidation.IsPhysicalModelElement(kind,
                        element.Category?.CategoryType == CategoryType.Model, element.ViewSpecific) &&
                        element.get_BoundingBox(null) is not null;
                });
                using var temporaryUndoState = UndoTracker.BeginTemporary();
                using var transaction = new Transaction(document, "MCP IFC export");
                transaction.Start();
                try
                {
                    if (!document.Export(folder, Path.GetFileNameWithoutExtension(planned[0]), ifc)) throw new InvalidOperationException("IFC export failed.");
                }
                finally { transaction.RollBack(); }
                var path = Path.Combine(folder, planned[0]);
                if (!File.Exists(path))
                    throw new InvalidOperationException($"Export did not produce '{planned[0]}'.");
                using var reader = File.OpenText(path);
                IfcFileValidation.RequireBuildingElements(reader, hasModelElements);
            }
            else
            {
                for (var index = 0; index < selected.Count; index++)
                {
                    var schedule = (ViewSchedule)selected[index];
                    using var csvOptions = new ViewScheduleExportOptions
                    {
                        FieldDelimiter = options.Delimiter ?? ",",
                        TextQualifier = ExportTextQualifier.DoubleQuote,
                        HeadersFootersBlanks = options.GroupHeaders ?? false,
                        Title = options.Title ?? false,
                        ColumnHeaders = options.Headers == false ? ExportColumnHeaders.None :
                            options.GroupHeaders == true ? ExportColumnHeaders.MultipleRows : ExportColumnHeaders.OneRow
                    };
                    schedule.Export(folder, planned[index], csvOptions);
                    var path = Path.Combine(folder, planned[index]);
                    RefuseUnchangedFile(path);
                    using var reader = new StreamReader(path, Encoding.Default, true);
                    var contents = reader.ReadToEnd();
                    reader.Close();
                    File.WriteAllText(path, CsvSanitizer.Neutralize(contents, csvOptions.FieldDelimiter[0]), new UTF8Encoding(true));
                }
            }
            foreach (var file in result.Files!)
            {
                var path = Path.Combine(folder, file.Name);
                if (!File.Exists(path) || new FileInfo(path).Length == 0)
                    throw new InvalidOperationException($"Export did not produce '{file.Name}'.");
                RefuseUnchangedFile(path);
                file.SizeBytes = new FileInfo(path).Length;
            }
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(FileExportJob.FailureMessage(exception.Message, pathsToWrite, before), exception);
        }
        result.ElapsedMs = stopwatch.ElapsedMilliseconds;
        return result;
    }

    internal static Document ResolveDocument(UIApplication application, string? reference)
    {
        if (reference is null)
            return application.ActiveUIDocument?.Document
                   ?? throw new InvalidOperationException("No active Revit document.");

        return JobTargetMatcher.ResolveDocument(OpenDocuments(application), reference, Describe);
    }

    /// <summary>The open documents that a reference names: exact matches first, partial matches only without them.</summary>
    internal static List<Document> FindDocuments(UIApplication application, string reference) =>
        JobTargetMatcher.FindDocuments(OpenDocuments(application), reference, Describe);

    private static IEnumerable<Document> OpenDocuments(UIApplication application) =>
        application.Application.Documents.Cast<Document>().Where(document => document.IsValidObject);

    private static (string? Title, string? Path, string? DocumentId) Describe(Document document) =>
        (document.Title, document.PathName, ReadCommandReader.DocumentId(document));

    internal static ActionResultData ExecuteStep(Document document, UIDocument? uiDocument, string command,
        ActionJobContract action, ActionFailures failures, string clientName, out bool viewOpened,
        bool wrapGroup = true)
    {
        viewOpened = false;
        if (PolicyProvider.Refusal(command) is { } refusal) throw new InvalidOperationException(refusal);
        if (command == "undo-last") return ExecuteUndoLast(document, uiDocument);
        if (command == "export-nwc")
        {
            var exportResult = NwcExporter.Execute(document, action);
            if (exportResult.NeedsConfirmation != true)
                exportResult.Summary = BuildSummary(command, action, exportResult, document.Title, null);
            return exportResult;
        }
        if (command == "export") return ExportFiles(document, action);
        if (command == "align-link-datums")
            return AlignLinkDatums.Execute(document, action.DatumOptions!, action.DryRun, failures, clientName);
        if (command == "set-view-visibility")
            return ViewVisibility.Execute(document, action.Visibility!, action.DryRun, failures, clientName);
        if (command == "remove-links")
            return LinkRemoval.Execute(document, action.LinkRemoval!, action.DryRun, failures, clientName, action.ConfirmToken);
        if (command is "select" or "show" or "isolate" && uiDocument is null)
            throw new InvalidOperationException($"Cannot run '{command}' on '{document.Title}' because it is not the active document; activate it in Revit first.");
        var ids = (command == "isolate" && action.Reset) || (command is "tag-elements" or "create-schedule") ? [] : ResolveIds(document, action.ElementIds);
        if (command is "select" or "show")
        {
            var viewStopwatch = Stopwatch.StartNew();
            if (command == "show")
            {
                viewOpened = OpenViewForElements(uiDocument!, ids);
                DocumentActions.ZoomActiveView(uiDocument!, "elements", ids.Select(RevitValueReader.GetId).ToList());
            }
            var selecting = command == "select" || action.Select;
            if (selecting) uiDocument!.Selection.SetElementIds(ids);
            var viewData = new ActionResultData
            {
                Count = selecting ? uiDocument!.Selection.GetElementIds().Count : ids.Count,
                ElapsedMs = command == "show" ? viewStopwatch.ElapsedMilliseconds : null
            };
            viewData.Summary = BuildSummary(command, action, viewData, document.Title, ids);
            return viewData;
        }

        var skips = new SkippedByReason();
        var transform = TransformSkipPolicy.Supports(command, action.Copy);
        var requestedCount = ids.Count;
        if (transform)
        {
            var free = new List<ElementId>();
            foreach (var id in ids)
            {
                var element = document.GetElement(id)!;
                var reason = TransformSkipPolicy.ClassifyBefore(element.Pinned, element.GroupId != ElementId.InvalidElementId);
                if (reason is null) free.Add(id);
                else TransformSkipPolicy.Add(skips, reason.Value, RevitValueReader.GetId(id));
            }
            if (free.Count == 0) throw new InvalidOperationException(TransformSkipPolicy.NoneChangedMessage(command, requestedCount, skips));
            ids = free;
            action.ElementIds = ids.Select(RevitValueReader.GetId).ToList();
        }
        var preflight = ActionPreflight.Run(document, command, action, ids);
        if (GroupSkipPolicy.Supports(command) && preflight is { InGroup.Count: > 0 })
        {
            skips.InGroup.AddRange(preflight.InGroup.Where(id => !skips.InGroup.Contains(id)));
            ids = ids.Where(id => !preflight.InGroup.Contains(RevitValueReader.GetId(id))).ToList();
            action.ElementIds = ids.Select(RevitValueReader.GetId).ToList();
        }
        skips.InGroup.Sort();
        var group = wrapGroup || command == "move" && action.DryRun
            ? new TransactionGroup(document, "MCP action") : null;
        if (group is not null && group.Start() != TransactionStatus.Started)
            throw new InvalidOperationException("Could not start the action transaction group.");
        var changedElementCount = 0;
        void CountChanges(object? sender, Autodesk.Revit.DB.Events.DocumentChangedEventArgs arguments)
        {
            if (arguments.Operation != Autodesk.Revit.DB.Events.UndoOperation.TransactionCommitted) return;
            if (!document.Equals(arguments.GetDocument())) return;
            changedElementCount += arguments.GetAddedElementIds().Count + arguments.GetModifiedElementIds().Count
                + arguments.GetDeletedElementIds().Count;
        }
        // UI-only commands (isolation, graphic overrides) never change elements, so an empty commit is normal for them.
        var counting = NoChangeGuardPolicy.Applies(command, action.DryRun, group is not null);
        var trackingUndo = group is not null && !action.DryRun && NoChangeGuardPolicy.TracksUndoByChanges(command);
        if (counting || trackingUndo) document.Application.DocumentChanged += CountChanges;
        try
        {
            using var transaction = new Transaction(document, "revit_" + command.Replace('-', '_'));
            if (transaction.Start() != TransactionStatus.Started)
                throw new InvalidOperationException("Could not start the action transaction.");
            transaction.SetFailureHandlingOptions(transaction.GetFailureHandlingOptions()
                .SetFailuresPreprocessor(failures).SetClearAfterRollback(true));
            try
            {
                var before = ActionVerifier.CaptureBefore(document, command, action, ids);
                var poses = transform ? ids.Select(id => ActionVerifier.Pose(document.GetElement(id)!)).ToList() : null;
                // Revit removes more elements at commit (empty groups, dimensions) than Delete returns.
                var deletionSnapshot = command == "delete" && !action.DryRun ? SnapshotElementIds(document) : null;
                var data = Mutate(document, uiDocument, command, action, ids, preflight);
                // Move previews process commit-time failures inside a group that is rolled back.
                if (command == "move")
                {
                    document.Regenerate();
                    if (transaction.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException(failures.Message ?? "The move transaction was rolled back.");
                }
                var changedIds = ids;
                if (poses is not null)
                {
                    if (command != "move") document.Regenerate();
                    changedIds = [];
                    for (var index = 0; index < ids.Count; index++)
                    {
                        var element = document.GetElement(ids[index])!;
                        if (!TransformSkipPolicy.SamePose(poses[index], ActionVerifier.Pose(element)))
                            changedIds.Add(ids[index]);
                        else
                            TransformSkipPolicy.Add(skips, TransformSkipPolicy.ClassifyUnchanged(ActionVerifier.IsHosted(element)),
                                RevitValueReader.GetId(ids[index]));
                    }
                    if (changedIds.Count == 0)
                        throw new InvalidOperationException(TransformSkipPolicy.NoneChangedMessage(command, requestedCount, skips));
                    data.Count = command == "move"
                        ? TransformSkipPolicy.ChangedCount(requestedCount, skips) : changedIds.Count;
                    data.Verification = new ActionVerification { Changed = changedIds.Select(RevitValueReader.GetId).ToList() };
                }
                if (TransformSkipPolicy.Total(skips) > 0)
                {
                    data.Skipped = skips;
                    var warning = TransformSkipPolicy.Warning(skips);
                    data.Warning = data.Warning is null ? warning : data.Warning + " " + warning;
                }
                data.DryRun = action.DryRun;
                data.Verification ??= new ActionVerification();
                data.Verification.Before = before;
                if (command == "delete")
                    before!.Dependents = data.Verification.Changed!.Except(before.Requested!).ToList();
                if (command == "delete" && DeletionPolicy.ChecksConfirmation(data.Verification.Changed!.Count, action.ConfirmToken, action.DryRun))
                {
                    var deletedCount = data.Verification.Changed.Count;
                    if (!wrapGroup && DeletionPolicy.RequiresConfirmation(deletedCount)) throw new InvalidOperationException(DeletionPolicy.BatchRefusal(deletedCount));
                    var identity = DocumentConfirmationBinding.Identity(document.PathName, document.Title);
                    var deleteArguments = DocumentConfirmationBinding.DeleteArguments(before!.Requested!, deletedCount);
                    const string changedMessage = "The document changed after the preview. The confirmation token is used up; repeat the call without confirm_token to get a new one.";
                    if (action.ConfirmToken is null)
                    {
                        if (transaction.RollBack() != TransactionStatus.RolledBack)
                            throw new InvalidOperationException(failures.Message ?? "Could not roll back the deletion preview.");
                        group?.RollBack();
                        var impact = DeletionSummary.BuildImpactPreview(before.Requested!, data.Verification.Changed,
                            CaptureDeleteCategories(document, data.Verification.Changed), document.IsWorkshared && !document.IsDetached);
                        var gated = ConfirmationStore.Gate("delete", identity, deleteArguments, ConfirmationStore.State(document), null,
                            DeletionSummary.PreviewText(impact, document.Title),
                            $"Needs confirmation to delete {deletedCount} elements from {document.Title}.", changedMessage)!;
                        gated.DeleteImpact = impact;
                        gated.Count = impact.TotalDeletedCount;
                        return gated;
                    }
                    ConfirmationStore.Gate("delete", identity, deleteArguments, ConfirmationStore.State(document),
                        action.ConfirmToken, string.Empty, string.Empty, changedMessage);
                }
                if (command != "move") document.Regenerate();
                ActionVerifier.CaptureAfter(document, command, action, data);
                CaptureViewSheetAfter(document, command, action, data);
                if (action.DryRun && command == "set-parameter")
                    data.Verification.Changed = [action.ElementId];
                data.Summary = BuildSummary(command, action, data, document.Title, changedIds);
                if (action.DryRun)
                {
                    // Other dry runs never commit: some deletions are irreversible.
                    if (command != "move" && transaction.RollBack() != TransactionStatus.RolledBack)
                        throw new InvalidOperationException(failures.Message ?? "Could not roll back the dry run.");
                    data.RolledBack = true;
                    if (group is not null && group.RollBack() != TransactionStatus.RolledBack)
                        throw new InvalidOperationException("Could not roll back the dry-run transaction group.");
                    if (command == "delete")
                        data.DeleteImpact = DeletionSummary.BuildImpactPreview(before!.Requested!, data.Verification.Changed!,
                            CaptureDeleteCategories(document, data.Verification.Changed!));
                }
                else
                {
                    if (command != "move" && transaction.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException(failures.Message ?? "The action transaction was rolled back.");
                    if (counting && changedElementCount == 0)
                    {
                        // The commit changed nothing, so Revit kept no undo entry: do not name one.
                        if (group!.RollBack() != TransactionStatus.RolledBack)
                            throw new InvalidOperationException("Could not roll back the empty action transaction group.");
                        data.RolledBack = true;
                        data.Committed = false;
                        if (data.Copies is not null && (command == "copy" || command == "mirror" && action.Copy))
                        {
                            // Revit rolled the copies back: none of the reported ids exists.
                            data.Copies = CopyResultReconciler.EmptyGroups(data.Copies);
                            data.Count = 0;
                            data.Verification.Changed = [];
                            data.Summary = CopyResultReconciler.NothingCreatedSummary(command, document.Title);
                        }
                        if (!data.ParameterMissing) data.Summary += " " + Loc.Source("It changed nothing, so no undo entry was kept.");
                        return data;
                    }
                    data.Verification.After = null;
                    if (!action.DryRun && data.Copies is not null && (command == "copy" || command == "mirror" && action.Copy))
                        ReconcileCopies(document, command, action, data, changedIds);
                    if (deletionSnapshot is not null)
                        ReconcileDeletion(document, command, action, data, before!, deletionSnapshot, changedIds);
                    try
                    {
                        ActionVerifier.CaptureAfter(document, command, action, data);
                        CaptureViewSheetAfter(document, command, action, data);
                        if (command == "place-families" && data.CreatedElementIds!.Any(id => document.GetElement(CreateId(id)) is null))
                            throw new InvalidOperationException("Post-commit verification found a missing family instance.");
                    }
                    catch (Exception exception)
                    {
                        data.Verification.Error = "Post-commit verification failed: " + exception.Message;
                        PluginLog.Error(RequestLog.About(JobResponseMetadata.Current?.JobId,
                            "the check after the change failed."), exception);
                    }
                    if (group is not null)
                    {
                        var undoSummary = command == "place-families"
                            ? Loc.N("Place {0} families", "Place {0} families", data.Placed ?? 0)
                            : data.Summary;
                        var groupName = ActionSummaryBuilder.BuildGroupName(clientName, undoSummary!);
                        group.SetName(groupName);
                        if (group.Assimilate() != TransactionStatus.Committed)
                            throw new InvalidOperationException("Could not assimilate the action transaction group.");
                        // A UI-only step that changed no element left no Revit undo entry: do not name one.
                        if (NoChangeGuardPolicy.KeepsUndoEntry(command, changedElementCount)) data.UndoName = groupName;
                    }
                }
                return data;
            }
            catch
            {
                if (transaction.GetStatus() == TransactionStatus.Started) transaction.RollBack();
                throw;
            }
        }
        catch (Exception exception)
        {
            if (group is not null && group.GetStatus() == TransactionStatus.Started) group.RollBack();
            if (command != "move" || !wrapGroup) throw;
            foreach (var id in ids.Select(RevitValueReader.GetId))
                if (!(skips.Hosted?.Contains(id) == true || skips.Constrained?.Contains(id) == true))
                    TransformSkipPolicy.Add(skips, TransformSkipReason.Constrained, id);
            var error = $"Could not move elements {string.Join(", ", ids.Select(RevitValueReader.GetId))}: {exception.Message} Nothing was changed.";
            return new ActionResultData
            {
                Count = TransformSkipPolicy.ChangedCount(requestedCount, skips),
                Skipped = skips,
                DryRun = action.DryRun,
                RolledBack = true,
                Committed = false,
                CodeError = error,
                Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
                {
                    Command = command,
                    DocumentTitle = document.Title,
                    Count = 0,
                    DryRun = action.DryRun
                }),
                Warning = TransformSkipPolicy.Warning(skips),
                Verification = new ActionVerification { Changed = [] }
            };
        }
        finally
        {
            if (counting || trackingUndo) document.Application.DocumentChanged -= CountChanges;
            group?.Dispose();
        }
    }

    private static Dictionary<long, string> CaptureDeleteCategories(Document document, IEnumerable<long> deletedIds)
    {
        var categories = new Dictionary<long, string>();
        foreach (var id in deletedIds)
        {
            var name = document.GetElement(CreateId(id))?.Category?.Name;
            if (!string.IsNullOrWhiteSpace(name)) categories[id] = name!;
        }
        return categories;
    }

    private static List<long> SnapshotElementIds(Document document)
    {
        using var collector = new FilteredElementCollector(document).WhereElementIsNotElementType();
        return collector.ToElementIds().Select(RevitValueReader.GetId).ToList();
    }

    /// <summary>Adds the elements Revit removed on its own at commit to the reported deletion.</summary>
    private static void ReconcileDeletion(Document document, string command, ActionJobContract action,
        ActionResultData data, ActionFacts before, List<long> snapshot, List<ElementId> ids)
    {
        var extra = DeletionSummary.ExtraRemoved(snapshot, SnapshotElementIds(document), data.Verification!.Changed!);
        if (extra.Count == 0) return;
        data.Verification.Changed = data.Verification.Changed!.Concat(extra).OrderBy(id => id).ToList();
        data.Count = data.Verification.Changed.Count;
        before.Dependents = (before.Dependents ?? []).Concat(extra).OrderBy(id => id).ToList();
        var warning = DeletionSummary.ExtraWarning(extra.Count);
        data.Warning = data.Warning is null ? warning : data.Warning + " " + warning;
        data.Summary = BuildSummary(command, action, data, document.Title, ids);
    }

    /// <summary>Revit deletes copies it cannot host at commit time; report only the copies that still exist.</summary>
    private static void ReconcileCopies(Document document, string command, ActionJobContract action,
        ActionResultData data, List<ElementId> ids)
    {
        var (copies, dropped) = CopyResultReconciler.Reconcile(data.Copies!, id => document.GetElement(CreateId(id)) is not null);
        if (dropped == 0) return;
        data.Copies = copies;
        data.Count = copies.Sum(copy => copy.Count);
        data.Verification!.Changed = copies.SelectMany(copy => copy).ToList();
        var warning = CopyResultReconciler.Warning(dropped);
        data.Warning = data.Warning is null ? warning : data.Warning + " " + warning;
        data.Summary = data.Count == 0
            ? CopyResultReconciler.NothingCreatedSummary(command, document.Title)
            : BuildSummary(command, action, data, document.Title, ids);
    }

    internal static ActionResultData ExecuteUndoLast(Document document, UIDocument? uiDocument)
    {
        var newest = ActivityLog.NewestUndoable();
        if (newest?.Command == "remove-links" && newest.UndoEntryName is not null)
            throw new InvalidOperationException(LinkRemoval.UndoWarning);
        var (trackedDocumentTitle, lastTransactionName) = UndoTracker.Snapshot();
        var isActiveDocument = uiDocument is not null && string.Equals(trackedDocumentTitle, document.Title, StringComparison.Ordinal);
        var undoCommandId = RevitCommandId.LookupPostableCommandId(PostableCommand.Undo);
        // document.IsModifiable only reflects an open transaction, which is never the case at this call
        // site; CanPostCommand is what actually reflects a pending interactive Revit command.
        var hasPendingCommand = uiDocument is not null && !uiDocument.Application.CanPostCommand(undoCommandId);
        if (!UndoEligibility.IsAllowed(isActiveDocument, hasPendingCommand, newest?.UndoEntryName, lastTransactionName, out var reason))
            throw new InvalidOperationException(reason);
        uiDocument!.Application.PostCommand(undoCommandId);
        return new ActionResultData
        {
            Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
            {
                Command = "undo-last",
                DocumentTitle = document.Title
            })
        };
    }

    private static string BuildSummary(string command, ActionJobContract action, ActionResultData data,
        string documentTitle, List<ElementId>? ids)
    {
        var count = command switch
        {
            "move" => data.Count ?? 0,
            "rotate" or "change-type" or "select" or "isolate" => ids?.Count ?? 0,
            "override-graphics" or "copy" or "mirror" or "update-parameters" => data.Count ?? 0,
            "show" => data.Count ?? ids?.Count ?? 0,
            "delete" => data.Verification?.Changed?.Count ?? ids?.Count ?? 0,
            "load-family" or "place-families" or "create-mep-run" => data.Count ?? 0,
            "walls-from-cad" => data.Count ?? 0,
            "apply-view-template" or "place-views-on-sheet" or "tag-elements" or "create-schedule" => data.Count ?? 0,
            _ => 0
        };
        return ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
        {
            Command = command,
            DocumentTitle = documentTitle,
            Count = count,
            DryRun = action.DryRun,
            Reset = action.Reset,
            Family = action.Family,
            TypeName = action.TypeName,
            Parameter = action.Parameter,
            ParameterMissing = data.ParameterMissing,
            WallType = action.WallType,
            CadLink = action.CadLink,
            ViewName = data.ViewName ?? data.SheetName ?? action.Name ?? action.View ?? action.Sheet,
            ViewKind = action.Kind,
            SheetNumber = data.SheetNumber ?? action.Number,
            BatchStepCount = action.Steps.Count
        });
    }

    private static string BuildDocumentSummary(string command, ActionJobContract action, ActionResultData data)
    {
        var title = data.Title ?? action.Document ?? "the document";
        return ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
        {
            Command = command,
            DocumentTitle = title,
            OpenedAs = data.OpenedAs,
            ViewName = data.View?.Name,
            Count = data.ClosedViews?.Count ?? 0,
            Saved = data.Saved == true,
            TargetPath = command == "save-document" ? action.SaveAs : null,
            NeedsConfirmation = data.NeedsConfirmation == true,
            ConfirmationText = data.ConfirmationText
        });
    }

    public static void WriteError(UIApplication application, string command, string message, DateTimeOffset startedAt, string? correlationId = null)
    {
        var error = ReadOnlyMode ? PolicyProvider.ReadOnlyMessage : message;
        var response = CommandResponse<ActionResultData>.Fail(command, error, 0);
        response.Error = error;
        response.DialogsSuppressed = [];
        if (command == "show") response.ViewOpened = false;
        response.ActiveView = DocumentActions.CurrentView(application.ActiveUIDocument)?.Name ?? string.Empty;
        CommandResponseFileWriter.Create(startedAt.LocalDateTime, command,
            ReadCommandReader.ReadResponder(application), correlationId).Write(response);
    }


    private static bool OpenViewForElements(UIDocument uiDocument, List<ElementId> ids)
    {
        var document = uiDocument.Document;
        var openIds = uiDocument.GetOpenUIViews().Select(view => view.ViewId).ToHashSet();
        var elements = ids.Select(document.GetElement).ToList();
        var areaBoundaryCategory = new ElementId(BuiltInCategory.OST_AreaSchemeLines);
        bool NeedsAreaPlan(Element element) => element is Area || element.Category?.Id == areaBoundaryCategory;
        static long IdOrUnknown(ElementId? id) => id is null ? -1 : RevitValueReader.GetId(id);
        var areas = elements.Where(NeedsAreaPlan)
            .Select(element => (IdOrUnknown((element as Area)?.AreaScheme?.Id), IdOrUnknown(element.LevelId)))
            .Distinct().ToList();
        var requiresAreaPlan = areas.Count > 0;
        using var collector = document.CollectElements().OfClass<View>();
        var views = collector.Cast<View>()
            .Where(view => !view.IsTemplate && (requiresAreaPlan
                ? view is ViewPlan { ViewType: ViewType.AreaPlan } areaPlan && ShowViewPolicy.AreaPlanMatches(
                    IdOrUnknown(areaPlan.AreaScheme?.Id), IdOrUnknown(areaPlan.GenLevel?.Id), areas)
                : view is View3D { IsPerspective: false } || view is ViewPlan && view.ViewType == ViewType.FloorPlan))
            .ToDictionary(view => RevitValueReader.GetId(view.Id));
        var elementCorners = new List<XYZ>();
        var viewBoundElements = new List<Element>();
        void AddCorners(List<XYZ> corners, BoundingBoxXYZ bounds)
        {
            foreach (var horizontal in new[] { bounds.Min.X, bounds.Max.X })
                foreach (var vertical in new[] { bounds.Min.Y, bounds.Max.Y })
                    foreach (var depth in new[] { bounds.Min.Z, bounds.Max.Z })
                        corners.Add(bounds.Transform.OfPoint(new XYZ(horizontal, vertical, depth)));
        }
        foreach (var element in elements)
        {
            if (element.get_BoundingBox(null) is { } bounds) AddCorners(elementCorners, bounds);
            else if (NeedsAreaPlan(element)) viewBoundElements.Add(element);
            else throw new InvalidOperationException($"Element {RevitValueReader.GetId(element.Id)} has no model bounds to show.");
        }
        bool ContainsBounds(View view)
        {
            var threeDimensional = view as View3D;
            var cropped = threeDimensional is not null ? threeDimensional.IsSectionBoxActive : view.CropBoxActive;
            if (!cropped) return true;
            var corners = elementCorners;
            if (viewBoundElements.Count > 0)
            {
                corners = [.. elementCorners];
                foreach (var element in viewBoundElements)
                {
                    if (element.get_BoundingBox(view) is not { } bounds) return false;
                    AddCorners(corners, bounds);
                }
            }
            using var crop = threeDimensional is not null ? threeDimensional.GetSectionBox() : view.CropBox;
            var inverse = crop.Transform.Inverse;
            return corners.All(corner =>
            {
                var point = inverse.OfPoint(corner);
                return point.X >= crop.Min.X && point.X <= crop.Max.X &&
                    point.Y >= crop.Min.Y && point.Y <= crop.Max.Y &&
                    (threeDimensional is null || point.Z >= crop.Min.Z && point.Z <= crop.Max.Z);
            });
        }
        var candidates = views.Values.Select(view => new ShowViewCandidate(
            RevitValueReader.GetId(view.Id),
            view is ViewPlan plan ? IdOrUnknown(plan.GenLevel?.Id) : null,
            view.ViewType == ViewType.FloorPlan, view is View3D, view.IsTemplate,
            false, view.Id == DocumentActions.CurrentView(uiDocument)?.Id, openIds.Contains(view.Id), ContainsBounds(view),
            view is View3D threeDimensional ? threeDimensional.IsSectionBoxActive : view.CropBoxActive,
            view is View3D && view.Name.Equals("{3D}", StringComparison.OrdinalIgnoreCase),
            view.ViewType == ViewType.AreaPlan));
        var levels = elements.Select(element => RevitValueReader.GetId(element.LevelId)).ToList();
        using var idFilter = new ElementIdSetFilter(ids);
        bool CanShow(View view)
        {
            using var visible = document.CollectElements(view.Id).WherePasses(idFilter);
            return visible.GetElementCount() == ids.Count && elements.All(element => !element.IsHidden(view));
        }
        foreach (var choice in ShowViewPolicy.Rank(candidates, levels, requiresAreaPlan))
        {
            var target = views[choice.Id];
            if (!CanShow(target)) continue;
            if (!choice.IsActive) DocumentActions.SetActiveView(uiDocument, target);
            return !choice.IsOpen;
        }
        throw new InvalidOperationException(ShowViewPolicy.NoViewMessage(requiresAreaPlan));
    }

    private static void CaptureViewSheetAfter(Document document, string command, ActionJobContract action, ActionResultData result)
    {
        var verification = result.Verification!;
        switch (command)
        {
            case "create-view":
            case "duplicate-view":
            case "create-schedule":
            case "create-sheet":
                var created = document.GetElement(CreateId(result.Id!.Value))
                    ?? throw new InvalidOperationException($"Verification could not find element {result.Id.Value}.");
                verification.After = new ActionFacts { Id = RevitValueReader.GetId(created.Id), Category = created.Category?.Name };
                verification.WouldCreate = action.DryRun ? true : null;
                break;
            case "apply-view-template":
                var affected = action.Views!.Select(reference => ReadCommandReader.FindView(document, reference)
                    ?? throw new InvalidOperationException($"View '{reference}' was not found after applying template.")).ToList();
                verification.After = new ActionFacts { Elements = affected.Select(view => new ActionFacts { Id = RevitValueReader.GetId(view.Id) }).ToList() };
                break;
            case "tag-elements":
            case "place-views-on-sheet":
                verification.After = new ActionFacts
                {
                    Elements = verification.Changed!.Select(id =>
                {
                    var element = document.GetElement(CreateId(id))
                        ?? throw new InvalidOperationException($"Verification could not find element {id}.");
                    return new ActionFacts { Id = RevitValueReader.GetId(element.Id) };
                }).ToList()
                };
                break;
        }
    }

    private static ActionResultData Mutate(Document document, UIDocument? uiDocument, string command, ActionJobContract action, List<ElementId> ids, PreflightState? preflight)
    {
        var activeView = DocumentActions.CurrentView(uiDocument) ?? document.ActiveView;
        switch (command)
        {
            case "isolate":
                if (action.Reset) activeView.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate);
                else activeView.IsolateElementsTemporary(ids);
                return new ActionResultData { Count = ids.Count };
            case "override-graphics":
                return ActionMutations.OverrideGraphics(document, activeView, action, ids);
            case "move":
                return ActionMutations.Move(document, action, ids);
            case "rotate":
                return ActionMutations.Rotate(document, action, ids);
            case "copy":
                return ActionMutations.Copy(document, action, ids);
            case "mirror":
                return ActionMutations.Mirror(document, action, ids);
            case "change-type":
                return ActionMutations.ChangeType(document, action, ids);
            case "update-parameters":
                return ActionMutations.UpdateParameters(document, action, preflight?.InGroup);
            case "delete":
                var deleted = document.Delete(ids).Select(RevitValueReader.GetId).OrderBy(value => value).ToList();
                return new ActionResultData
                {
                    Count = deleted.Count,
                    Verification = new ActionVerification { Changed = deleted }
                };
            case "place-family":
                return ActionMutations.PlaceFamily(document, action);
            case "load-family":
                return ActionMutations.LoadFamilies(document, action);
            case "place-families":
                return ActionMutations.PlaceFamilies(document, action);
            case "create-wall":
                return ActionMutations.CreateWall(document, action);
            case "create-mep-run":
                return ActionMutations.CreateMepRun(document, action);
            case "link-cad":
                return ActionMutations.LinkCad(document, activeView, action);
            case "walls-from-cad":
                return ActionMutations.WallsFromCad(document, action, preflight);
            case "set-parameter":
                return ActionMutations.SetParameter(document, action);
            case "create-view":
                return ActionMutations.CreateView(document, action);
            case "duplicate-view":
                return ActionMutations.DuplicateView(document, action);
            case "apply-view-template":
                return ActionMutations.ApplyViewTemplate(document, action);
            case "create-sheet":
                return ActionMutations.CreateSheet(document, action);
            case "place-views-on-sheet":
                return ActionMutations.PlaceViewsOnSheet(document, action);
            case "tag-elements":
                return AnnotationActions.TagElements(document, action);
            case "create-schedule":
                return ScheduleActions.Create(document, action);
            default:
                throw new ArgumentException($"Unknown action: {command}.");
        }
    }

    internal static List<ElementId> ResolveIds(Document document, IEnumerable<long> values)
    {
        var ids = values.Select(CreateId).ToList();
        foreach (var id in ids)
            if (id.ToElement(document) is null) throw new ArgumentException($"Element {RevitValueReader.GetId(id)} was not found.");
        return ids;
    }

    internal static ElementId CreateId(long value)
    {
#if REVIT2024_OR_GREATER
        return new ElementId(value);
#else
        return new ElementId(checked((int)value));
#endif
    }

    internal static double Millimeters(double value) => UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Millimeters);

    internal sealed class ActionFailures : IFailuresPreprocessor
    {
        public List<string> WarningsDismissed { get; } = [];
        public string? Message { get; private set; }
        public List<CallFailureRecord> Records { get; } = [];

        public void ProcessCallFailures(FailuresProcessingEventArgs arguments)
        {
            var accessor = arguments.GetFailuresAccessor();
            var errors = new List<string>();
            foreach (var failure in accessor.GetFailureMessages())
            {
                var severity = failure.GetSeverity();
                if (severity == FailureSeverity.None) continue;
                var description = failure.GetDescriptionText();
                var record = new CallFailureRecord
                {
                    Severity = severity.ToString(),
                    FailureDefinitionId = failure.GetFailureDefinitionId().Guid.ToString(),
                    Text = description,
                    ElementIds = failure.GetFailingElementIds().Select(RevitValueReader.GetId).ToList()
                };
                Records.Add(record);
                if (!CallFailurePolicy.MustRollBack([record]))
                {
                    WarningsDismissed.Add(description);
                    accessor.DeleteWarning(failure);
                }
                else errors.Add(description);
            }
            if (errors.Count == 0)
            {
                arguments.SetProcessingResult(FailureProcessingResult.Continue);
                return;
            }
            Message = RepeatedMessages.Join(new[] { Message }.Where(text => text is not null).Cast<string>().Concat(errors));
            accessor.SetFailureHandlingOptions(accessor.GetFailureHandlingOptions().SetClearAfterRollback(true));
            arguments.SetProcessingResult(FailureProcessingResult.ProceedWithRollBack);
        }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            var errors = new List<string>();
            var resolved = false;
            var rollBack = false;
            foreach (var failure in failuresAccessor.GetFailureMessages())
            {
                var severity = failure.GetSeverity();
                if (severity == FailureSeverity.None) continue;
                var description = failure.GetDescriptionText();
                var resolution = FailureResolutionType.Invalid;
                // Other resolutions can delete, detach, skip or move elements outside the requested action.
                if (severity == FailureSeverity.Error && failure.HasResolutions())
                {
                    foreach (var candidate in new[] { FailureResolutionType.FixElements, FailureResolutionType.SetValue })
                    {
                        if (!failure.HasResolutionOfType(candidate)
                            || !failuresAccessor.IsFailureResolutionPermitted(failure, candidate)) continue;
                        resolution = candidate;
                        break;
                    }
                }
                var disposition = ActionFailurePolicy.Classify(
                    severity == FailureSeverity.Warning, severity == FailureSeverity.Error,
                    resolution != FailureResolutionType.Invalid,
                    severity == FailureSeverity.Error && failuresAccessor.GetAttemptedResolutionTypes(failure).Count > 0);
                if (disposition == ActionFailureDisposition.DismissWarning)
                {
                    failuresAccessor.DeleteWarning(failure);
                    WarningsDismissed.Add(description);
                    continue;
                }

                var failingIds = failure.GetFailingElementIds().Select(RevitValueReader.GetId);
                errors.Add($"{description} (element ids: {string.Join(", ", failingIds)})");
                if (disposition == ActionFailureDisposition.ResolveError)
                {
                    try
                    {
                        failure.SetCurrentResolutionType(resolution);
                        failuresAccessor.ResolveFailure(failure);
                        resolved = true;
                        continue;
                    }
                    catch (Autodesk.Revit.Exceptions.ArgumentException exception)
                    {
                        PluginLog.Warn("Revit did not accept the automatic fix for a model error. The change is rolled back.", exception);
                    }
                    catch (Autodesk.Revit.Exceptions.InvalidOperationException exception)
                    {
                        PluginLog.Warn("Revit offers no automatic fix for a model error. The change is rolled back.", exception);
                    }
                }
                rollBack = true;
            }
            Message = errors.Count > 0 ? RepeatedMessages.Join(errors) : null;
            if (rollBack) return FailureProcessingResult.ProceedWithRollBack;
            return resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
        }
    }
}
