using System.Globalization;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Autodesk.Revit.UI;
using RevitModelMcp.Capture;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Output;
using RevitModelMcp.PackForms;

namespace RevitModelMcp.PackCommands;

internal sealed class PackCatalogueBackend : IPackBridgeBackend
{
    private readonly PackStore _packs = new(MyTools.Store);
    private readonly BoundedLruCache<string, Preview> _previews = new(64);

    public PackMutation ReviewMutation(UIApplication application, PackReviewRequest request, byte[]? incoming)
    {
        var year = Year(application);
        Action? boundary = null;
        var lifecycle = Lifecycle(year, () => { boundary?.Invoke(); return null; });
        var plan = request.Operation == "remove"
            ? lifecycle.ReviewRemove(request.Source!.PackId!)
            : lifecycle.ReviewInstall(incoming ?? throw new InvalidDataException("The reviewed pack file is missing."),
                request.AllowDowngrade == true, request.ReplaceModified);
        return new(plan.Review, check =>
        {
            boundary = check;
            if (Year(application) != year) throw new InvalidOperationException("The target Revit version changed. Review the pack again.");
            var result = lifecycle.Apply(plan, member => Compile(application, member));
            PackRibbon.RequestRefresh();
            return result with { RibbonRefresh = PackRibbon.Reconcile(application) ?? "refreshed" };
        });
    }

    public PackReview Diff(UIApplication application, PackReviewRequest request, byte[]? before, byte[]? after)
    {
        var lifecycle = Lifecycle(Year(application), () => null);
        var difference = (before, after) switch
        {
            (null, null) => lifecycle.Diff(request.Before!.PackId!, request.After!.PackId!),
            (null, not null) => lifecycle.Diff(request.Before!.PackId!, ToolShare.ParsePack(after)),
            (not null, null) => lifecycle.Diff(ToolShare.ParsePack(before), request.After!.PackId!),
            _ => lifecycle.Diff(ToolShare.ParsePack(before!), ToolShare.ParsePack(after!))
        };
        return new("diff", "diffed", [], [], false, [], 0, difference.After, difference.AfterManifest, Diff: difference);
    }

    public PackExportPlan Describe(UIApplication application, PackDescribeRequest request)
    {
        var shares = new List<ToolShare>();
        PackExchange exchange;
        string[] warnings;
        Func<byte[]> export;
        if (request.PackId is string packId)
        {
            var accepted = _packs.ReadAcceptedFile(packId);
            exchange = ToolShare.ParsePack(accepted);
            var scan = Lifecycle(Year(application), () => null).Diff(packId, exchange);
            warnings = scan.Members.Any(member => member.LocallyModified)
                ? ["Local changes are not included. Export uses the exact previously accepted pack file."] : [];
            shares.AddRange(exchange.Tools.Select(member => new ToolShare
            {
                Name = member.Name,
                Label = member.Label,
                Description = member.Description,
                Code = member.Code,
                Parameters = member.Parameters
            }));
            export = () =>
            {
                var current = _packs.ReadAcceptedFile(packId);
                if (!current.AsSpan().SequenceEqual(accepted)) throw new InvalidOperationException("The installed pack changed. Review export again.");
                return current;
            };
        }
        else
        {
            var names = request.Tools ?? throw new ArgumentException("Select the saved tools to export.");
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw new ArgumentException("A saved tool can be selected only once.");
            foreach (var name in names)
            {
                var (definition, presentation) = MyTools.Store.GetWithPresentation(name);
                shares.Add(ToolShare.From(definition, presentation));
            }
            exchange = ToolShare.CreatePack(request.Pack!, shares);
            warnings = [];
            export = () =>
            {
                var currentShares = names.Select(name =>
                {
                    var (definition, presentation) = MyTools.Store.GetWithPresentation(name);
                    return ToolShare.From(definition, presentation);
                }).ToArray();
                var current = ToolShare.CreatePack(request.Pack!, currentShares);
                if (current.Fingerprint != exchange.Fingerprint) throw new InvalidOperationException("A selected saved tool changed. Review export again.");
                return Encoding.UTF8.GetBytes(ToolShare.ToPackText(current));
            };
        }
        var scanResults = ToolShare.FindPrivateDataBatch(shares);
        var findings = scanResults.SelectMany(item => item.Data?.Findings.Select(finding => $"{item.Share.Name}: {finding.Kind} in {finding.Field}") ?? []).ToArray();
        var review = new PackReview("export", "review", exchange.Tools.Select(member => new PackReviewMember(member.Name, member.Name,
            false, "export", After: member)).ToArray(), warnings, false, [], 0,
            new PackIdentity(exchange.Pack.Id, exchange.Pack.Version, exchange.Fingerprint), exchange.Pack, PublisherTrust: "unverified");
        return new(review, export, findings, scanResults.All(item => !item.Incomplete));
    }

    public ManagedPackRun DescribeRun(UIApplication application, PackFileRunPrepareRequest request, PackBridgeScope scope, string client)
    {
        var document = ConsentSession.ResolveTarget(application, request.DocumentId)
            ?? throw new InvalidOperationException("No target Revit document is open.");
        var documentId = ReadCommandReader.DocumentId(document);
        var state = ConfirmationStore.State(document);
        if (request.MaxSeconds is <= 0 or > 3600) throw new ArgumentException("Invalid managed run time limit.");

        ToolDefinition definition;
        ToolFormBlock[] form;
        ActionJobContract action;
        IReadOnlyDictionary<string, long[]> elements;
        using (MyTools.Store.AcquireStoreLock())
        {
            var saved = MyTools.Store.GetWithPresentation(request.Name);
            definition = saved.Definition;
            form = definition.Form is { Length: > 0 } fields ? fields :
                throw new InvalidOperationException("This saved tool has no managed form.");
            if (request.Revision is not null && request.Revision != definition.Revision)
                throw new InvalidOperationException("The requested saved tool revision is no longer active.");
            var (scalar, selected) = SplitArguments(request.ArgumentsJson, form);
            elements = selected;
            action = new ActionJobContract
            {
                Name = definition.Name,
                ToolArgs = scalar,
                TransactionMode = saved.Presentation.TransactionMode,
                DryRun = request.DryRun,
                MaxSeconds = request.MaxSeconds
            };
            MyTools.PrepareRun(action);
            action.ToolArgs = CodeResultLimiter.ToJson(action.Args.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
        }
        foreach (var file in form.Where(block => block is { Kind: "file", Direction: "in" }))
        {
            var digest = request.InputFiles.SingleOrDefault(input => input.InputName == file.Name);
            if (digest is null && file.Required != false) throw new InvalidDataException($"Supply a file for {file.Label}.");
            if (digest is not null && file.Extensions?.Contains(digest.Extension, StringComparer.Ordinal) != true)
                throw new InvalidDataException($"Supply an allowed format for {file.Label}.");
        }
        if (request.InputFiles.Any(input => !form.Any(field => field is { Kind: "file", Direction: "in" } && field.Name == input.InputName)))
            throw new InvalidDataException("The run contains an undeclared input file.");
        foreach (var field in form.Where(field => field.Kind == "elements"))
            PackRunHost.ValidateElements(document, field, elements[field.Name]);

        var digests = ConsentSession.InputBinding(request.InputFiles.ToDictionary(input => input.InputName, input => input.Sha256, StringComparer.Ordinal));
        var selectedIds = CodeResultLimiter.ToJson(elements);
        var formats = string.Join("\n", request.InputFiles.OrderBy(input => input.InputName, StringComparer.Ordinal)
            .Select(input => $"{input.InputName}: {input.Extension}"));
        var inputs = CodeSource.CodeHash(digests + "\n" + formats + "\n" + selectedIds);
        var binding = (ConsentSession.Binding("run-tool", action, document, inputs) with { DryRun = false }).Fingerprint();
        var requiresPreview = action.ToolMode == "action" && form.Any(field => field.Kind == "preview");
        if (requiresPreview && !request.DryRun && (request.PreviewId is null ||
            !_previews.TryGet(request.PreviewId, out var preview) || preview.Expires <= DateTimeOffset.UtcNow ||
            preview.Binding != binding || preview.DocumentState != state || preview.Client != scope.Client || preview.Origin != scope.Origin))
            throw new InvalidOperationException("Preview this exact tool, model, arguments, and files before committing.");
        var inputBinding = CodeSource.CodeHash(inputs + "\n" + state + "\n" + request.PreviewId);
        var review = CodeReviews.RunReview("run-tool", client, action, document, digests.Length == 0 ? null : digests,
            inputBinding, elements.Count == 0 ? null : selectedIds);
        var confirmation = MyTools.Session.RequiresConfirmation(definition.Name, action.ToolApprovalBinding!, action.ToolMode, request.DryRun);
        return new(request with { DocumentId = documentId }, review, documentId, state, confirmation, requiresPreview, binding,
            form, action.ToolArgs, elements, inputBinding, action.TransactionMode);
    }

    public void QueueRun(ManagedPackRun plan, PackRunStagedInput[] inputs, string? transferId, PackBridgeScope scope,
        PackTransfers transfers, CommandResponseFileWriter output, DateTimeOffset startedAt, Action stagingGate,
        Action<UIApplication> executionGate,
        Action<Func<CancellationToken, Action<UIApplication>>> runOutsideSlot)
    {
        var scheduled = ConsentSession.CurrentJob!;
        runOutsideSlot(token =>
        {
            stagingGate();
            var staged = new Dictionary<string, PackStagedInput>(StringComparer.Ordinal);
            PackRunInputs validated;
            try
            {
                foreach (var input in inputs)
                {
                    token.ThrowIfCancellationRequested();
                    var digest = plan.Request.InputFiles.Single(item => item.InputName == input.InputName);
                    using var stream = transfers.OpenInput(scope, input.File, transferId, verifyDigest: false);
                    staged.Add(input.InputName, PackRunInputs.Stage(stream, digest.Extension, digest.Sha256, token));
                }
                stagingGate();
                validated = PackRunInputs.Validate(plan.Form, staged, token);
            }
            finally
            {
                foreach (var item in staged.Values) item.Dispose();
            }
            var arguments = new PackRunArguments(plan.ScalarArguments, validated) { Form = plan.Form, Elements = plan.Elements };
            return target => Execute(target, scheduled, plan, arguments, scope, transfers, output, startedAt, executionGate, runOutsideSlot);
        });
    }

    private void Execute(UIApplication application, ScheduledJob scheduled, ManagedPackRun plan, PackRunArguments arguments,
        PackBridgeScope scope, PackTransfers transfers, CommandResponseFileWriter output, DateTimeOffset startedAt,
        Action<UIApplication> executionGate, Action<Func<CancellationToken, Action<UIApplication>>> runOutsideSlot)
    {
        var job = ActionJobParser.Parse("run-tool", new ControlJobContract
        {
            Name = plan.Request.Name,
            ToolArgs = arguments.Json,
            DryRun = plan.Request.DryRun,
            MaxSeconds = plan.Request.MaxSeconds,
            TargetDocument = plan.DocumentId,
            Transaction = plan.Transaction
        });
        job.JobId = scheduled.JobId;
        job.ClientId = scheduled.ClientId;
        job.ClientName = scheduled.ClientName;
        job.TargetDocument = plan.DocumentId;
        var previous = PackRunArguments.Active;
        PackRunArguments.Active = arguments;
        try
        {
            ActionCommandExecutor.Execute(application, job, startedAt, managedGate: action =>
            {
                executionGate(application);
                var document = ConsentSession.ResolveTarget(application, plan.DocumentId);
                if (ConsentSession.Binding("run-tool", action, document, plan.InputBinding).Fingerprint() != plan.Review.Binding)
                    throw new InvalidOperationException("The saved tool changed after file validation. Review it again.");
            }, managedCompleted: response =>
            {
                response.Command = PackBridgeRoutes.QueueFileRun;
                if (!response.Success || response.Data is not ActionResultData result || result.Cancelled == true)
                {
                    output.Write(response);
                    return;
                }
                var previewDocument = plan.RequiresPreview && plan.Request.DryRun && result.RolledBack == true
                    ? ConsentSession.ResolveTarget(application, plan.DocumentId) : null;
                var state = previewDocument is null ? null : ConfirmationStore.State(previewDocument);
                runOutsideSlot(token =>
                {
                    if (state is not null) _ = PackRunReceipt.Read(result, true, arguments, token);
                    if (!plan.Request.DryRun) Publish(result, response, arguments, scope, transfers, token);
                    result.InputDigests = arguments.Inputs.Hashes.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => new PackRunInputDigest(pair.Key, pair.Value,
                            plan.Request.InputFiles.Single(input => input.InputName == pair.Key).Extension)).ToArray();
                    result.ElementCounts = arguments.Elements.ToDictionary(pair => pair.Key, pair => pair.Value.Length, StringComparer.Ordinal);
                    return _ =>
                    {
                        if (state is not null)
                        {
                            result.PreviewId = Guid.NewGuid().ToString("N");
                            _previews.Set(result.PreviewId, new(plan.PreviewBinding, state, scope.Client, scope.Origin,
                                DateTimeOffset.UtcNow + CodeConsent.Lifetime));
                        }
                        output.Write(response);
                    };
                });
            });
        }
        finally { PackRunArguments.Active = previous; }
    }

    private static void Publish(ActionResultData result, CommandResponse<ActionResultData> response, PackRunArguments arguments,
        PackBridgeScope scope, PackTransfers transfers, CancellationToken token)
    {
        var publication = arguments.Artifacts.Publish(arguments.Form, token);
        var artifacts = new List<PackArtifact>(publication.Files.Length);
        var omitted = publication.Omitted;
        var error = publication.Error;
        foreach (var file in publication.Files)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using var guard = PackRunDirectory.GuardFileParent(file.Path);
                using var input = File.OpenRead(file.Path);
                var artifact = transfers.Publish(scope, file.Name, input, 50_000_000);
                if (artifact.Bytes != file.Bytes || artifact.Sha256 != file.Sha256)
                    throw new InvalidDataException("The published output changed.");
                artifacts.Add(artifact);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or OperationCanceledException)
            {
                omitted++;
                error ??= "A managed output could not be delivered. The model outcome is unchanged.";
            }
        }
        result.Artifacts = artifacts.ToArray();
        if (omitted == 0) return;
        result.ArtifactError = error;
        result.SkippedCount = (int)Math.Min(int.MaxValue, (long)result.SkippedCount.GetValueOrDefault() + omitted);
        response.SkippedCount = result.SkippedCount;
        response.Partial = true;
    }

    private static (string Scalar, IReadOnlyDictionary<string, long[]> Elements) SplitArguments(string json, ToolFormBlock[] form)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > 65536) throw new InvalidDataException("Saved-tool arguments exceed 64 KiB UTF-8.");
        using var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, new XmlDictionaryReaderQuotas
        {
            MaxDepth = 8,
            MaxStringContentLength = 65536,
            MaxArrayLength = 65536
        });
        var root = XElement.Load(reader);
        if ((string?)root.Attribute("type") != "object") throw new InvalidDataException("Saved-tool arguments must be an object.");
        var declared = form.Where(field => field.Kind == "elements").Select(field => field.Name).ToArray();
        var elements = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in root.Elements().ToArray())
        {
            var name = (string?)field.Attribute("item") ?? field.Name.LocalName;
            if (!seen.Add(name)) throw new InvalidDataException("Duplicate managed run argument.");
            if (!declared.Contains(name, StringComparer.Ordinal)) continue;
            if ((string?)field.Attribute("type") != "array") throw new InvalidDataException("An element input must be an explicit ID array.");
            var values = field.Elements().Select(value =>
                (string?)value.Attribute("type") == "number" && long.TryParse(value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                    ? id : throw new InvalidDataException("An element input contains an invalid ID.")).ToArray();
            if (values.Distinct().Count() != values.Length) throw new InvalidDataException("An element input contains a duplicate ID.");
            elements.Add(name, values);
            field.Remove();
        }
        if (elements.Count != declared.Length) throw new InvalidDataException("Supply an explicit ID array for every element input.");
        using var buffer = new MemoryStream();
        using (var writer = JsonReaderWriterFactory.CreateJsonWriter(buffer, Encoding.UTF8, ownsStream: false))
            root.WriteTo(writer);
        return (Encoding.UTF8.GetString(buffer.ToArray()), elements);
    }

    private sealed record Preview(string Binding, string DocumentState, string Client, JobOrigin Origin, DateTimeOffset Expires);

    private static int Year(UIApplication application) => int.Parse(application.Application.VersionNumber, CultureInfo.InvariantCulture);

    private static PackLifecycle Lifecycle(int year, Func<string?> refusal) => new(MyTools.Store, Application.AddinVersion, year, refusal);

    private static void Compile(UIApplication application, PackExchangeMember member)
    {
        var compilation = CodeExecution.Execute(application, null, null,
            new ActionJobContract { Code = member.Code, TransactionMode = member.Transaction, ToolRevision = member.Fingerprint },
            new ActionCommandExecutor.ActionFailures(), "import", null, compileOnly: true);
        if (compilation.CodeError is not null)
            throw new InvalidOperationException($"{member.Name}: {compilation.CodeError}\n" +
                string.Join("\n", compilation.Diagnostics?.Select(item => $"{item.Line}:{item.Column} {item.Id} {item.Message}") ?? []));
    }
}
