using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using Nice3point.Revit.Toolkit.Options;
using RevitModelMcp.Capture;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Query;
using RevitModelMcp.Output;

namespace RevitModelMcp.PackForms;

internal sealed class PackRunHost(string documentId) : IExternalEventHandler, IDisposable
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
        var categoryId = string.IsNullOrEmpty(categoryName) ? null : CategoryNameResolver.Resolve(categoryName!,
            uiDocument.Document.Settings.Categories.Cast<Category>(), QueryFilterBuilder.GetRevitCategoryNames,
            QueryFilterBuilder.GetBuiltInCategoryName).Id;
        bool Matches(Element element) => element is not ElementType && (categoryId is null || element.Category?.Id == categoryId);

        if (!pick)
            return uiDocument.Selection.GetElementIds().Where(id => uiDocument.Document.GetElement(id) is Element element && Matches(element))
                .Select(RevitValueReader.GetId).ToArray();

        try
        {
            var filter = new SelectionConfiguration().Allow.Element(Matches);
            return uiDocument.Selection.PickObjects(ObjectType.Element, filter.Filter, "Pick elements for the saved tool")
                .Select(reference => RevitValueReader.GetId(reference.ElementId)).Distinct().ToArray();
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return null;
        }
    });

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
                if (_jobs.TakeNext() is null) throw new OperationCanceledException("The queued run was stopped.");
                var success = false;
                try
                {
                    RequireActiveDocument(application);
                    var job = ControlJobParseResult.FromContract(new ControlJobContract
                    {
                        Command = "run-tool", JobId = jobId, ClientId = ClientId, ClientName = "Ribbon",
                        TargetDocument = documentId, Name = tool.Name, ToolArgs = arguments.Json,
                        DryRun = preview, Transaction = transaction
                    });
                    CommandResponse<ActionResultData>? result = null;
                    var approval = new RibbonToolApproval(tool.Revision, tool.ApprovalBinding(), response => result = response);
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
                    if (result is null) throw new InvalidOperationException("The saved tool did not return a result.");
                    success = result.Success;
                    return result;
                }
                finally
                {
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
            throw new InvalidOperationException("Activate the model named in the form and try again.");
        return active;
    }

    private Task<TResult> InvokeAsync<TResult>(Func<UIApplication, TResult> operation)
    {
        if (_pending is not null) throw new InvalidOperationException("Revit is already processing a form request.");
        var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = application =>
        {
            try { completion.TrySetResult(operation(application)); }
            catch (Exception exception) { completion.TrySetException(exception); }
        };
        if (_externalEvent!.Raise() is not ExternalEventRequest.Accepted)
        {
            _pending = null;
            throw new InvalidOperationException("Revit could not queue this request. Finish any active command and try again.");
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
