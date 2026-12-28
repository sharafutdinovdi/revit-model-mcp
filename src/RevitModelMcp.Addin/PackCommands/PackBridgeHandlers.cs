using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using Autodesk.Revit.UI;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Output;
using RevitModelMcp.Policy;

namespace RevitModelMcp.PackCommands;

internal interface IPackBridgeBackend
{
    PackMutation ReviewMutation(UIApplication application, PackReviewRequest request, byte[]? incoming);
    PackReview Diff(UIApplication application, PackReviewRequest request, byte[]? before, byte[]? after);
    PackExportPlan Describe(UIApplication application, PackDescribeRequest request);
    ManagedPackRun DescribeRun(UIApplication application, PackFileRunPrepareRequest request, PackBridgeScope scope, string client);
    void QueueRun(ManagedPackRun plan, PackRunStagedInput[] inputs, string? transferId, PackBridgeScope scope,
        PackTransfers transfers, CommandResponseFileWriter output, DateTimeOffset startedAt, Action stagingGate, Action<UIApplication> executionGate,
        Action<Func<CancellationToken, Action<UIApplication>>> runOutsideSlot);
}

internal sealed record PackMutation(PackReview Review, Func<Action, PackReceipt> Apply);
internal sealed record PackExportPlan(PackReview Review, Func<byte[]> Export, string[] PrivateDataFindings, bool ScanComplete);
internal sealed record ManagedPackRun(PackFileRunPrepareRequest Request, ConsentReview Review, string DocumentId, string DocumentState,
    bool RequiresConfirmation, bool RequiresPreview, string PreviewBinding, ToolFormBlock[] Form, string ScalarArguments,
    IReadOnlyDictionary<string, long[]> Elements, string InputBinding, string Transaction);

internal sealed class PackBridgeHandlers(IPackBridgeBackend backend, PackTransfers transfers) : IDisposable
{
    private const int PackBytes = 16 * 1024 * 1024;
    private const int InputBytes = 50_000_000;
    private readonly object _sync = new();
    private readonly Dictionary<string, ReviewEntry> _reviews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RunEntry> _runs = new(StringComparer.Ordinal);

    internal PackReviewResponse Review(UIApplication application, PackBridgeScope scope, PackReviewRequest request)
    {
        var sources = request.Operation switch
        {
            "install" when request.Source is not null && request.Before is null && request.After is null && request.Source.PackId is null => new[] { request.Source },
            "remove" when request.Source?.PackId is not null && request.Before is null && request.After is null => new[] { request.Source },
            "diff" when request.Source is null && request.Before is not null && request.After is not null => new[] { request.Before, request.After },
            _ => throw new ArgumentException("Invalid source selection for this pack operation.")
        };
        if (request.Operation != "install" && (request.AllowDowngrade is not null || request.ReplaceModified is not null))
            throw new ArgumentException("Only an install review accepts replacement choices.");
        foreach (var source in sources)
            if ((source.PackId is null ? 0 : 1) + (source.Sha256 is null ? 0 : 1) + (source.File is null ? 0 : 1) != 1)
                throw new ArgumentException("Specify exactly one source per pack.");
        if (MutationRefusal(request.Operation, scope.Origin) is string refusal) throw new InvalidOperationException(refusal);
        var digests = sources.Select(source => source.Sha256).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (digests.Length != 0)
        {
            var transfer = transfers.Grant(scope, digests.Select(digest => new PackTransferInput(digest, null)).ToArray(),
                request.Operation == "diff" ? 2 * PackBytes : PackBytes, () => MutationRefusal(request.Operation, scope.Origin));
            return new("transfer_required", TransferId: transfer);
        }
        if (request.Operation == "diff")
        {
            var review = backend.Diff(application, request, ReadBytes(scope, request.Before!), ReadBytes(scope, request.After!));
            return new(review.Status, BoundReview(scope, review));
        }
        var plan = backend.ReviewMutation(application, request, ReadBytes(scope, request.Source!));
        var reviewForChat = PackChatReview.Mutation(plan.Review, ConsentSession.Refusal("get-tool") is null);
        var bounded = BoundReview(scope, reviewForChat);
        if (plan.Review.Status is not ("install" or "update" or "remove" or "ready" or "downgrade")) return new(plan.Review.Status, bounded);
        var entry = AddReview(scope, plan, null, null);
        return new(plan.Review.Status, bounded, entry.Id, entry.Token);
    }

    private byte[]? ReadBytes(PackBridgeScope scope, PackSource source)
    {
        if (source.File is null) return null;
        using var input = transfers.OpenInput(scope, source.File);
        if (input.Length is < 1 or > PackBytes) throw new InvalidDataException("The pack exceeds 16 MiB or is empty.");
        var bytes = new byte[checked((int)input.Length)];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = input.Read(bytes, offset, bytes.Length - offset);
            if (read == 0) throw new EndOfStreamException("The staged pack ended unexpectedly.");
            offset += read;
        }
        return bytes;
    }

    internal bool ApplyNeedsConsent(PackApplyRequest request, PackBridgeScope scope) =>
        FindReview(scope, request.ReviewId, request.ConfirmToken)?.Mutation?.Review.Operation is "install" or "update";

    internal ConsentReview ReviewApply(UIApplication application, PackBridgeScope scope, PackApplyRequest request)
    {
        var entry = FindReview(scope, request.ReviewId, request.ConfirmToken);
        var review = entry?.Mutation?.Review ?? throw new InvalidOperationException("The pack review expired or changed. Review it again.");
        if (MutationRefusal(review.Operation, scope.Origin) is string refusal) throw new InvalidOperationException(refusal);
        var manifest = review.Manifest;
        var facts = new List<ConsentFact> { CodeReviews.PackFact(manifest?.Name, manifest?.Version) };
        facts.AddRange(CodeReviews.PublisherFacts(manifest?.Publisher, review.Identity is not null && FirstPartyPacks.IsPinned(review.Identity)));
        facts.Add(new(Loc.F("Fingerprint: {0}", review.Identity?.Fingerprint)));
        facts.Add(CodeReviews.ClientFact(ConsentSession.CurrentJob?.ClientName ?? scope.Client));
        facts.AddRange(review.Warnings.Select(warning => new ConsentFact(DisplayText.Block(Loc.Message(warning)))));
        if (!string.IsNullOrWhiteSpace(manifest?.AiInstruction))
            facts.Add(new(Loc.T("Pack author’s instructions (untrusted)"), DisplayText.Block(manifest!.AiInstruction), IsBlock: true));
        facts.AddRange(review.Members.Select(member =>
            new ConsentFact($"{member.OriginalName} → {member.FinalName}: {PackReviewWindow.DispositionText(member.Disposition)}")));
        var heading = review.Status == "update" || review.Installed is not null ? Loc.T("Update tool pack") : Loc.T("Install tool pack");
        return new(heading, null, facts, null, heading, ReviewBinding(entry!))
        {
            Warning = Loc.T("These tools run with your Windows account. Installing adds them to My tools and does not run them."),
            Changes = [.. review.Members.Where(member => member.Before is not null || member.After is not null).Select(member =>
                new ConsentChange($"{member.OriginalName}: {PackReviewWindow.DispositionText(member.Disposition)}", member.Before?.Code, member.After?.Code))]
        };
    }

    internal PackApplyResponse Apply(UIApplication application, PackBridgeScope scope, PackApplyRequest request)
    {
        var entry = TakeReview(scope, request.ReviewId, request.ConfirmToken, export: false);
        var mutation = entry.Mutation!;
        var operation = mutation.Review.Operation;
        var native = ConsentSession.Mode == CodeConsentMode.Ask && operation is "install" or "update";
        if (ConsentSession.CurrentRequiresNative && !native) throw new InvalidOperationException("Policy changed after review. Review the pack again.");
        void Boundary()
        {
            if (MutationRefusal(operation, scope.Origin) is string refusal) throw new InvalidOperationException(refusal);
            if (CancellationRequested()) throw new OperationCanceledException("Pack change cancelled.");
            if ((ConsentSession.Mode == CodeConsentMode.Ask && operation is "install" or "update") != native)
                throw new InvalidOperationException("Policy changed after review. Review the pack again.");
        }
        Boundary();
        if (native) ConsentSession.Consume(ReviewBinding(entry));
        var receipt = mutation.Apply(Boundary);
        return new(receipt.Status, receipt);
    }

    internal PackDescribeResponse Describe(UIApplication application, PackBridgeScope scope, PackDescribeRequest request)
    {
        if (!PackTransfers.SafeName(request.DestinationName) || !request.DestinationName.EndsWith(".mcptools.json", StringComparison.OrdinalIgnoreCase) ||
            !PackTransfers.IsDigest(request.DestinationBinding) || (request.PackId is not null
                ? request.Pack is not null || request.Tools is not null
                : request.Pack is null || request.Tools is not { Length: > 0 and <= 100 })) throw new ArgumentException("Invalid pack export request.");
        if (ConsentSession.Refusal("get-tool") is string refusal) throw new InvalidOperationException(refusal);
        var plan = backend.Describe(application, request);
        var bounded = BoundReview(scope, plan.Review);
        var entry = AddReview(scope, null, plan, request);
        return new(plan.Review.Status, bounded, entry.Id, entry.Token, DestinationName: request.DestinationName,
            PrivateDataFindings: plan.PrivateDataFindings, ScanComplete: plan.ScanComplete);
    }

    internal PackExportResponse Export(UIApplication application, PackBridgeScope scope, PackExportRequest request)
    {
        var entry = TakeReview(scope, request.ReviewId, request.ConfirmToken, export: true);
        if (entry.Destination!.DestinationBinding != request.DestinationBinding)
            throw new InvalidOperationException("The export destination changed. Review the export again.");
        if (ConsentSession.Refusal("get-tool") is string refusal) throw new InvalidOperationException(refusal);
        if (CancellationRequested()) throw new OperationCanceledException("Pack export cancelled.");
        var plan = entry.Export!;
        var identity = plan.Review.Identity ?? throw new InvalidOperationException("No reviewed pack identity.");
        using var payload = new MemoryStream(plan.Export(), writable: false);
        return new("exported", new PackReceipt("export", "exported", identity, [], [], [], []),
            transfers.Publish(scope, entry.Destination.DestinationName, payload, PackBytes));
    }

    internal ConsentReview ReviewRun(UIApplication application, PackBridgeScope scope, PackFileRunPrepareRequest request) =>
        DescribeRun(application, scope, request).Review;

    internal PackFileRunPrepareResponse PrepareRun(UIApplication application, PackBridgeScope scope,
        PackFileRunPrepareRequest request, out ConsentReview? review)
    {
        review = null;
        var plan = DescribeRun(application, scope, request);
        var native = ConsentSession.Mode == CodeConsentMode.Ask;
        if (ConsentSession.CurrentRequiresNative && !native) throw new InvalidOperationException("The execution policy changed after approval.");
        if (native) ConsentSession.Consume(plan.Review.Binding);
        else if (plan.RequiresConfirmation)
        {
            var identity = scope.Client + ":" + scope.Origin + ":" + plan.DocumentId;
            if (request.ConfirmToken is null)
            {
                review = plan.Review;
                return new("needs_confirmation", DocumentId: plan.DocumentId,
                    ConfirmToken: ConfirmationStore.Tokens.Issue("pack-run-prepare", identity, plan.Review.Binding, plan.DocumentState));
            }
            var result = ConfirmationStore.Tokens.Consume(request.ConfirmToken, "pack-run-prepare", identity, plan.Review.Binding, plan.DocumentState);
            if (result != DocumentConfirmationResult.Valid)
                throw new InvalidOperationException(ConfirmationStore.Rejection(result, "The model changed. Preview the run again."));
        }
        var deadline = native ? (ConsentSession.CurrentJob?.SubmittedUtc ?? DateTimeOffset.UtcNow) + CodeConsent.Lifetime
            : DateTimeOffset.UtcNow + CodeConsent.Lifetime;
        var generation = ConsentSession.Generation;
        lock (_sync)
        {
            Prune();
            if (_runs.Count >= 64) throw new InvalidOperationException("Too many pending managed runs.");
            var transfer = request.InputFiles.Length == 0 ? null : transfers.Grant(scope,
                request.InputFiles.Select(input => new PackTransferInput(input.Sha256, input.Extension, input.InputName)).ToArray(),
                InputBytes, () => RunRefusal(scope, native, deadline, generation));
            var id = Guid.NewGuid().ToString("N");
            _runs.Add(id, new(scope, plan, transfer, native, deadline, generation));
            return new("prepared", id, transfer, plan.DocumentId);
        }
    }

    internal void QueueRun(UIApplication application, PackBridgeScope scope, PackFileRunQueueRequest request, CommandResponseFileWriter output,
        DateTimeOffset startedAt, Action<Func<CancellationToken, Action<UIApplication>>> runOutsideSlot)
    {
        RunEntry entry;
        lock (_sync)
        {
            Prune();
            if (!_runs.TryGetValue(request.PreparationId, out entry!) || entry.Scope != scope)
                throw new InvalidOperationException("The run preparation expired or does not belong to this client.");
            _runs.Remove(request.PreparationId);
        }
        void Boundary(UIApplication target)
        {
            if (RunRefusal(scope, entry.Native, entry.Deadline, entry.Generation) is string refusal) throw new InvalidOperationException(refusal);
            if (CancellationRequested()) throw new OperationCanceledException("Managed file run cancelled.");
            var current = DescribeRun(target, scope, entry.Plan.Request);
            if (current.DocumentState != entry.Plan.DocumentState || current.Review.Binding != entry.Plan.Review.Binding)
                throw new InvalidOperationException("The saved tool, inputs, or target model changed. Preview it again.");
        }
        Boundary(application);
        void StagingGate()
        {
            if (RunRefusal(scope, entry.Native, entry.Deadline, entry.Generation) is string refusal)
                throw new InvalidOperationException(refusal);
        }
        var expected = entry.Plan.Request.InputFiles;
        if (request.InputFiles.Length != expected.Length || request.InputFiles.Select(input => input.InputName).Distinct().Count() != expected.Length)
            throw new InvalidDataException("The staged input set differs from the reviewed input set.");
        foreach (var input in request.InputFiles)
        {
            var match = expected.SingleOrDefault(candidate => candidate.InputName == input.InputName);
            if (match is null || match.Sha256 != input.File.Sha256 || !input.File.Name.EndsWith(match.Extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A staged input differs from its reviewed digest or extension.");
        }
        void ExecutionGate(UIApplication target)
        {
            Boundary(target);
            if (entry.Native) ConsentSession.MovePreparedGrant(entry.Plan.Review.Binding, entry.Deadline);
            ConsentSession.CurrentInputs = entry.Plan.InputBinding;
        }
        backend.QueueRun(entry.Plan, request.InputFiles, entry.TransferId, scope, transfers, output, startedAt, StagingGate, ExecutionGate, runOutsideSlot);
    }

    private ManagedPackRun DescribeRun(UIApplication application, PackBridgeScope scope, PackFileRunPrepareRequest request)
    {
        if (request.InputFiles.Length > 32 || request.InputFiles.Select(input => input.InputName).Distinct().Count() != request.InputFiles.Length ||
            request.InputFiles.Any(input => !PackTransfers.IsDigest(input.Sha256) || input.Extension is not (".csv" or ".xlsx")))
            throw new InvalidDataException("Invalid managed file input digests or formats.");
        if (RunRefusal(scope, ConsentSession.Mode == CodeConsentMode.Ask, DateTimeOffset.MaxValue) is string refusal) throw new InvalidOperationException(refusal);
        return backend.DescribeRun(application, request, scope, ConsentSession.CurrentJob?.ClientName ?? scope.Client);
    }

    private static string? RunRefusal(PackBridgeScope scope, bool native, DateTimeOffset deadline, int? generation = null) =>
        native && generation.HasValue && generation.Value != ConsentSession.Generation ? "The Revit code session was reset. Review the run again." :
        scope.Origin == JobOrigin.Http ? "Managed file runs are unavailable over HTTP." :
        deadline <= DateTimeOffset.UtcNow ? "The managed file approval expired." :
        native != (ConsentSession.Mode == CodeConsentMode.Ask) ? "The execution policy changed. Review the run again." :
        ConsentSession.ExecutionRefusal("run-tool", scope.Origin);

    private static string? MutationRefusal(string operation, JobOrigin origin)
    {
        if (operation == "diff") return ConsentSession.Refusal("get-tool");
        ActionCommandExecutor.ReadOnlyLock.Refresh();
        if (ActionCommandExecutor.ReadOnlyMode || ConsentSession.IsBatchWorker) return PolicyProvider.ReadOnlyMessage;
        return operation == "remove" ? ConsentSession.Refusal("delete-tool") : ConsentSession.ExecutionRefusal("save-tool", origin);
    }

    private PackReview BoundReview(PackBridgeScope scope, PackReview review)
    {
        using var buffer = new MemoryStream();
        new DataContractJsonSerializer(typeof(PackReview)).WriteObject(buffer, review);
        if (buffer.Length <= 256 * 1024) return review;
        buffer.Position = 0;
        var artifact = transfers.Publish(scope, "pack-review.json", buffer, 100_000_000);
        return review with
        {
            Partial = true,
            Skipped = ["Complete sources and diff are in the review artifact."],
            SkippedCount = Math.Max(1, review.Members.Length),
            ReviewArtifact = artifact,
            Members = review.Members.Select(member => member with { Before = null, After = null }).ToArray(),
            Diff = null
        };
    }

    private ReviewEntry AddReview(PackBridgeScope scope, PackMutation? mutation, PackExportPlan? export, PackDescribeRequest? destination)
    {
        lock (_sync)
        {
            Prune();
            if (_reviews.Count >= 64) throw new InvalidOperationException("Too many pending pack reviews.");
            var id = Guid.NewGuid().ToString("N");
            var entry = new ReviewEntry(id, Guid.NewGuid().ToString("N"), scope, mutation, export, destination, DateTimeOffset.UtcNow + CodeConsent.Lifetime);
            _reviews.Add(id, entry);
            return entry;
        }
    }

    private ReviewEntry? FindReview(PackBridgeScope scope, string reviewId, string token)
    {
        lock (_sync)
            return _reviews.TryGetValue(reviewId, out var entry) && entry.Scope == scope && entry.Token == token && entry.Deadline > DateTimeOffset.UtcNow
                ? entry : null;
    }

    private ReviewEntry TakeReview(PackBridgeScope scope, string id, string token, bool export)
    {
        lock (_sync)
        {
            var entry = FindReview(scope, id, token);
            if (entry is null || (entry.Export is not null) != export)
                throw new InvalidOperationException("The pack review expired, was already applied, or does not belong to this client.");
            _reviews.Remove(id);
            return entry;
        }
    }

    private static string ReviewBinding(ReviewEntry entry) => CodeSource.CodeHash($"{entry.Id}:{entry.Token}:{entry.Mutation!.Review.Identity?.Fingerprint}");
    private static bool CancellationRequested() => ResponseDelivery.CancellationRequested?.Invoke() == true;

    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in _reviews.Where(item => item.Value.Deadline <= now).ToArray()) _reviews.Remove(item.Key);
        foreach (var item in _runs.Where(item => item.Value.Deadline <= now).ToArray()) _runs.Remove(item.Key);
    }

    public void Dispose()
    {
        lock (_sync) { _reviews.Clear(); _runs.Clear(); }
    }

    private sealed record ReviewEntry(string Id, string Token, PackBridgeScope Scope, PackMutation? Mutation,
        PackExportPlan? Export, PackDescribeRequest? Destination, DateTimeOffset Deadline);
    private sealed record RunEntry(PackBridgeScope Scope, ManagedPackRun Plan, string? TransferId, bool Native, DateTimeOffset Deadline, int Generation);
}
