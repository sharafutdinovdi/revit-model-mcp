using System.Globalization;
using System.Text;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tools;

internal sealed class PackLifecyclePlan(
    PackReview review, string binding, string storePath, int revitYear,
    string productVersion, string? snapshot, string? snapshotHash, string packId, bool allowDowngrade, string[] replaceModified)
{
    internal PackReview Review { get; } = review;
    internal string Binding { get; } = binding;
    internal string StorePath { get; } = storePath;
    internal int RevitYear { get; } = revitYear;
    internal string ProductVersion { get; } = productVersion;
    internal string? Snapshot { get; } = snapshot;
    internal string? SnapshotHash { get; } = snapshotHash;
    internal string PackId { get; } = packId;
    internal bool AllowDowngrade { get; } = allowDowngrade;
    internal IReadOnlyCollection<string> ReplaceModified { get; } = Array.AsReadOnly(replaceModified);
}

internal sealed class PackLifecycle(ToolStore store, string productVersion, int revitYear,
    Func<string?> mutationRefusal, IReadOnlyDictionary<string, IReadOnlyList<string>>? pins = null)
{
    private readonly PackStore _packs = new(store);

    internal PackLifecyclePlan ReviewInstall(PackExchange exchange, bool allowDowngrade = false,
        IEnumerable<string>? replaceModified = null)
    {
        CheckGate();
        if (exchange is null) throw new ArgumentNullException(nameof(exchange));
        var snapshot = ToolShare.ToPackText(exchange);
        return ReviewInstall(Parse(snapshot), snapshot, allowDowngrade, replaceModified);
    }

    internal PackLifecyclePlan ReviewInstall(byte[] acceptedBytes, bool allowDowngrade = false,
        IEnumerable<string>? replaceModified = null)
    {
        CheckGate();
        if (acceptedBytes is null) throw new ArgumentNullException(nameof(acceptedBytes));
        if (acceptedBytes.Length > ToolShare.MaxPackBytes) throw new ArgumentException(Loc.Source("The pack is larger than 16 MiB."));
        var bytes = (byte[])acceptedBytes.Clone();
        return ReviewInstall(ToolShare.ParsePack(bytes), Encoding.UTF8.GetString(bytes), allowDowngrade, replaceModified);
    }

    private PackLifecyclePlan ReviewInstall(PackExchange exchange, string snapshot, bool allowDowngrade,
        IEnumerable<string>? replaceModified)
    {
        var replacements = replaceModified?.OrderBy(name => name, StringComparer.Ordinal).ToArray() ?? [];
        if (replacements.Distinct(StringComparer.Ordinal).Count() != replacements.Length)
            throw new ArgumentException(Loc.Source("Modified member choices must not be repeated."));
        foreach (var name in replacements) ToolStore.ValidateName(name);
        var snapshotHash = CodeSource.CodeHash(snapshot);
        using var storeLock = store.AcquireStoreLock();
        var planned = PlanInstall(exchange, allowDowngrade, replacements);
        return new PackLifecyclePlan(planned.Review, BindArtifact(planned.Binding, snapshotHash, allowDowngrade),
            store.DirectoryPath, revitYear, productVersion, snapshot, snapshotHash, exchange.Pack.Id, allowDowngrade, replacements);
    }

    internal PackLifecyclePlan ReviewRemove(string packId)
    {
        CheckGate();
        using var storeLock = store.AcquireStoreLock();
        var planned = PlanRemove(packId);
        return new PackLifecyclePlan(planned.Review, planned.Binding, store.DirectoryPath, revitYear,
            productVersion, null, null, packId, false, []);
    }

    internal PackDiff Diff(PackExchange before, PackExchange after) =>
        BuildDiff(ExchangeSide(Parse(ToolShare.ToPackText(before))), ExchangeSide(Parse(ToolShare.ToPackText(after))));

    internal PackDiff Diff(string installedPackId, PackExchange after)
    {
        using var storeLock = store.AcquireStoreLock();
        return BuildDiff(InstalledSide(_packs.Get(installedPackId)), ExchangeSide(Parse(ToolShare.ToPackText(after))));
    }

    internal PackDiff Diff(PackExchange before, string installedPackId)
    {
        using var storeLock = store.AcquireStoreLock();
        return BuildDiff(ExchangeSide(Parse(ToolShare.ToPackText(before))), InstalledSide(_packs.Get(installedPackId)));
    }

    internal PackDiff Diff(string beforePackId, string afterPackId)
    {
        using var storeLock = store.AcquireStoreLock();
        return BuildDiff(InstalledSide(_packs.Get(beforePackId)), InstalledSide(_packs.Get(afterPackId)));
    }

    internal PackReceipt Apply(PackLifecyclePlan plan, Action<PackExchangeMember> compile, CancellationToken cancellationToken = default)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        if (compile is null) throw new ArgumentNullException(nameof(compile));
        CheckGate(cancellationToken);
        if (plan.StorePath != store.DirectoryPath || plan.RevitYear != revitYear || plan.ProductVersion != productVersion)
            throw StaleReview();
        if (plan.Review.Status is not ("install" or "update" or "remove"))
            throw new InvalidOperationException(Loc.Source("The review does not authorize a pack change."));

        var exchange = plan.Snapshot is null ? null : Parse(plan.Snapshot);
        if (exchange is not null)
        {
            CheckCompatibility(exchange);
            foreach (var member in exchange.Tools)
            {
                CheckGate(cancellationToken);
                compile(member);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // The compiler can inspect, but cannot redefine, the incoming members.
            exchange = Parse(plan.Snapshot!);
        }

        using var storeLock = store.AcquireStoreLock();
        CheckGate(cancellationToken);
        var planned = exchange is null ? PlanRemove(plan.PackId) : PlanInstall(exchange, plan.AllowDowngrade, plan.ReplaceModified);
        if (BindArtifact(planned.Binding, plan.SnapshotHash, plan.AllowDowngrade) != plan.Binding ||
            planned.Review.Status != plan.Review.Status) throw StaleReview();
        return Commit(planned, exchange, plan.Snapshot, plan.SnapshotHash, cancellationToken);
    }

    private static string BindArtifact(string binding, string? snapshotHash, bool allowDowngrade) =>
        snapshotHash is null ? binding : CodeSource.CodeHash(binding + ":" + snapshotHash + ":" + allowDowngrade);

    private PlannedChange PlanInstall(PackExchange exchange, bool allowDowngrade, IReadOnlyCollection<string> replacements)
    {
        var identity = PackStore.Identity(exchange);
        var warnings = CheckCompatibility(exchange);
        var (registry, entries) = _packs.ReadRegistry();
        var registered = entries.FirstOrDefault(candidate => candidate.Identity.Id == identity.Id);
        var installed = registered is null ? null : _packs.ReadSnapshot(registered);
        var matches = installed?.Members.ToDictionary(member => member.OriginalName, member => _packs.Observe(member), StringComparer.Ordinal)
            ?? new Dictionary<string, PackStore.MemberObservation>(StringComparer.Ordinal);
        var installedBindings = installed?.Members.ToDictionary(member => member.OriginalName, StringComparer.Ordinal)
            ?? new Dictionary<string, PackMemberBinding>(StringComparer.Ordinal);
        var identityBefore = registered?.Identity;
        var comparison = identityBefore is null ? 1 : PackManifest.CompareVersions(identity.Version, identityBefore.Version);
        var status = identityBefore is null ? "install" : identityBefore.Fingerprint == identity.Fingerprint ? "alreadyInstalled" :
            comparison == 0 ? "conflict" : comparison < 0 && !allowDowngrade ? "downgradeRequired" : "update";
        if (status == "install" && !PackRibbonPlan.FitsPermanently(entries.Length, addsPack: true))
            throw new InvalidOperationException(Loc.Source("The installed pack panel limit is {0}.", PackRibbonPlan.PackCapacity));
        var incoming = exchange.Tools.Select(member => member.Name).ToArray();
        var allowedChoices = matches.Where(entry => entry.Value.Exists && !entry.Value.Matches && entry.Value.Exchange is not null &&
                incoming.Contains(entry.Key, StringComparer.Ordinal)).Select(entry => entry.Key);
        if (replacements.Except(allowedChoices, StringComparer.Ordinal).Any())
            throw new InvalidOperationException(Loc.Source("Only a reviewed modified member present in the incoming pack can be replaced."));

        var names = status is "install" or "update"
            ? AllocateNames(identity.Id, incoming, installedBindings, entries)
            : installedBindings.ToDictionary(entry => entry.Key, entry => entry.Value.FinalName, StringComparer.Ordinal);
        var members = new List<PlannedMember>(exchange.Tools.Length + installedBindings.Count);
        foreach (var member in exchange.Tools)
        {
            if (!names.TryGetValue(member.Name, out var finalName)) continue;
            var previous = matches.TryGetValue(member.Name, out var observed)
                ? observed : _packs.Observe(member.Name, finalName);
            var modified = previous.Exists && !previous.Matches;
            var disposition = status is not ("install" or "update") ? "unchanged" :
                !previous.Exists ? "install" :
                modified ? replacements.Contains(member.Name) ? "replace" : "preserve" :
                previous.Exchange?.Fingerprint == member.Fingerprint ? "unchanged" : "replace";
            members.Add(new(new PackReviewMember(member.Name, finalName, modified, disposition, previous.Exchange, member), previous));
        }
        if (installed is not null)
            foreach (var binding in installed.Members)
            {
                if (incoming.Contains(binding.OriginalName, StringComparer.Ordinal)) continue;
                var observed = matches[binding.OriginalName];
                var disposition = status != "update" ? "unchanged" : RemovalDisposition(observed);
                members.Add(new(new PackReviewMember(binding.OriginalName, binding.FinalName, observed.Exists && !observed.Matches,
                    disposition, observed.Exchange), observed));
            }
        CheckCapacity(members);
        var diff = installed is null ? null : BuildDiff(InstalledSide(installed, matches), ExchangeSide(exchange));
        var review = new PackReview(identityBefore is null ? "install" : "update", status, members.Select(member => member.Review).ToArray(),
            warnings, false, [], 0, identity, exchange.Pack, identityBefore, IsPinned(identity) ? "pinned" : "unverified",
            revitYear, exchange.Pack.RevitYears is not { Length: > 0 } years || years.Contains(revitYear), comparison < 0, diff);
        return Plan(review, members, registry, entries);
    }

    private PlannedChange PlanRemove(string packId)
    {
        var (registry, entries) = _packs.ReadRegistry();
        var registered = PackStore.Find(entries, packId);
        var installed = _packs.ReadSnapshot(registered);
        var members = installed.Members.Select(binding =>
        {
            var observed = _packs.Observe(binding);
            return new PlannedMember(new PackReviewMember(binding.OriginalName, binding.FinalName, observed.Exists && !observed.Matches,
                RemovalDisposition(observed), observed.Exchange), observed);
        }).ToArray();
        var review = new PackReview("remove", "remove", members.Select(member => member.Review).ToArray(), LegacyWarning(), false, [], 0,
            registered.Identity, installed.Exchange.Pack, registered.Identity, IsPinned(registered.Identity) ? "pinned" : "unverified");
        return Plan(review, members, registry, entries);
    }

    private static PlannedChange Plan(PackReview review, IReadOnlyList<PlannedMember> members, string? registry, PackRegistration[] entries)
    {
        var binding = new StringBuilder();
        binding.AppendLine(PackJournal.Hash(registry)).AppendLine(review.Operation).AppendLine(review.Status)
            .AppendLine(review.Identity!.Fingerprint).AppendLine(review.PublisherTrust);
        foreach (var member in members)
            binding.Append(member.Review.OriginalName).Append(':').Append(member.Review.FinalName).Append(':')
                .Append(member.Review.Disposition).Append(':').AppendLine(member.Observed.Stamp);
        return new(review, CodeSource.CodeHash(binding.ToString()), members, registry, entries);
    }

    private Dictionary<string, string> AllocateNames(string packId, string[] incoming,
        Dictionary<string, PackMemberBinding> retained, PackRegistration[] registry)
    {
        var occupied = new HashSet<string>(store.ToolDirectories().Select(path => Path.GetFileName(path)!), StringComparer.OrdinalIgnoreCase);
        foreach (var pack in registry)
            foreach (var member in pack.Members)
                occupied.Add(member.FinalName);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var original in incoming)
            if (retained.TryGetValue(original, out var old)) names.Add(original, old.FinalName);
            else if (occupied.Add(original)) names.Add(original, original);

        var prefix = packId.Replace('.', '_').Replace('-', '_');
        if (prefix[0] is >= '0' and <= '9') prefix = "pack_" + prefix;
        foreach (var original in incoming.OrderBy(name => name, StringComparer.Ordinal))
        {
            if (names.ContainsKey(original)) continue;
            var root = prefix + "_" + original;
            for (var index = 1; index <= ToolStore.MaxTools; index++)
            {
                var suffix = index == 1 ? "" : "_" + index.ToString(CultureInfo.InvariantCulture);
                var candidate = root[..Math.Min(root.Length, 48 - suffix.Length)] + suffix;
                if (!occupied.Add(candidate)) continue;
                names.Add(original, candidate);
                break;
            }
            if (!names.ContainsKey(original)) throw new InvalidOperationException(Loc.Source("No available tool name remains for {0}.", original));
        }
        return names;
    }

    private void CheckCapacity(IReadOnlyList<PlannedMember> members)
    {
        var added = 0;
        var removed = 0;
        foreach (var member in members)
        {
            if (member.Review.Disposition == "install") added++;
            if (member.Review.Disposition == "remove") removed++;
        }
        if (added != 0 && store.ActiveCount() + added - removed > ToolStore.MaxTools)
            throw new InvalidOperationException(Loc.Source("The saved tool limit is 200."));
    }

    private PackReceipt Commit(PlannedChange plan, PackExchange? exchange, string? snapshot, string? snapshotHash,
        CancellationToken cancellationToken)
    {
        var identity = plan.Review.Identity!;
        var files = new List<PackFileChange>();
        var created = new HashSet<string>(StringComparer.Ordinal);
        var removed = new List<string>();
        var retained = new List<string>();
        var preserved = new List<string>();
        var saved = new List<string>();
        var bindings = new List<PackMemberBinding>();
        var installedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        store.EnsureKey();
        foreach (var member in plan.Members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var review = member.Review;
            var name = review.FinalName;
            switch (review.Disposition)
            {
                case "remove":
                    removed.Add(name);
                    Change(name + "/active", null);
                    Change(".presentation/" + name + ".json", null);
                    break;
                case "detach":
                    retained.Add(name);
                    break;
                case "preserve":
                    preserved.Add(name);
                    var accepted = review.After!;
                    bindings.Add(new(review.OriginalName, name, null,
                        PackStore.PresentationHash(accepted.Transaction, accepted.Label), accepted.Fingerprint));
                    break;
                case "unchanged":
                    preserved.Add(name);
                    bindings.Add(Binding(member, member.Observed.Definition!, member.Observed.Presentation!));
                    break;
                case "install":
                case "replace":
                    var incoming = review.After!;
                    var previous = member.Observed.Definition;
                    var revision = ToolDefinition.Hash(incoming.Code);
                    var definition = new ToolDefinition
                    {
                        Name = name,
                        Description = incoming.Description,
                        Code = incoming.Code,
                        Mode = incoming.Mode,
                        TestedRevitYears = incoming.TestedRevitYears,
                        Parameters = incoming.Parameters,
                        Created = installedAt,
                        Author = exchange!.Pack.Publisher,
                        Revision = revision,
                        ReplacedRevision = previous is null ? "" : previous.Revision == revision ? previous.ReplacedRevision : previous.Revision,
                        Form = incoming.Form,
                        PackTransaction = incoming.Transaction,
                        Tests = incoming.Tests
                    };
                    definition.Validate();
                    var preference = member.Observed.Presentation ?? new ToolPresentation();
                    var presentation = preference with
                    {
                        Label = incoming.Label,
                        TransactionMode = incoming.Transaction,
                        SmallPng = incoming.Icon16 ?? "",
                        LargePng = incoming.Icon32 ?? "",
                        LastArguments = ToolArguments.KeepCompatible(incoming.Parameters, preference.LastArguments)
                    };
                    ToolPresentationStore.Validate(presentation);
                    var payload = definition.ApprovalPayload();
                    Change(name + "/" + definition.Revision + ".json", payload);
                    Change(name + "/" + definition.Revision + ".approved", store.ApprovalSignature(payload));
                    Change(".presentation/" + name + ".json", ToolJson.Serialize(presentation));
                    Change(name + "/active", definition.Revision);
                    saved.Add(name);
                    bindings.Add(Binding(member, definition, presentation));
                    break;
            }
        }
        var entries = plan.Entries.Where(entry => entry.Identity.Id != identity.Id).ToList();
        Change(PackStore.SnapshotFile(identity.Id), snapshot);
        if (snapshot is not null)
            entries.Add(new PackRegistration(identity, installedAt, snapshotHash!, bindings.ToArray()));
        if (plan.Registry is null) Change(PackStore.EpochEvidence, "tools-v2");
        var registry = ToolJson.Serialize(new PackRegistry(Guid.NewGuid().ToString("N"),
            entries.OrderBy(entry => entry.Identity.Id, StringComparer.Ordinal).ToArray()));
        var journal = new PackJournalEntry(PackJournal.Hash(plan.Registry), PackJournal.Hash(registry)!,
            files.ToArray(), created.ToArray(), removed.ToArray(), saved.ToArray());
        CheckGate(cancellationToken);
        PackJournal.Commit(store, registry, journal, () =>
        {
            CheckGate(cancellationToken);
            if (exchange is not null) CheckCompatibility(exchange);
        });
        return new PackReceipt(plan.Review.Operation, "completed", identity, bindings.Select(binding => binding.FinalName).ToArray(),
            preserved.ToArray(), removed.ToArray(), retained.ToArray());

        void Change(string path, string? value)
        {
            var change = PackJournal.Capture(store, path, value);
            if (change.Before == change.After) return;
            var separator = path.IndexOf('/');
            if (value is not null && separator >= 0)
            {
                var directory = path[..separator];
                if (!Directory.Exists(Path.Combine(store.DirectoryPath, directory))) created.Add(directory);
            }
            files.Add(change);
        }
    }

    private static PackMemberBinding Binding(PlannedMember member, ToolDefinition definition, ToolPresentation presentation) =>
        new(member.Review.OriginalName, member.Review.FinalName, definition.ApprovalBinding(),
            PackStore.PresentationHash(presentation), member.Review.After!.Fingerprint);

    private static string RemovalDisposition(PackStore.MemberObservation observed) =>
        observed.Matches ? "remove" : observed.Exists ? "detach" : "missing";

    private static PackExchange Parse(string snapshot) => ToolShare.ParsePack(Encoding.UTF8.GetBytes(snapshot));

    private bool IsPinned(PackIdentity identity) =>
        (pins ?? FirstPartyPacks.Pins).TryGetValue(identity.Id, out var fingerprints) &&
        fingerprints.Contains(identity.Fingerprint, StringComparer.Ordinal);

    private string[] CheckCompatibility(PackExchange exchange) => ToolShare.CheckPackCompatibility(exchange, productVersion, revitYear,
        IsPinned(PackStore.Identity(exchange)) ? exchange.Fingerprint : null).Concat(LegacyWarning()).ToArray();

    private string[] LegacyWarning() => _packs.HasLegacyEpoch
        ? [Loc.Source("Older product versions use a separate tool store. Later changes in that store are not imported.")] : [];

    private void CheckGate(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mutationRefusal() is string refusal) throw new InvalidOperationException(refusal);
    }

    private static InvalidOperationException StaleReview() => new(Loc.Source("The pack or its tools changed. Review it again before applying."));

    private static DiffSide ExchangeSide(PackExchange exchange) =>
        new(exchange, exchange.Tools.Select(member => new DiffDefinition(member.Name, member, false)).ToArray());

    private DiffSide InstalledSide(InstalledPack installed, Dictionary<string, PackStore.MemberObservation>? observations = null) =>
        new(installed.Exchange, installed.Members.Select(binding =>
        {
            var observed = observations is null ? _packs.Observe(binding) : observations[binding.OriginalName];
            return new DiffDefinition(binding.OriginalName, observed.Exchange, observed.Exists && !observed.Matches);
        }).ToArray());

    private static PackDiff BuildDiff(DiffSide before, DiffSide after)
    {
        var beforeMembers = before.Members.ToDictionary(member => member.Name, StringComparer.Ordinal);
        var afterMembers = after.Members.ToDictionary(member => member.Name, StringComparer.Ordinal);
        var members = after.Members.Select(member => member.Name).Concat(before.Members.Select(member => member.Name))
            .Distinct(StringComparer.Ordinal).Select(name =>
            {
                beforeMembers.TryGetValue(name, out var earlier);
                afterMembers.TryGetValue(name, out var later);
                var old = earlier?.Definition;
                var current = later?.Definition;
                var modified = earlier?.Modified == true || later?.Modified == true;
                var fields = old is not null && current is not null ? MemberFields(old, current) : [];
                if (modified) fields = [.. fields, "provenance"];
                var change = (old, current) switch
                {
                    (null, not null) => "added",
                    (not null, null) => "removed",
                    _ => fields.Length == 0 ? "unchanged" : "changed"
                };
                return new PackDiffMember(name, change, modified, fields, old, current);
            }).ToArray();
        var beforeManifest = before.Exchange.Pack;
        var afterManifest = after.Exchange.Pack;
        var metadata = ManifestFields(beforeManifest, afterManifest);
        if (!before.Exchange.Tools.Select(member => member.Name).SequenceEqual(after.Exchange.Tools.Select(member => member.Name)))
            metadata = [.. metadata, "memberOrder"];
        return new PackDiff(PackStore.Identity(before.Exchange), PackStore.Identity(after.Exchange), beforeManifest, afterManifest, metadata, members);
    }

    private static string[] ManifestFields(PackManifest before, PackManifest after) => Changed(
        ("id", before.Id != after.Id), ("name", before.Name != after.Name), ("version", before.Version != after.Version),
        ("minProductVersion", before.MinProductVersion != after.MinProductVersion), ("publisher", before.Publisher != after.Publisher),
        ("description", before.Description != after.Description), ("publisherUrl", before.PublisherUrl != after.PublisherUrl),
        ("homepage", before.Homepage != after.Homepage), ("support", before.Support != after.Support), ("licence", before.Licence != after.Licence),
        ("revitYears", !(before.RevitYears ?? []).SequenceEqual(after.RevitYears ?? [])), ("aiInstruction", before.AiInstruction != after.AiInstruction),
        ("capabilities", !(before.Capabilities ?? []).SequenceEqual(after.Capabilities ?? [])), ("source", before.Source != after.Source),
        ("icon16", before.Icon16 != after.Icon16), ("icon32", before.Icon32 != after.Icon32));

    private static string[] MemberFields(PackExchangeMember before, PackExchangeMember after) => Changed(
        ("label", before.Label != after.Label), ("description", before.Description != after.Description), ("mode", before.Mode != after.Mode),
        ("testedRevitYears", !before.TestedRevitYears.SequenceEqual(after.TestedRevitYears)), ("transaction", before.Transaction != after.Transaction),
        ("parameters", before.Parameters != after.Parameters), ("code", before.Code != after.Code),
        ("form", ToolJson.Serialize(before.Form) != ToolJson.Serialize(after.Form)), ("icon16", before.Icon16 != after.Icon16), ("icon32", before.Icon32 != after.Icon32),
        ("tests", before.Tests != after.Tests));

    private static string[] Changed(params (string Name, bool Changed)[] fields) =>
        fields.Where(field => field.Changed).Select(field => field.Name).ToArray();

    private sealed record DiffDefinition(string Name, PackExchangeMember? Definition, bool Modified);
    private sealed record DiffSide(PackExchange Exchange, DiffDefinition[] Members);
    private sealed record PlannedMember(PackReviewMember Review, PackStore.MemberObservation Observed);
    private sealed record PlannedChange(PackReview Review, string Binding, IReadOnlyList<PlannedMember> Members,
        string? Registry, PackRegistration[] Entries);
}
