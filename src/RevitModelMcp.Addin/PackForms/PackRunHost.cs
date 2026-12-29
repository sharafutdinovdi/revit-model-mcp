using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using Nice3point.Revit.Toolkit.Options;
using RevitModelMcp.Capture;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Diagnostics;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Query;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Output;

namespace RevitModelMcp.PackForms;

internal sealed class PackRunHost(string documentId,
    Func<ToolDefinition, IReadOnlyDictionary<string, string>, Action<CommandResponse<ActionResultData>>, RibbonToolApproval>? makeApproval = null)
    : IExternalEventHandler, IDisposable
{
    private const string ClientId = "pack-form";
    private readonly JobScheduler _jobs = new();
    private Autodesk.Revit.UI.ExternalEvent? _externalEvent;
    private Action<UIApplication>? _pending;
    private string? _jobId;

    internal void Initialize() => _externalEvent = Autodesk.Revit.UI.ExternalEvent.Create(this);

    internal Task<long[]?> SelectionAsync(string? categoryName, bool pick) => InvokeAsync<long[]?>(application =>
    {
        var uiDocument = RequireActiveDocument(application);
        var categoryId = CategoryId(uiDocument.Document, categoryName);
        bool Matches(Element element) => element is not ElementType && (categoryId is null || element.Category?.Id == categoryId);

        if (!pick)
            return uiDocument.Selection.GetElementIds().Where(id => uiDocument.Document.GetElement(id) is Element element && Matches(element))
                .Select(RevitValueReader.GetId).ToArray();

        try
        {
            var filter = new SelectionConfiguration().Allow.Element(Matches);
            return uiDocument.Selection.PickObjects(ObjectType.Element, filter.Filter, Loc.T("Pick elements for the saved tool"))
                .Select(reference => RevitValueReader.GetId(reference.ElementId)).Distinct().ToArray();
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return null;
        }
    });

    internal Task HighlightAsync(IReadOnlyList<long> identities) => InvokeAsync(application =>
    {
        var document = RequireActiveDocument(application);
        var ids = new List<ElementId>(identities.Count);
        foreach (var identity in identities)
        {
            try
            {
                var id = ActionCommandExecutor.CreateId(identity);
                if (document.Document.GetElement(id) is not null) ids.Add(id);
            }
            catch (Exception exception) when (exception is OverflowException or Autodesk.Revit.Exceptions.ArgumentException) { }
        }
        if (ids.Count == 0) throw new InvalidOperationException(Loc.Source("None of these elements are available in the active model."));
        document.Selection.SetElementIds(ids);
        return true;
    });

    internal static void ValidateElements(Document document, ToolFormBlock field, IReadOnlyList<long> ids)
    {
        var categoryId = CategoryId(document, field.Category);
        var unique = new HashSet<long>();
        foreach (var id in ids)
        {
            if (id <= 0 || !unique.Add(id))
                throw new ArgumentException(Loc.Source("Choose unique element instance IDs for {0}.", field.Label));
            Element? element;
            try { element = document.GetElement(ActionCommandExecutor.CreateId(id)); }
            catch (Exception exception) when (exception is OverflowException or Autodesk.Revit.Exceptions.ArgumentException)
            {
                element = null;
            }
            if (element is null || element is ElementType || categoryId is not null && element.Category?.Id != categoryId)
                throw new ArgumentException(Loc.Source("{0} contains an element that no longer matches this model. Select the elements again.", field.Label));
        }
    }

    private static ElementId? CategoryId(Document document, string? categoryName) => string.IsNullOrEmpty(categoryName) ? null :
        CategoryNameResolver.Resolve(categoryName!, document.Settings.Categories.Cast<Category>(), QueryFilterBuilder.GetRevitCategoryNames,
            QueryFilterBuilder.GetBuiltInCategoryName).Id;

    internal async Task<CommandResponse<ActionResultData>> RunAsync(ToolDefinition tool, string transaction,
        PackRunArguments arguments, bool preview, Action running)
    {
        var jobId = Guid.NewGuid().ToString("N");
        var submission = _jobs.Submit(jobId, ClientId, "Ribbon", "run-tool", "{}", targetDocument: documentId);
        if (submission.Job is null) throw new InvalidOperationException(JobScheduler.SubmissionMessage(submission.Error));
        _jobId = jobId;
        try
        {
            return await InvokeAsync(application =>
            {
                if (_jobs.TakeNext() is null) throw new OperationCanceledException(Loc.Source("The queued run was stopped."));
                var success = false;
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                string? modelTitle = null;
                CommandResponse<ActionResultData>? result = null;
                string? refusal = null;
                try
                {
                    var target = RequireActiveDocument(application);
                    modelTitle = target.Document.Title;
                    foreach (var field in arguments.Form.Where(block => block.Kind == "elements"))
                        if (arguments.Elements.TryGetValue(field.Name, out var ids)) ValidateElements(target.Document, field, ids);
                    var job = ControlJobParseResult.FromContract(new ControlJobContract
                    {
                        Command = "run-tool",
                        JobId = jobId,
                        ClientId = ClientId,
                        ClientName = "Ribbon",
                        TargetDocument = documentId,
                        Name = tool.Name,
                        ToolArgs = arguments.Json,
                        DryRun = preview,
                        Transaction = transaction
                    });
                    void Completed(CommandResponse<ActionResultData> response) => result = response;
                    var hashes = arguments.Inputs.Hashes;
                    if (hashes.Count != 0 && makeApproval is null)
                        throw new InvalidOperationException(Loc.Source("Approval for the selected files is unavailable. Reopen this tool."));
                    var approval = makeApproval?.Invoke(tool, hashes, Completed) ?? new RibbonToolApproval(tool.Revision, tool.ApprovalBinding(), Completed);
                    var previousDelivery = ResponseDelivery.Current;
                    var previousCancellation = ResponseDelivery.CancellationRequested;
                    var previousInput = PackRunArguments.Active;
                    try
                    {
                        running();
                        ResponseDelivery.Current = _ => { };
                        ResponseDelivery.CancellationRequested = () => _jobs.IsCancellationRequested(jobId);
                        PackRunArguments.Active = arguments;
                        ActionCommandExecutor.Execute(application, job, DateTimeOffset.Now, approval);
                    }
                    finally
                    {
                        PackRunArguments.Active = previousInput;
                        ResponseDelivery.CancellationRequested = previousCancellation;
                        ResponseDelivery.Current = previousDelivery;
                    }
                    if (result is null) throw new InvalidOperationException(Loc.Source("The saved tool did not return a result."));
                    success = result.Success;
                    return result;
                }
                catch (Exception exception)
                {
                    refusal = exception.Message;
                    throw;
                }
                finally
                {
                    PluginLog.RequestFinished(new RequestRun(jobId, "run-tool", "Ribbon", modelTitle, stopwatch.ElapsedMilliseconds, 0),
                        (result is null ? new RequestResult(false, false, refusal) : RequestResult.From(result, containsCode: true))
                        with
                        { Preview = preview });
                    _jobs.Complete(jobId, "{}", success);
                }
            });
        }
        finally
        {
            _jobs.Cancel(jobId, ClientId);
            _jobId = null;
        }
    }

    internal void Stop()
    {
        if (_jobId is not null) _jobs.Cancel(_jobId, ClientId, true);
    }

    private UIDocument RequireActiveDocument(UIApplication application)
    {
        var refusal = RibbonToolRunner.FormRefusal();
        if (refusal is not null) throw new InvalidOperationException(refusal);
        var active = application.ActiveUIDocument;
        if (active is null || ReadCommandReader.DocumentId(active.Document) != documentId)
            throw new InvalidOperationException(Loc.Source("Activate the model named in the form and try again."));
        return active;
    }

    private Task<TResult> InvokeAsync<TResult>(Func<UIApplication, TResult> operation)
    {
        if (_pending is not null) throw new InvalidOperationException(Loc.Source("Revit is already processing a form request."));
        var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = application =>
        {
            try { completion.TrySetResult(operation(application)); }
            catch (Exception exception) { completion.TrySetException(exception); }
        };
        if (_externalEvent!.Raise() is not ExternalEventRequest.Accepted)
        {
            _pending = null;
            throw new InvalidOperationException(Loc.Source("Revit could not queue this request. Finish any active command and try again."));
        }
        return completion.Task;
    }

    public void Execute(UIApplication application)
    {
        var operation = _pending;
        _pending = null;
        operation?.Invoke(application);
    }

    public string GetName() => "Model MCP pack form";

    public void Dispose() => _externalEvent?.Dispose();
}
