using System.Runtime.Serialization;
using System.Security.Cryptography;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tools;

[DataContract]
internal sealed record PackMemberBinding(
    [property: DataMember(IsRequired = true)] string OriginalName,
    [property: DataMember(IsRequired = true)] string FinalName,
    [property: DataMember] string? ApprovalBinding,
    [property: DataMember(IsRequired = true)] string PresentationHash,
    [property: DataMember(IsRequired = true)] string ExchangeFingerprint);

[DataContract]
internal sealed record PackRegistration(
    [property: DataMember(IsRequired = true)] PackIdentity Identity,
    [property: DataMember(IsRequired = true)] string InstalledAt,
    [property: DataMember(IsRequired = true)] string SnapshotHash,
    [property: DataMember(IsRequired = true)] PackMemberBinding[] Members);

internal sealed record InstalledPack(PackExchange Exchange, PackMemberBinding[] Members, string InstalledAt);
internal sealed record PackCatalogEntry(PackExchange Exchange, PackReviewMember[] Members, string InstalledAt);

[DataContract]
internal sealed record PackRegistry(
    [property: DataMember(IsRequired = true)] string Generation,
    [property: DataMember(IsRequired = true)] PackRegistration[] Entries);

internal sealed record ManagedPackMember(PackIdentity Pack, PackMemberBinding Binding,
    ToolDefinition Definition, ToolPresentation Presentation);

internal sealed class PackStore(ToolStore store)
{
    internal const string RegistryFile = ".pack-registry";
    internal const string EpochEvidence = ".pack-store";
    internal static readonly string EmptyRegistry = ToolJson.Serialize(new PackRegistry("initial", []));

    internal InstalledPack[] List()
    {
        using var storeLock = store.AcquireStoreLock();
        return ReadRegistry().Entries.Select(ReadSnapshot).ToArray();
    }

    internal InstalledPack Get(string packId)
    {
        using var storeLock = store.AcquireStoreLock();
        return ReadSnapshot(Find(ReadRegistry().Entries, packId));
    }

    internal byte[] ReadAcceptedFile(string packId)
    {
        using var storeLock = store.AcquireStoreLock();
        LoadSnapshot(Find(ReadRegistry().Entries, packId), out var bytes);
        return bytes;
    }

    /// <summary>Lists installed packs. Adds every readable member to <paramref name="saved"/> so the caller need not read it again.</summary>
    internal PackCatalogEntry[] Catalogue(IDictionary<string, SavedTool>? saved = null)
    {
        using var storeLock = store.AcquireStoreLock();
        return ReadRegistry().Entries.Select(entry =>
        {
            var installed = ReadSnapshot(entry);
            return new PackCatalogEntry(installed.Exchange, entry.Members.Select(member =>
            {
                var observed = Observe(member);
                if (saved is not null && observed is { Definition: { } definition, Presentation: { } presentation })
                    saved[member.FinalName] = new SavedTool(definition, presentation);
                var disposition = observed.Matches ? "managed" : observed.Exists ? "modified" : "missing";
                return new PackReviewMember(member.OriginalName, member.FinalName, observed.Exists && !observed.Matches,
                    disposition, observed.Exchange);
            }).ToArray(), installed.InstalledAt);
        }).ToArray();
    }

    internal PackIdentity? Owner(string finalName) => ObserveWithOwner(finalName).Owner;

    internal (MemberObservation Observation, PackIdentity? Owner) ObserveWithOwner(string finalName)
    {
        ToolStore.ValidateName(finalName);
        using var storeLock = store.AcquireStoreLock();
        foreach (var entry in ReadRegistry().Entries)
        {
            var member = entry.Members.FirstOrDefault(candidate => candidate.FinalName == finalName);
            if (member is null) continue;
            var observed = Observe(member);
            if (!observed.Matches) return (observed, null);
            VerifySnapshot(entry);
            return (observed, entry.Identity);
        }
        return (Observe(finalName, finalName), null);
    }

    internal ManagedPackMember? ResolveMember(string packId, string originalName)
    {
        using var storeLock = store.AcquireStoreLock();
        var entry = ReadRegistry().Entries.FirstOrDefault(candidate => candidate.Identity.Id == packId);
        var binding = entry?.Members.FirstOrDefault(candidate => candidate.OriginalName == originalName);
        if (entry is null || binding is null) return null;
        var observed = Observe(binding);
        if (!observed.Matches) return null;
        VerifySnapshot(entry);
        return new ManagedPackMember(entry.Identity, binding, observed.Definition!, observed.Presentation!);
    }

    internal bool HasLegacyEpoch => store.HasLegacyEpoch;

    internal (string? Payload, PackRegistration[] Entries) ReadRegistry()
    {
        var payload = PackJournal.ReadSigned(store, RegistryFile);
        if (payload is null)
        {
            if (File.Exists(Path.Combine(store.DirectoryPath, ".migration")) ||
                File.Exists(Path.Combine(store.DirectoryPath, EpochEvidence)) ||
                Directory.EnumerateFiles(store.DirectoryPath, ".pack-*.json").Any())
                throw PackJournal.IntegrityError();
            return (null, []);
        }
        try { return (payload, ToolJson.Deserialize<PackRegistry>(payload).Entries); }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception)) { throw PackJournal.IntegrityError(exception); }
    }

    internal static PackRegistration Find(PackRegistration[] registry, string packId) =>
        registry.FirstOrDefault(entry => entry.Identity.Id == packId) ?? throw new InvalidOperationException(Loc.Source("Pack not installed."));

    internal InstalledPack ReadSnapshot(PackRegistration entry) => LoadSnapshot(entry, out _);

    private InstalledPack LoadSnapshot(PackRegistration entry, out byte[] bytes)
    {
        try
        {
            using var snapshot = OpenSnapshot(entry);
            bytes = new byte[(int)snapshot.Length];
            var offset = 0;
            while (offset < bytes.Length)
            {
                var read = snapshot.Read(bytes, offset, bytes.Length - offset);
                if (read == 0) throw PackJournal.IntegrityError();
                offset += read;
            }
            using var hash = SHA256.Create();
            if (!DigestMatches(hash.ComputeHash(bytes), entry)) throw PackJournal.IntegrityError();
            var exchange = ToolShare.ParsePack(bytes);
            if (Identity(exchange) != entry.Identity || exchange.Tools.Length != entry.Members.Length)
                throw PackJournal.IntegrityError();
            for (var index = 0; index < exchange.Tools.Length; index++)
            {
                var member = entry.Members[index];
                ToolStore.ValidateName(member.FinalName);
                if (exchange.Tools[index].Name != member.OriginalName || exchange.Tools[index].Fingerprint != member.ExchangeFingerprint)
                    throw PackJournal.IntegrityError();
            }
            return new InstalledPack(exchange, entry.Members, entry.InstalledAt);
        }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception)) { throw PackJournal.IntegrityError(exception); }
    }

    private void VerifySnapshot(PackRegistration entry)
    {
        try
        {
            using var snapshot = OpenSnapshot(entry);
            using var hash = SHA256.Create();
            if (!DigestMatches(hash.ComputeHash(snapshot), entry)) throw PackJournal.IntegrityError();
        }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception)) { throw PackJournal.IntegrityError(exception); }
    }

    private FileStream OpenSnapshot(PackRegistration entry)
    {
        var path = Path.Combine(store.DirectoryPath, SnapshotFile(entry.Identity.Id));
        ToolStore.RefuseLink(path);
        var snapshot = File.OpenRead(path);
        if (snapshot.Length <= ToolShare.MaxPackBytes) return snapshot;
        snapshot.Dispose();
        throw PackJournal.IntegrityError();
    }

    private static bool DigestMatches(byte[] digest, PackRegistration entry)
    {
        const string hex = "0123456789abcdef";
        if (entry.SnapshotHash.Length != digest.Length * 2) return false;
        for (var index = 0; index < digest.Length; index++)
            if (entry.SnapshotHash[index * 2] != hex[digest[index] >> 4] ||
                entry.SnapshotHash[index * 2 + 1] != hex[digest[index] & 15]) return false;
        return true;
    }

    internal MemberObservation Observe(PackMemberBinding binding) => Observe(binding.OriginalName, binding.FinalName, binding);

    internal MemberObservation Observe(string originalName, string finalName, PackMemberBinding? binding = null)
    {
        ToolStore.ValidateName(finalName);
        var folder = Path.Combine(store.DirectoryPath, finalName);
        ToolStore.RefuseLink(folder);
        var path = Path.Combine(folder, "active");
        ToolStore.RefuseLink(path);
        if (!File.Exists(path)) return new(false, false, null, null, null, "missing");
        ToolDefinition definition;
        try { definition = store.ReadApproved(finalName); }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception))
        {
            // Without a validated current definition, a review cannot authorize replacement.
            return new(true, false, null, null, null, "unapproved");
        }
        var savedPresentation = ToolStore.ReadPresentation(store.PresentationDirectory, finalName);
        var presentation = savedPresentation ?? ToolPresentationStore.Defaults(finalName, ToolArguments.Title(definition.Parameters));
        var approval = definition.ApprovalBinding();
        var presentationHash = PresentationHash(presentation);
        PackExchangeMember? exchange = null;
        try { exchange = ToolShare.CreateMember(ToolShare.From(definition, presentation) with { Name = originalName, Pack = null }); }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception)) { }
        var matches = savedPresentation is not null && binding is not null && approval == binding.ApprovalBinding &&
            presentationHash == binding.PresentationHash && exchange?.Fingerprint == binding.ExchangeFingerprint;
        return new(true, matches, definition, presentation, exchange,
            (savedPresentation is null ? "fallback:" : "stored:") + approval + ":" + presentationHash + ":" +
            (exchange?.Fingerprint ?? CodeSource.CodeHash(presentation.SmallPng + ":" + presentation.LargePng)));
    }

    internal static string PresentationHash(ToolPresentation presentation) =>
        PresentationHash(presentation.TransactionMode, presentation.Label);

    internal static string PresentationHash(string transaction, string label) =>
        CodeSource.CodeHash(transaction + "\n" + label);

    internal static PackIdentity Identity(PackExchange exchange) => new(exchange.Pack.Id, exchange.Pack.Version, exchange.Fingerprint);

    internal static string SnapshotFile(string packId) => ".pack-" + packId + ".json";

    internal sealed record MemberObservation(bool Exists, bool Matches, ToolDefinition? Definition,
        ToolPresentation? Presentation, PackExchangeMember? Exchange, string Stamp);
}
