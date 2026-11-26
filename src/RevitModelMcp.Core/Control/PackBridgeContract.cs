using System.Runtime.Serialization;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Control;

internal static class PackBridgeRoutes
{
    internal const string Review = "pack-review";
    internal const string Apply = "pack-apply";
    internal const string Describe = "pack-describe";
    internal const string Export = "pack-export";
    internal const string PrepareFileRun = "pack-run-prepare";
    internal const string QueueFileRun = "pack-run-queue";
    internal const string Stage = "pack-stage";
    internal const string Fetch = "pack-fetch";
}

[DataContract]
internal sealed record PackSource(
    [property: DataMember(Name = "packId", EmitDefaultValue = false)] string? PackId = null,
    [property: DataMember(Name = "file", EmitDefaultValue = false)] PackArtifact? File = null,
    [property: DataMember(Name = "sha256", EmitDefaultValue = false)] string? Sha256 = null);

[DataContract]
internal sealed record PackReviewRequest(
    [property: DataMember(Name = "operation", IsRequired = true)] string Operation,
    [property: DataMember(Name = "source", EmitDefaultValue = false)] PackSource? Source = null,
    [property: DataMember(Name = "before", EmitDefaultValue = false)] PackSource? Before = null,
    [property: DataMember(Name = "after", EmitDefaultValue = false)] PackSource? After = null,
    [property: DataMember(Name = "allowDowngrade", EmitDefaultValue = false)] bool? AllowDowngrade = null,
    [property: DataMember(Name = "replaceModified", EmitDefaultValue = false)] string[]? ReplaceModified = null);

[DataContract]
internal sealed record PackReviewResponse(
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "review", EmitDefaultValue = false)] PackReview? Review = null,
    [property: DataMember(Name = "reviewId", EmitDefaultValue = false)] string? ReviewId = null,
    [property: DataMember(Name = "confirmToken", EmitDefaultValue = false)] string? ConfirmToken = null,
    [property: DataMember(Name = "transferId", EmitDefaultValue = false)] string? TransferId = null,
    [property: DataMember(Name = "jobId", EmitDefaultValue = false)] string? JobId = null);

[DataContract]
internal sealed record PackApplyRequest(
    [property: DataMember(Name = "reviewId", IsRequired = true)] string ReviewId,
    [property: DataMember(Name = "confirmToken", IsRequired = true)] string ConfirmToken);

[DataContract]
internal sealed record PackApplyResponse(
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "receipt", EmitDefaultValue = false)] PackReceipt? Receipt = null,
    [property: DataMember(Name = "jobId", EmitDefaultValue = false)] string? JobId = null);

[DataContract]
internal sealed record PackDescribeRequest(
    [property: DataMember(Name = "destinationName", IsRequired = true)] string DestinationName,
    [property: DataMember(Name = "destinationBinding", IsRequired = true)] string DestinationBinding,
    [property: DataMember(Name = "packId", EmitDefaultValue = false)] string? PackId = null,
    [property: DataMember(Name = "pack", EmitDefaultValue = false)] PackManifest? Pack = null,
    [property: DataMember(Name = "tools", EmitDefaultValue = false)] string[]? Tools = null);

[DataContract]
internal sealed record PackDescribeResponse(
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "review", EmitDefaultValue = false)] PackReview? Review = null,
    [property: DataMember(Name = "reviewId", EmitDefaultValue = false)] string? ReviewId = null,
    [property: DataMember(Name = "confirmToken", EmitDefaultValue = false)] string? ConfirmToken = null,
    [property: DataMember(Name = "jobId", EmitDefaultValue = false)] string? JobId = null,
    [property: DataMember(Name = "destinationName", EmitDefaultValue = false)] string? DestinationName = null,
    [property: DataMember(Name = "privateDataFindings", EmitDefaultValue = false)] string[]? PrivateDataFindings = null,
    [property: DataMember(Name = "scanComplete", EmitDefaultValue = false)] bool? ScanComplete = null);

[DataContract]
internal sealed record PackExportRequest(
    [property: DataMember(Name = "reviewId", IsRequired = true)] string ReviewId,
    [property: DataMember(Name = "confirmToken", IsRequired = true)] string ConfirmToken,
    [property: DataMember(Name = "destinationBinding", IsRequired = true)] string DestinationBinding);

[DataContract]
internal sealed record PackExportResponse(
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "receipt", EmitDefaultValue = false)] PackReceipt? Receipt = null,
    [property: DataMember(Name = "artifact", EmitDefaultValue = false)] PackArtifact? Artifact = null,
    [property: DataMember(Name = "jobId", EmitDefaultValue = false)] string? JobId = null);

[DataContract]
internal sealed record PackRunInputDigest(
    [property: DataMember(Name = "inputName", IsRequired = true)] string InputName,
    [property: DataMember(Name = "sha256", IsRequired = true)] string Sha256,
    [property: DataMember(Name = "extension", IsRequired = true)] string Extension);

[DataContract]
internal sealed record PackRunStagedInput(
    [property: DataMember(Name = "inputName", IsRequired = true)] string InputName,
    [property: DataMember(Name = "file", IsRequired = true)] PackArtifact File);

[DataContract]
internal sealed record PackFileRunPrepareRequest(
    [property: DataMember(Name = "name", IsRequired = true)] string Name,
    [property: DataMember(Name = "argumentsJson", IsRequired = true)] string ArgumentsJson,
    [property: DataMember(Name = "dryRun", IsRequired = true)] bool DryRun,
    [property: DataMember(Name = "inputFiles", IsRequired = true)] PackRunInputDigest[] InputFiles,
    [property: DataMember(Name = "revision", EmitDefaultValue = false)] string? Revision = null,
    [property: DataMember(Name = "documentId", EmitDefaultValue = false)] string? DocumentId = null,
    [property: DataMember(Name = "maxSeconds", EmitDefaultValue = false)] int? MaxSeconds = null,
    [property: DataMember(Name = "previewId", EmitDefaultValue = false)] string? PreviewId = null,
    [property: DataMember(Name = "confirmToken", EmitDefaultValue = false)] string? ConfirmToken = null);

[DataContract]
internal sealed record PackFileRunPrepareResponse(
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "preparationId", EmitDefaultValue = false)] string? PreparationId = null,
    [property: DataMember(Name = "transferId", EmitDefaultValue = false)] string? TransferId = null,
    [property: DataMember(Name = "documentId", EmitDefaultValue = false)] string? DocumentId = null,
    [property: DataMember(Name = "jobId", EmitDefaultValue = false)] string? JobId = null,
    [property: DataMember(Name = "confirmToken", EmitDefaultValue = false)] string? ConfirmToken = null);

[DataContract]
internal sealed record PackFileRunQueueRequest(
    [property: DataMember(Name = "preparationId", IsRequired = true)] string PreparationId,
    [property: DataMember(Name = "inputFiles", IsRequired = true)] PackRunStagedInput[] InputFiles);

[DataContract]
internal sealed record PackFileRunQueueResponse(
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "jobId", EmitDefaultValue = false)] string? JobId = null);
