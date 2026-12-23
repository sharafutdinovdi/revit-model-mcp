using System.Runtime.Serialization;

namespace RevitModelMcp.Core.Tools;

[DataContract]
internal sealed record PackExchange(
    [property: DataMember(Name = "format", IsRequired = true)] string Format,
    [property: DataMember(Name = "formatVersion", IsRequired = true)] int FormatVersion,
    [property: DataMember(Name = "pack", IsRequired = true)] PackManifest Pack,
    [property: DataMember(Name = "tools", IsRequired = true)] PackExchangeMember[] Tools,
    [property: DataMember(Name = "fingerprint", IsRequired = true)] string Fingerprint)
{
    internal const string FormatName = "revit-model-mcp/tool-pack";
    internal const int Version = 2;
}

[DataContract]
internal sealed record PackExchangeMember(
    [property: DataMember(Name = "format", IsRequired = true)] string Format,
    [property: DataMember(Name = "formatVersion", IsRequired = true)] int FormatVersion,
    [property: DataMember(Name = "name", IsRequired = true)] string Name,
    [property: DataMember(Name = "label", IsRequired = true)] string Label,
    [property: DataMember(Name = "description", IsRequired = true)] string Description,
    [property: DataMember(Name = "mode", IsRequired = true)] string Mode,
    [property: DataMember(Name = "testedRevitYears", IsRequired = true)] int[] TestedRevitYears,
    [property: DataMember(Name = "transaction", IsRequired = true)] string Transaction,
    [property: DataMember(Name = "parameters", IsRequired = true)] string Parameters,
    [property: DataMember(Name = "code", IsRequired = true)] string Code,
    [property: DataMember(Name = "fingerprint", IsRequired = true)] string Fingerprint,
    [property: DataMember(Name = "form", EmitDefaultValue = false)] ToolFormBlock[]? Form = null,
    [property: DataMember(Name = "icon16", EmitDefaultValue = false)] string? Icon16 = null,
    [property: DataMember(Name = "icon32", EmitDefaultValue = false)] string? Icon32 = null,
    [property: DataMember(Name = "tests", EmitDefaultValue = false)] string? Tests = null)
{
    internal const string FormatName = "revit-model-mcp/tool";
}

[DataContract]
internal sealed record PackIdentity(
    [property: DataMember(Name = "id", IsRequired = true)] string Id,
    [property: DataMember(Name = "version", IsRequired = true)] string Version,
    [property: DataMember(Name = "fingerprint", IsRequired = true)] string Fingerprint);

[DataContract]
internal sealed record PackReviewMember(
    [property: DataMember(Name = "originalName", IsRequired = true)] string OriginalName,
    [property: DataMember(Name = "finalName", IsRequired = true)] string FinalName,
    [property: DataMember(Name = "locallyModified", IsRequired = true)] bool LocallyModified,
    [property: DataMember(Name = "disposition", IsRequired = true)] string Disposition,
    [property: DataMember(Name = "before", EmitDefaultValue = false)] PackExchangeMember? Before = null,
    [property: DataMember(Name = "after", EmitDefaultValue = false)] PackExchangeMember? After = null);

[DataContract]
internal sealed record PackDiffMember(
    [property: DataMember(Name = "originalName", IsRequired = true)] string OriginalName,
    [property: DataMember(Name = "change", IsRequired = true)] string Change,
    [property: DataMember(Name = "locallyModified", IsRequired = true)] bool LocallyModified,
    [property: DataMember(Name = "changedFields", IsRequired = true)] string[] ChangedFields,
    [property: DataMember(Name = "before", EmitDefaultValue = false)] PackExchangeMember? Before = null,
    [property: DataMember(Name = "after", EmitDefaultValue = false)] PackExchangeMember? After = null);

[DataContract]
internal sealed record PackDiff(
    [property: DataMember(Name = "before", IsRequired = true)] PackIdentity Before,
    [property: DataMember(Name = "after", IsRequired = true)] PackIdentity After,
    [property: DataMember(Name = "beforeManifest", IsRequired = true)] PackManifest BeforeManifest,
    [property: DataMember(Name = "afterManifest", IsRequired = true)] PackManifest AfterManifest,
    [property: DataMember(Name = "changedFields", IsRequired = true)] string[] ChangedFields,
    [property: DataMember(Name = "members", IsRequired = true)] PackDiffMember[] Members);

[DataContract]
internal sealed record PackReview(
    [property: DataMember(Name = "operation", IsRequired = true)] string Operation,
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "members", IsRequired = true)] PackReviewMember[] Members,
    [property: DataMember(Name = "warnings", IsRequired = true)] string[] Warnings,
    [property: DataMember(Name = "partial", IsRequired = true)] bool Partial,
    [property: DataMember(Name = "skipped", IsRequired = true)] string[] Skipped,
    [property: DataMember(Name = "skippedCount", IsRequired = true)] int SkippedCount,
    [property: DataMember(Name = "identity", EmitDefaultValue = false)] PackIdentity? Identity = null,
    [property: DataMember(Name = "manifest", EmitDefaultValue = false)] PackManifest? Manifest = null,
    [property: DataMember(Name = "installed", EmitDefaultValue = false)] PackIdentity? Installed = null,
    [property: DataMember(Name = "publisherTrust", EmitDefaultValue = false)] string? PublisherTrust = null,
    [property: DataMember(Name = "revitYear", EmitDefaultValue = false)] int? RevitYear = null,
    [property: DataMember(Name = "compatible", EmitDefaultValue = false)] bool? Compatible = null,
    [property: DataMember(Name = "downgrade", EmitDefaultValue = false)] bool? Downgrade = null,
    [property: DataMember(Name = "diff", EmitDefaultValue = false)] PackDiff? Diff = null,
    [property: DataMember(Name = "reviewArtifact", EmitDefaultValue = false)] PackArtifact? ReviewArtifact = null);

internal static class PackChatReview
{
    private const string SourceDisabled = "Source review is disabled by policy.";

    internal static PackReview Mutation(PackReview review, bool canReadSource) => canReadSource ? review : review with
    {
        Members = review.Members.Select(member => member with { Before = null, After = null }).ToArray(),
        Diff = review.Diff is null ? null : review.Diff with
        {
            Members = review.Diff.Members.Select(member => member with { Before = null, After = null }).ToArray()
        },
        ReviewArtifact = null,
        Warnings = [.. review.Warnings, SourceDisabled]
    };

    internal static string? PrepareMessage(string? details, string? source, bool canReadSource)
    {
        if (details is null) return canReadSource ? null : SourceDisabled;
        return "Show the following review and ask for explicit approval before confirming.\n" +
            details + "\n\n" + (canReadSource ? source : SourceDisabled);
    }
}

[DataContract]
internal sealed record PackReceipt(
    [property: DataMember(Name = "operation", IsRequired = true)] string Operation,
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "identity", IsRequired = true)] PackIdentity Identity,
    [property: DataMember(Name = "finalNames", IsRequired = true)] string[] FinalNames,
    [property: DataMember(Name = "preservedNames", IsRequired = true)] string[] PreservedNames,
    [property: DataMember(Name = "removedNames", IsRequired = true)] string[] RemovedNames,
    [property: DataMember(Name = "retainedLooseNames", IsRequired = true)] string[] RetainedLooseNames,
    [property: DataMember(Name = "ribbonRefresh", EmitDefaultValue = false)] string? RibbonRefresh = null);

[DataContract]
internal sealed record InstalledPackSummary(
    [property: DataMember(Name = "identity")] PackIdentity Identity,
    [property: DataMember(Name = "name")] string Name,
    [property: DataMember(Name = "untrustedAiInstruction", EmitDefaultValue = false)] string? AiInstruction);

[DataContract]
internal sealed record PackToolMembership(
    [property: DataMember(Name = "name")] string Name,
    [property: DataMember(Name = "packId", EmitDefaultValue = false)] string? PackId = null,
    [property: DataMember(Name = "packName", EmitDefaultValue = false)] string? PackName = null,
    [property: DataMember(Name = "packVersion", EmitDefaultValue = false)] string? PackVersion = null,
    [property: DataMember(Name = "packMembership", EmitDefaultValue = false)] string? Membership = null);

[DataContract]
internal sealed record PackArtifact(
    [property: DataMember(Name = "artifactId", IsRequired = true)] string ArtifactId,
    [property: DataMember(Name = "name", IsRequired = true)] string Name,
    [property: DataMember(Name = "sha256", IsRequired = true)] string Sha256,
    [property: DataMember(Name = "bytes", IsRequired = true)] long Bytes);
