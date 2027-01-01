using System.Runtime.Serialization;

namespace RevitModelMcp.Core.Models;

[DataContract]
public sealed class CommandResponse<T>
{
    [DataMember(Name = "command", Order = 1)]
    public string Command { get; set; } = string.Empty;

    [DataMember(Name = "success", Order = 2)]
    public bool Success { get; set; }

    [DataMember(Name = "partial", Order = 3)]
    public bool Partial { get; set; }

    [DataMember(Name = "data", Order = 4, EmitDefaultValue = false)]
    public T? Data { get; set; }

    [DataMember(Name = "message", Order = 5, EmitDefaultValue = false)]
    public string? Message { get; set; }

    [DataMember(Name = "elapsedMs", Order = 6)]
    public long ElapsedMs { get; set; }

    [DataMember(Name = "responder", Order = 7)]
    public ResponderInfo Responder { get; set; } = new();

    [DataMember(Name = "error", Order = 8, EmitDefaultValue = false)]
    public string? Error { get; set; }

    [DataMember(Name = "activeView", Order = 9, EmitDefaultValue = false)]
    public string? ActiveView { get; set; }

    [DataMember(Name = "viewOpened", Order = 10, EmitDefaultValue = false)]
    public bool? ViewOpened { get; set; }

    [DataMember(Name = "dialogsSuppressed", Order = 11, EmitDefaultValue = false)]
    public List<string>? DialogsSuppressed { get; set; }

    [DataMember(Name = "warningsDismissed", Order = 12, EmitDefaultValue = false)]
    public List<string>? WarningsDismissed
    {
        get => warningsDismissed is { Count: > 0 } ? warningsDismissed : null;
        set => warningsDismissed = value;
    }

    [DataMember(Name = "correlationId", Order = 13, EmitDefaultValue = false)]
    public string? CorrelationId { get; set; }

    [DataMember(Name = "client", Order = 14, EmitDefaultValue = false)]
    public ClientIdentity? Client { get; set; }

    [DataMember(Name = "jobId", Order = 15, EmitDefaultValue = false)]
    public string? JobId { get; set; }

    [DataMember(Name = "queuedMs", Order = 16, EmitDefaultValue = false)]
    public long? QueuedMs { get; set; }

    [DataMember(Name = "retryAfterMs", Order = 17, EmitDefaultValue = false)]
    public int? RetryAfterMs { get; set; }

    [DataMember(Name = "skipped", Order = 18, EmitDefaultValue = false)]
    public List<SkippedRead>? Skipped { get; set; }

    [DataMember(Name = "skippedCount", Order = 19, EmitDefaultValue = false)]
    public int? SkippedCount { get; set; }

    /// <summary>Effective machine policy, set on ping only. Values hold no paths or secrets.</summary>
    [DataMember(Name = "policy", Order = 20, EmitDefaultValue = false)]
    public Dictionary<string, string>? Policy { get; set; }

    [DataMember(Name = "readOnly", Order = 21, EmitDefaultValue = false)]
    public Control.ReadOnlyLockState? ReadOnly { get; set; }

    [DataMember(Name = "enabledToolsets", Order = 22, EmitDefaultValue = false)]
    public string[]? EnabledToolsets { get; set; }

    [OnSerializing]
    private void AddJobMetadata(StreamingContext context)
    {
        if (SkippedReadDiagnostics.Current is not null || Skipped is not null ||
            Data is ModelSnapshotData or FamilyAuditData or ApiLookupResult or ElementCaptureData)
        {
            var diagnostics = SkippedReadDiagnostics.ForResponse(Data, Skipped, SkippedCount ?? 0);
            Skipped = diagnostics.Items;
            SkippedCount = diagnostics.Count;
            Partial |= diagnostics.Count > 0;
        }
        var metadata = JobResponseMetadata.Current;
        if (metadata is null || JobId is not null) return;
        Client = metadata.Client;
        JobId = metadata.JobId;
        QueuedMs = metadata.QueuedMs;
    }

    private List<string>? warningsDismissed;

    public static CommandResponse<T> Ok(string command, T data, long elapsedMs, string? message = null)
    {
        return new CommandResponse<T>
        {
            Command = command,
            Success = true,
            Data = data,
            Message = message,
            ElapsedMs = elapsedMs
        };
    }

    public static CommandResponse<T> PartialResult(
        string command,
        T data,
        string message,
        long elapsedMs)
    {
        return new CommandResponse<T>
        {
            Command = command,
            Success = false,
            Partial = true,
            Data = data,
            Message = message,
            ElapsedMs = elapsedMs
        };
    }

    public static CommandResponse<T> Fail(string command, string message, long elapsedMs, string? correlationId = null)
    {
        return new CommandResponse<T>
        {
            Command = command,
            Success = false,
            CorrelationId = correlationId,
            Message = message,
            ElapsedMs = elapsedMs
        };
    }

    public static CommandResponse<T> ViewNotFound(string command, string view, long elapsedMs)
    {
        var pendingHint = command == "export-view"
            ? " The view may come from a job that is still running or waiting for confirmation; check it with revit_jobs."
            : string.Empty;
        return Fail(command, $"View '{view}' was not found. Use list-views to see available views.{pendingHint}", elapsedMs);
    }

    public static CommandResponse<T> ElementNotFound(string command, long id, long elapsedMs)
    {
        return Fail(command, $"Element with id {id} was not found.", elapsedMs);
    }
}

[DataContract]
public sealed record ClientIdentity
{
    [DataMember(Name = "name")] public string Name { get; init; } = "unknown";
    [DataMember(Name = "id")] public string Id { get; init; } = "unknown";
}

public sealed record JobResponseMetadata(ClientIdentity Client, string JobId, long QueuedMs)
{
    [ThreadStatic] public static JobResponseMetadata? Current;
}

[DataContract]
public sealed record JobListData
{
    [DataMember(Name = "jobs")] public List<JobSummary> Jobs { get; init; } = [];
}

[DataContract]
public sealed record JobSummary
{
    [DataMember(Name = "jobId")] public string JobId { get; init; } = string.Empty;
    [DataMember(Name = "clientName")] public string ClientName { get; init; } = string.Empty;
    [DataMember(Name = "command")] public string Command { get; init; } = string.Empty;
    [DataMember(Name = "state")] public string State { get; init; } = string.Empty;
    [DataMember(Name = "position")] public int Position { get; init; }
    [DataMember(Name = "ageMs")] public long AgeMs { get; init; }
    [DataMember(Name = "targetDocument")] public string? TargetDocument { get; init; }
    [DataMember(Name = "finishedUtc")] public string? FinishedUtc { get; init; }
}

[DataContract]
public sealed record ScheduleDataResult
{
    [DataMember(Name = "columns")] public List<string> Columns { get; init; } = [];
    [DataMember(Name = "rows")] public List<List<string>> Rows { get; init; } = [];
    [DataMember(Name = "totalRows")] public int TotalRows { get; init; }
    [DataMember(Name = "truncated")] public bool Truncated { get; init; }

    public static List<string> JoinHeadings(IReadOnlyList<List<string>> rows, int columnCount)
    {
        return Enumerable.Range(0, columnCount)
            .Select(column => string.Join(" / ", rows.Select(row => row[column])
                .Where(text => !string.IsNullOrWhiteSpace(text))))
            .ToList();
    }

    /// <summary>First body row to read; one past <paramref name="lastRow"/> when the offset is beyond the last data row.</summary>
    public static int FirstRow(int dataStart, int offset, int lastRow) =>
        (long)offset > (long)lastRow - dataStart ? lastRow + 1 : dataStart + offset;

    public static bool IsTruncated(int offset, int rowCount, int totalRows) => (long)offset + rowCount < totalRows;
}

public static class ReadCommandResponseFactory
{
    public static CommandResponse<string> Ping(long elapsedMs, Dictionary<string, string>? policy = null)
    {
        var response = CommandResponse<string>.Ok("ping", "pong", elapsedMs);
        if (policy is { Count: > 0 }) response.Policy = policy;
        return response;
    }
}

[DataContract]
public sealed class DocumentInfoData
{
    [DataMember(Name = "fileName")]
    public string FileName { get; set; } = string.Empty;

    [DataMember(Name = "revitVersion")]
    public string RevitVersion { get; set; } = string.Empty;

    [DataMember(Name = "isWorkshared")]
    public bool IsWorkshared { get; set; }

    [DataMember(Name = "levels")]
    public List<DocumentLevelInfo> Levels { get; set; } = new();

    [DataMember(Name = "areaSchemes")]
    public List<DocumentAreaSchemeInfo> AreaSchemes { get; set; } = new();

    [DataMember(Name = "worksets")]
    public List<DocumentWorksetInfo> Worksets { get; set; } = new();

    [DataMember(Name = "viewCount")]
    public int ViewCount { get; set; }
}

[DataContract]
public sealed class DocumentLevelInfo
{
    [DataMember(Name = "name")]
    public string Name { get; set; } = string.Empty;

    [DataMember(Name = "elevationMm")]
    public double ElevationMm { get; set; }

    [DataMember(Name = "roomCount")]
    public int RoomCount { get; set; }
}

[DataContract]
public sealed class DocumentAreaSchemeInfo
{
    [DataMember(Name = "name")]
    public string Name { get; set; } = string.Empty;

    [DataMember(Name = "isGrossBuildingArea")]
    public bool IsGrossBuildingArea { get; set; }

    [DataMember(Name = "areaCount")]
    public int AreaCount { get; set; }
}

[DataContract]
public sealed class DocumentWorksetInfo
{
    [DataMember(Name = "name")]
    public string Name { get; set; } = string.Empty;

    [DataMember(Name = "kind")]
    public string Kind { get; set; } = string.Empty;

    [DataMember(Name = "isOpen")]
    public bool IsOpen { get; set; }
}

[DataContract]
public sealed class ViewListData
{
    [DataMember(Name = "elementPresenceMethod")]
    public string ElementPresenceMethod { get; set; } = "not-read";

    [DataMember(Name = "processed")]
    public int Processed { get; set; }

    [DataMember(Name = "total")]
    public int Total { get; set; }

    [DataMember(Name = "views")]
    public List<ViewListItem> Views { get; set; } = new();
}

[DataContract]
public sealed class ViewListItem
{
    [DataMember(Name = "id")]
    public long Id { get; set; }

    [DataMember(Name = "name")]
    public string Name { get; set; } = string.Empty;

    [DataMember(Name = "type")]
    public string Type { get; set; } = string.Empty;

    [DataMember(Name = "level", EmitDefaultValue = false)]
    public string? Level { get; set; }

    [DataMember(Name = "scale")]
    public int Scale { get; set; }

    [DataMember(Name = "template", EmitDefaultValue = false)]
    public string? Template { get; set; }
}

[DataContract]
public sealed class ViewExportData
{
    [DataMember(Name = "fileName")]
    public string FileName { get; set; } = string.Empty;

    [DataMember(Name = "width")]
    public int Width { get; set; }

    [DataMember(Name = "height")]
    public int Height { get; set; }

    [DataMember(Name = "sizeBytes")]
    public long SizeBytes { get; set; }

    [DataMember(Name = "viewName")]
    public string ViewName { get; set; } = string.Empty;

    [DataMember(Name = "viewType")]
    public string ViewType { get; set; } = string.Empty;
}

[DataContract]
public sealed class ViewSummaryData
{
    [DataMember(Name = "header")]
    public ViewHeader Header { get; set; } = new();

    [DataMember(Name = "categories")]
    public List<ViewCategorySummary> Categories { get; set; } = new();
}

[DataContract]
public sealed class ViewElementsData
{
    [DataMember(Name = "view")]
    public string View { get; set; } = string.Empty;

    [DataMember(Name = "categories")]
    public List<string> Categories { get; set; } = new();

    [DataMember(Name = "offset")]
    public int Offset { get; set; }

    [DataMember(Name = "limit")]
    public int Limit { get; set; }

    [DataMember(Name = "total")]
    public int Total { get; set; }

    [DataMember(Name = "hasMore")]
    public bool HasMore { get; set; }

    [DataMember(Name = "processed")]
    public int Processed { get; set; }

    [DataMember(Name = "elements")]
    public List<ViewElementDump> Elements { get; set; } = new();

    [DataMember(Name = "rejectedJobsWhileBusy")]
    public int RejectedJobsWhileBusy { get; set; }
}

[DataContract]
public sealed class ElementDetailsData : ElementGeometryData
{
    [DataMember(Name = "element")]
    public ViewElementDump Element { get; set; } = new();

    [DataMember(Name = "parameters")]
    public List<ElementParameterDetail> Parameters { get; set; } = new();

    [DataMember(Name = "typeElement", EmitDefaultValue = false)]
    public ElementTypeDetails? TypeElement { get; set; }

    [DataMember(Name = "warnings")]
    public List<ElementWarningInfo> Warnings { get; set; } = new();

    [DataMember(Name = "room", EmitDefaultValue = false)]
    public RoomDetails? Room { get; set; }
}

[DataContract]
public sealed class ElementWarningInfo
{
    [DataMember(Name = "text")]
    public string Text { get; set; } = string.Empty;

    [DataMember(Name = "severity")]
    public string Severity { get; set; } = string.Empty;
}

[DataContract]
public sealed class ElementTypeDetails
{
    public long Id { get; set; }

    [DataMember(Name = "id", EmitDefaultValue = false)]
    private long? HostId { get => LinkedElementId.HasValue ? null : Id; set => Id = value.GetValueOrDefault(); }

    [DataMember(Name = "linkedElementId", EmitDefaultValue = false)]
    public long? LinkedElementId { get; set; }

    [DataMember(Name = "family", EmitDefaultValue = false)]
    public string? Family { get; set; }

    [DataMember(Name = "name", EmitDefaultValue = false)]
    public string? Name { get; set; }

    [DataMember(Name = "parameters")]
    public List<ElementParameterDetail> Parameters { get; set; } = new();
}

[DataContract]
public sealed class ElementParameterDetail
{
    [DataMember(Name = "name")]
    public string Name { get; set; } = string.Empty;

    [DataMember(Name = "storageType")]
    public string StorageType { get; set; } = string.Empty;

    [DataMember(Name = "hasValue")]
    public bool HasValue { get; set; }

    [DataMember(Name = "value", EmitDefaultValue = false)]
    public string? Value { get; set; }

    [DataMember(Name = "internalValue", EmitDefaultValue = false)]
    public string? InternalValue { get; set; }

    [DataMember(Name = "metricValue", EmitDefaultValue = false)]
    public double? MetricValue { get; set; }

    [DataMember(Name = "metricUnit", EmitDefaultValue = false)]
    public string? MetricUnit { get; set; }
}

[DataContract]
public sealed class ViewWarningsData
{
    [DataMember(Name = "view")]
    public string View { get; set; } = string.Empty;

    [DataMember(Name = "scope")]
    public string Scope { get; set; } = "view-elements";

    [DataMember(Name = "matchingNote")]
    public string MatchingNote { get; set; } = string.Empty;

    [DataMember(Name = "warnings")]
    public List<ViewWarningInfo> Warnings { get; set; } = new();
}

[DataContract]
public sealed class ViewWarningInfo
{
    [DataMember(Name = "text")]
    public string Text { get; set; } = string.Empty;

    [DataMember(Name = "severity")]
    public string Severity { get; set; } = string.Empty;

    [DataMember(Name = "hasElementsOnView")]
    public bool HasElementsOnView { get; set; }

    [DataMember(Name = "elements")]
    public List<ViewWarningElementInfo> Elements { get; set; } = new();
}

[DataContract]
public sealed class ViewWarningElementInfo
{
    [DataMember(Name = "id")]
    public long Id { get; set; }

    [DataMember(Name = "presentOnView")]
    public bool PresentOnView { get; set; }
}

public static class PageSlice
{
    public static (IReadOnlyList<T> Items, bool HasMore) Create<T>(IReadOnlyList<T> items, int offset, int limit)
    {
        if (items is null)
        {
            throw new ArgumentNullException(nameof(items));
        }

        if (offset < 0 || limit <= 0)
        {
            throw new ArgumentOutOfRangeException(offset < 0 ? nameof(offset) : nameof(limit));
        }

        var page = items.Skip(offset).Take(limit).ToList();
        var hasMore = (long)offset + page.Count < items.Count;
        return (page, hasMore);
    }
}

[DataContract]
public class ElementGeometryData
{
    [DataMember(Name = "linkedElementId", EmitDefaultValue = false)]
    public long? LinkedElementId { get; set; }

    [DataMember(Name = "linkInstanceId", EmitDefaultValue = false)]
    public long? LinkInstanceId { get; set; }

    [DataMember(Name = "linkName", EmitDefaultValue = false)]
    public string? LinkName { get; set; }

    [DataMember(Name = "location", EmitDefaultValue = false)]
    public ElementLocationData? Location { get; set; }

    [DataMember(Name = "boundingBox", EmitDefaultValue = false)]
    public ElementBoundingBoxData? BoundingBox { get; set; }

    [DataMember(Name = "roomCenterMm", EmitDefaultValue = false)]
    public double[]? RoomCenterMm { get; set; }
}

[DataContract]
public sealed record ElementLocationData
{
    [DataMember(Name = "type")]
    public string Type { get; set; } = string.Empty;

    [DataMember(Name = "xMm", EmitDefaultValue = false)]
    public double? XMm { get; set; }

    [DataMember(Name = "yMm", EmitDefaultValue = false)]
    public double? YMm { get; set; }

    [DataMember(Name = "zMm", EmitDefaultValue = false)]
    public double? ZMm { get; set; }

    [DataMember(Name = "startMm", EmitDefaultValue = false)]
    public double[]? StartMm { get; set; }

    [DataMember(Name = "endMm", EmitDefaultValue = false)]
    public double[]? EndMm { get; set; }

    [DataMember(Name = "lengthMm", EmitDefaultValue = false)]
    public double? LengthMm { get; set; }
}

[DataContract]
public sealed record ElementBoundingBoxData
{
    [DataMember(Name = "minMm")]
    public double[] MinMm { get; set; } = [];

    [DataMember(Name = "maxMm")]
    public double[] MaxMm { get; set; } = [];

    [DataMember(Name = "centerMm")]
    public double[] CenterMm { get; set; } = [];
}

public enum ActionFailureDisposition
{
    DismissWarning,
    ResolveError,
    RollBack
}

public static class ActionFailurePolicy
{
    public static ActionFailureDisposition Classify(
        bool isWarning, bool isError, bool hasSafeResolution, bool resolutionAttempted)
    {
        if (isWarning) return ActionFailureDisposition.DismissWarning;
        if (isError && hasSafeResolution && !resolutionAttempted) return ActionFailureDisposition.ResolveError;
        return ActionFailureDisposition.RollBack;
    }
}

[DataContract]
public sealed class ElementCaptureData
{
    [DataMember(Name = "fileName")]
    public string FileName { get; set; } = string.Empty;

    [DataMember(Name = "width")]
    public int Width { get; set; }

    [DataMember(Name = "height")]
    public int Height { get; set; }

    [DataMember(Name = "sizeBytes")]
    public long SizeBytes { get; set; }

    [DataMember(Name = "elementCount")]
    public int ElementCount { get; set; }

    [DataMember(Name = "missingIds")]
    public List<long> MissingIds { get; set; } = [];

    [DataMember(Name = "mode")]
    public string Mode { get; set; } = "3d";

    [DataMember(Name = "components")]
    public List<CaptureComponent> Components { get; set; } = [];

    [DataMember(Name = "camera", EmitDefaultValue = false)]
    public CaptureCamera? Camera { get; set; }
}

[DataContract]
public sealed class CaptureComponent
{
    [DataMember(Name = "authoringToolId")]
    public string AuthoringToolId { get; set; } = string.Empty;

    [DataMember(Name = "originatingSystem")]
    public string OriginatingSystem { get; set; } = "Autodesk Revit";

    [DataMember(Name = "ifcGuid", EmitDefaultValue = false)]
    public string? IfcGuid { get; set; }
}

[DataContract]
public sealed class CaptureCamera
{
    [DataMember(Name = "position")]
    public double[] Position { get; set; } = [];

    [DataMember(Name = "direction")]
    public double[] Direction { get; set; } = [];

    [DataMember(Name = "up")]
    public double[] Up { get; set; } = [];

    [DataMember(Name = "scale")]
    public double Scale { get; set; }

    [DataMember(Name = "coordinateBase")]
    public string CoordinateBase { get; set; } = "internal";

    public CaptureCamera Transform(DatumTransform transform, string coordinateBase)
    {
        if (transform is null) throw new ArgumentNullException(nameof(transform));
        var position = transform.OfPoint(new DatumPoint(Position[0], Position[1], Position[2]));
        double[] Rotate(double[] vector) =>
        [
            vector[0] * transform.BasisX.X + vector[1] * transform.BasisY.X + vector[2] * transform.BasisZ.X,
            vector[0] * transform.BasisX.Y + vector[1] * transform.BasisY.Y + vector[2] * transform.BasisZ.Y,
            vector[0] * transform.BasisX.Z + vector[1] * transform.BasisY.Z + vector[2] * transform.BasisZ.Z
        ];
        return new CaptureCamera
        {
            Position = [position.X, position.Y, position.Z],
            Direction = Rotate(Direction),
            Up = Rotate(Up),
            Scale = Scale,
            CoordinateBase = coordinateBase
        };
    }
}

[DataContract]
public sealed class ViewHeader
{
    [DataMember(Name = "name")]
    public string? Name { get; set; }

    [DataMember(Name = "type")]
    public string? Type { get; set; }

    [DataMember(Name = "level", EmitDefaultValue = false)]
    public string? Level { get; set; }

    [DataMember(Name = "scale")]
    public int Scale { get; set; }

    [DataMember(Name = "template", EmitDefaultValue = false)]
    public string? Template { get; set; }

    [DataMember(Name = "discipline", EmitDefaultValue = false)]
    public string? Discipline { get; set; }

    [DataMember(Name = "filterCount")]
    public int FilterCount { get; set; }

    [DataMember(Name = "graphicOverrideCount")]
    public int GraphicOverrideCount { get; set; }

    [DataMember(Name = "elementCount")]
    public int ElementCount { get; set; }
}

[DataContract]
public sealed class ViewCategorySummary
{
    [DataMember(Name = "category")]
    public string Category { get; set; } = string.Empty;

    [DataMember(Name = "count")]
    public int Count { get; set; }

    [DataMember(Name = "differentTypes")]
    public int DifferentTypes { get; set; }
}

[DataContract]
public sealed class ViewElementDump
{
    public long Id { get; set; }

    [DataMember(Name = "id", Order = 1, EmitDefaultValue = false)]
    private long? HostId { get => LinkedElementId.HasValue ? null : Id; set => Id = value.GetValueOrDefault(); }

    [DataMember(Name = "linkedElementId", Order = 1, EmitDefaultValue = false)]
    public long? LinkedElementId { get; set; }

    [DataMember(Name = "category", Order = 2, EmitDefaultValue = false)]
    public string? Category { get; set; }

    [DataMember(Name = "family", Order = 3, EmitDefaultValue = false)]
    public string? Family { get; set; }

    [DataMember(Name = "type", Order = 4, EmitDefaultValue = false)]
    public string? Type { get; set; }

    [DataMember(Name = "name", Order = 5, EmitDefaultValue = false)]
    public string? Name { get; set; }

    [DataMember(Name = "level", Order = 6, EmitDefaultValue = false)]
    public string? Level { get; set; }

    [DataMember(Name = "workset", Order = 7, EmitDefaultValue = false)]
    public string? Workset { get; set; }

    [DataMember(Name = "phase", Order = 8, EmitDefaultValue = false)]
    public string? Phase { get; set; }

    [DataMember(Name = "lengthMm", Order = 9, EmitDefaultValue = false)]
    public double? LengthMm { get; set; }

    [DataMember(Name = "thicknessMm", Order = 10, EmitDefaultValue = false)]
    public double? ThicknessMm { get; set; }

    [DataMember(Name = "areaM2", Order = 11, EmitDefaultValue = false)]
    public double? AreaM2 { get; set; }

    [DataMember(Name = "volumeM3", Order = 12, EmitDefaultValue = false)]
    public double? VolumeM3 { get; set; }

    [DataMember(Name = "profileParameters", Order = 13)]
    public Dictionary<string, string> ProfileParameters { get; set; } = new();

    [DataMember(Name = "hasWarnings", Order = 14)]
    public bool HasWarnings { get; set; }
}

[DataContract]
public sealed record ApiLookupResult
{
    [DataMember(Name = "types")] public List<ApiTypeInfo> Types { get; init; } = [];
    [DataMember(Name = "members")] public List<ApiMemberInfo> Members { get; init; } = [];
    [DataMember(Name = "candidates")] public List<string> Candidates { get; init; } = [];
    [DataMember(Name = "truncated")] public bool Truncated { get; set; }
    [DataMember(Name = "assemblyVersions")] public List<ApiAssemblyVersion> AssemblyVersions { get; init; } = [];
    [DataMember(Name = "skipped")] public List<SkippedRead> Skipped { get; init; } = [];
    [DataMember(Name = "skippedCount")] public int SkippedCount { get; set; }
    [DataMember(Name = "total")] public int Total { get; set; }
    [DataMember(Name = "offset")] public int Offset { get; set; }
    [DataMember(Name = "limit")] public int Limit { get; set; }
    [DataMember(Name = "nextOffset", EmitDefaultValue = false)] public int? NextOffset { get; set; }
    [DataMember(Name = "nearMatches", EmitDefaultValue = false)] public List<ApiNearMatch>? NearMatches { get; set; }
}

/// <summary>Outcome of compiling a script without loading or running it.</summary>
[DataContract]
public sealed record CompileCodeResult
{
    [DataMember(Name = "compiled")] public bool Compiled { get; init; }
    [DataMember(Name = "entryValid")] public bool EntryValid { get; init; }
    [DataMember(Name = "revitYear")] public int RevitYear { get; init; }
    [DataMember(Name = "compilationHash")] public string CompilationHash { get; init; } = string.Empty;
    [DataMember(Name = "errors")] public List<Control.CodeDiagnostic> Errors { get; init; } = [];
    [DataMember(Name = "warnings", EmitDefaultValue = false)] public List<Control.CodeDiagnostic>? Warnings { get; init; }
    [DataMember(Name = "scriptWarnings", EmitDefaultValue = false)] public List<Control.ScriptWarning>? ScriptWarnings { get; init; }
    [DataMember(Name = "compatibility", EmitDefaultValue = false)] public CodeCompatibility? Compatibility { get; init; }
}

/// <summary>What is known about a script in each requested Revit year.</summary>
[DataContract]
public sealed record CodeCompatibility
{
    [DataMember(Name = "years")] public List<YearCompatibility> Years { get; init; } = [];
    [DataMember(Name = "checkedSymbols")] public int CheckedSymbols { get; init; }
    [DataMember(Name = "issues")] public List<ApiCompatibilityIssue> Issues { get; init; } = [];
    [DataMember(Name = "issuesTruncated", EmitDefaultValue = false)] public bool IssuesTruncated { get; init; }
}

/// <summary>Three independent levels. A supported level never implies the next one.</summary>
[DataContract]
public sealed record YearCompatibility
{
    [DataMember(Name = "year")] public int Year { get; init; }

    /// <summary>supported, obsolete, missing, or unknown when some names could not be matched to the index.</summary>
    [DataMember(Name = "metadata")] public string Metadata { get; init; } = string.Empty;

    /// <summary>passed or failed for the running Revit year, otherwise not_checked.</summary>
    [DataMember(Name = "compilation")] public string Compilation { get; init; } = string.Empty;
    [DataMember(Name = "runtime")] public string Runtime { get; init; } = string.Empty;
}

/// <summary>One Revit API symbol that is not plainly supported in every requested year.</summary>
[DataContract]
public sealed record ApiCompatibilityIssue
{
    [DataMember(Name = "symbol")] public string Symbol { get; init; } = string.Empty;
    [DataMember(Name = "line")] public int Line { get; init; }

    /// <summary>True when the running Revit could not resolve the name and it was matched by spelling only.</summary>
    [DataMember(Name = "unresolved", EmitDefaultValue = false)] public bool Unresolved { get; init; }

    /// <summary>True when the name is in no indexed year.</summary>
    [DataMember(Name = "unknown", EmitDefaultValue = false)] public bool Unknown { get; init; }

    /// <summary>Every indexed year that has the symbol. The other lists cover the requested years only.</summary>
    [DataMember(Name = "existsIn", EmitDefaultValue = false)] public List<int>? ExistsIn { get; init; }
    [DataMember(Name = "missingIn", EmitDefaultValue = false)] public List<int>? MissingIn { get; init; }
    [DataMember(Name = "obsoleteIn", EmitDefaultValue = false)] public List<int>? ObsoleteIn { get; init; }

    /// <summary>Years without this overload that have another one of the same name, so the call can still compile there.</summary>
    [DataMember(Name = "otherOverloadsIn", EmitDefaultValue = false)] public List<int>? OtherOverloadsIn { get; init; }
    [DataMember(Name = "signatureChanges", EmitDefaultValue = false)] public List<ApiSignatureChange>? SignatureChanges { get; init; }
    [DataMember(Name = "replacementHint", EmitDefaultValue = false)] public string? ReplacementHint { get; init; }
}

/// <summary>Return type and accessors of a member from one Revit year on.</summary>
[DataContract]
public sealed record ApiSignatureChange
{
    [DataMember(Name = "year")] public int Year { get; init; }
    [DataMember(Name = "signature")] public string Signature { get; init; } = string.Empty;
}

/// <summary>Compact suggestion returned when a lookup has no matches.</summary>
[DataContract]
public sealed record ApiNearMatch
{
    [DataMember(Name = "name")] public string Name { get; init; } = string.Empty;
    [DataMember(Name = "kind")] public string Kind { get; init; } = string.Empty;
    [DataMember(Name = "signature", EmitDefaultValue = false)] public string? Signature { get; init; }
}

[DataContract]
public sealed record ApiGotchaInfo
{
    [DataMember(Name = "ruleId")] public string RuleId { get; init; } = string.Empty;
    [DataMember(Name = "message")] public string Message { get; init; } = string.Empty;
    [DataMember(Name = "severity", EmitDefaultValue = false)] public string? Severity { get; init; }
    [DataMember(Name = "category", EmitDefaultValue = false)] public string? Category { get; init; }
    [DataMember(Name = "confidence", EmitDefaultValue = false)] public string? Confidence { get; init; }
    [DataMember(Name = "suggestedFix", EmitDefaultValue = false)] public string? SuggestedFix { get; init; }
}

/// <summary>One exception listed in the XML documentation of a member.</summary>
[DataContract]
public sealed record ApiExceptionInfo
{
    [DataMember(Name = "type")] public string Type { get; init; } = string.Empty;
    [DataMember(Name = "description", EmitDefaultValue = false)] public string? Description { get; init; }
}

/// <summary>Ways to obtain an instance of a type, as compact signatures.</summary>
[DataContract]
public sealed record ApiCreationInfo
{
    [DataMember(Name = "constructors", EmitDefaultValue = false)] public List<string>? Constructors { get; init; }
    [DataMember(Name = "staticFactories", EmitDefaultValue = false)] public List<string>? StaticFactories { get; init; }
    [DataMember(Name = "instanceFactories", EmitDefaultValue = false)] public List<string>? InstanceFactories { get; init; }
    [DataMember(Name = "retrievalMethods", EmitDefaultValue = false)] public List<string>? RetrievalMethods { get; init; }
}

/// <summary>A type linked to a lookup entry. Relation is base, derived, return or parameter.</summary>
[DataContract]
public sealed record ApiRelatedType
{
    [DataMember(Name = "name")] public string Name { get; init; } = string.Empty;
    [DataMember(Name = "relation")] public string Relation { get; init; } = string.Empty;
}

/// <summary>A script body for revit_execute_code or revit_compile_code and the transaction mode it needs.</summary>
[DataContract]
public sealed record ApiUsageExample
{
    [DataMember(Name = "transaction")] public string Transaction { get; init; } = string.Empty;
    [DataMember(Name = "code")] public string Code { get; init; } = string.Empty;
}

/// <summary>Metadata shared by types and members. Full lookups fill it; compact lookups leave every field out.</summary>
[DataContract]
public abstract record ApiEntryInfo
{
    [DataMember(Name = "assembly", EmitDefaultValue = false)] public ApiAssemblyVersion? Assembly { get; init; }

    /// <summary>Years that have the entry, from the version index. Null when the index does not know it.</summary>
    [DataMember(Name = "availability", EmitDefaultValue = false)] public ApiAvailabilityInfo? Availability { get; init; }
    [DataMember(Name = "remarks", EmitDefaultValue = false)] public string? Remarks { get; init; }
    [DataMember(Name = "remarksTruncated", EmitDefaultValue = false)] public bool RemarksTruncated { get; init; }
    [DataMember(Name = "exceptions", EmitDefaultValue = false)] public List<ApiExceptionInfo>? Exceptions { get; init; }
    [DataMember(Name = "relatedTypes", EmitDefaultValue = false)] public List<ApiRelatedType>? RelatedTypes { get; init; }
    [DataMember(Name = "transactionRequirements", EmitDefaultValue = false)] public List<string>? TransactionRequirements { get; init; }
    [DataMember(Name = "transactionNote", EmitDefaultValue = false)] public string? TransactionNote { get; init; }
    [DataMember(Name = "usageExamples", EmitDefaultValue = false)] public List<ApiUsageExample>? UsageExamples { get; init; }

    /// <summary>Names of the lists in this entry that were cut at their limit.</summary>
    [DataMember(Name = "truncatedLists", EmitDefaultValue = false)] public List<string>? TruncatedLists { get; init; }
}

/// <summary>Presence in Revit 2022-2027 by metadata only.</summary>
[DataContract]
public sealed record ApiAvailabilityInfo
{
    [DataMember(Name = "minYear")] public int MinYear { get; init; }
    [DataMember(Name = "maxYear")] public int MaxYear { get; init; }
    [DataMember(Name = "obsoleteSince", EmitDefaultValue = false)] public int? ObsoleteSince { get; init; }

    /// <summary>Years between the first and the last one that do not have the entry.</summary>
    [DataMember(Name = "missingYears", EmitDefaultValue = false)] public List<int>? MissingYears { get; init; }
    [DataMember(Name = "replacementHint", EmitDefaultValue = false)] public string? ReplacementHint { get; init; }
}

[DataContract]
public sealed record ApiTypeInfo : ApiEntryInfo
{
    [DataMember(Name = "fullName")] public string FullName { get; init; } = string.Empty;
    [DataMember(Name = "kind")] public string Kind { get; init; } = string.Empty;
    [DataMember(Name = "baseType")] public string? BaseType { get; init; }
    [DataMember(Name = "isObsolete")] public bool IsObsolete { get; init; }
    [DataMember(Name = "obsoleteMessage")] public string? ObsoleteMessage { get; init; }
    [DataMember(Name = "summary")] public string? Summary { get; init; }
    [DataMember(Name = "creation", EmitDefaultValue = false)] public ApiCreationInfo? Creation { get; init; }
}

[DataContract]
public sealed record ApiMemberInfo : ApiEntryInfo
{
    [DataMember(Name = "declaringType")] public string DeclaringType { get; init; } = string.Empty;
    [DataMember(Name = "name")] public string Name { get; init; } = string.Empty;
    [DataMember(Name = "memberKind")] public string MemberKind { get; init; } = string.Empty;
    [DataMember(Name = "signature")] public string Signature { get; init; } = string.Empty;
    [DataMember(Name = "parameters")] public List<ApiParameterInfo> Parameters { get; init; } = [];
    [DataMember(Name = "returnType")] public string? ReturnType { get; init; }
    [DataMember(Name = "isStatic")] public bool IsStatic { get; init; }
    [DataMember(Name = "isObsolete")] public bool IsObsolete { get; init; }
    [DataMember(Name = "obsoleteMessage")] public string? ObsoleteMessage { get; init; }
    [DataMember(Name = "summary")] public string? Summary { get; init; }
    [DataMember(Name = "gotchas", EmitDefaultValue = false)] public List<ApiGotchaInfo>? Gotchas { get; init; }
    [DataMember(Name = "similarMembers", EmitDefaultValue = false)] public List<string>? SimilarMembers { get; init; }
}

[DataContract]
public sealed record ApiParameterInfo
{
    [DataMember(Name = "name")] public string Name { get; init; } = string.Empty;
    [DataMember(Name = "type")] public string Type { get; init; } = string.Empty;
    [DataMember(Name = "isOptional")] public bool IsOptional { get; init; }
}

[DataContract]
public sealed record ApiAssemblyVersion
{
    [DataMember(Name = "name")] public string Name { get; init; } = string.Empty;
    [DataMember(Name = "version")] public string Version { get; init; } = string.Empty;
}

[DataContract]
public sealed record SheetListData
{
    [DataMember(Name = "sheets")] public List<SheetListItem> Sheets { get; init; } = [];
    [DataMember(Name = "unplacedViews")] public List<UnplacedViewItem> UnplacedViews { get; init; } = [];
    [DataMember(Name = "total")] public int Total { get; init; }
    [DataMember(Name = "offset")] public int Offset { get; init; }
    [DataMember(Name = "limit")] public int Limit { get; init; }
    [DataMember(Name = "hasMore")] public bool HasMore { get; init; }
    [DataMember(Name = "sheetCount", Order = 1)] public int SheetCount { get; init; }
    [DataMember(Name = "unplacedViewCount", Order = 2, EmitDefaultValue = false)] public int? UnplacedViewCount { get; init; }
}

[DataContract]
public sealed record SheetListItem
{
    [DataMember(Name = "id")] public long Id { get; init; }
    [DataMember(Name = "number")] public string Number { get; init; } = string.Empty;
    [DataMember(Name = "name")] public string Name { get; init; } = string.Empty;
    [DataMember(Name = "titleBlock")] public string? TitleBlock { get; init; }
    [DataMember(Name = "revisionCount")] public int RevisionCount { get; init; }
    [DataMember(Name = "viewportCount")] public int ViewportCount { get; init; }
    [DataMember(Name = "viewIds")] public List<long> ViewIds { get; init; } = [];
}

[DataContract]
public sealed record UnplacedViewItem
{
    [DataMember(Name = "id")] public long Id { get; init; }
    [DataMember(Name = "name")] public string Name { get; init; } = string.Empty;
    [DataMember(Name = "viewType")] public string ViewType { get; init; } = string.Empty;
}
