using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Export;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

public enum ControlJobKind
{
    Ping,
    DocumentInfo,
    Documents,
    UiState,
    ModelHealth,
    ModelSnapshot,
    ApiLookup,
    CompileCode,
    LinksStatus,
    SharedCoordinates,
    ParameterFillCheck,
    ListViews,
    ListSheets,
    ViewSummary,
    ViewInfo,
    ViewElements,
    ElementDetails,
    ViewWarnings,
    ScheduleData,
    ExportView,
    CaptureElements,
    QueryElements,
    AggregateElements,
    ListCatalog,
    ListWarnings,
    ListRelations,
    FamilyAudit,
    Action,
    NwcSettingsCheck,
    Invalid,
    CompareLinkDatums,
    Jobs,
    BatchSupervisorStart,
    BatchPrePass,
    BatchOpen,
    BatchSnapshot,
    BatchClose,
    Pack
}

public sealed class ControlJobParseResult
{
    private ControlJobParseResult(ControlJobKind kind, string command, string? error, Exception? cause = null)
    {
        Kind = kind;
        Command = command;
        Error = error;
        Cause = cause;
    }
    public ControlJobContract CoordinatorJob { get; internal set; } = new();
    public ControlJobKind Kind { get; }
    public string Command { get; }
    public string? CorrelationId { get; internal set; }
    public string? JobId { get; internal set; }
    public bool Retry { get; internal set; }
    public string ClientId { get; internal set; } = "unknown";
    public string ClientName { get; internal set; } = "unknown";
    public ApiLookupRequest? ApiLookup { get; internal set; }
    public string? Code { get; internal set; }
    public string CodeTransaction { get; internal set; } = "auto";
    public bool IncludeWarnings { get; internal set; } = true;
    public int[]? TargetYears { get; internal set; }
    public string? View { get; internal set; }
    public string? ViewType { get; internal set; }
    public string? NameContains { get; internal set; }
    public IReadOnlyList<string> Categories { get; internal set; } = Array.Empty<string>();
    public int Offset { get; internal set; }
    public int Limit { get; internal set; } = 100;
    public long? ElementId { get; internal set; }
    public string? Link { get; internal set; }
    public string? UniqueId { get; internal set; }
    public ElementFilterSpec Filters { get; internal set; } = new();
    public IReadOnlyList<string> Fields { get; internal set; } = Array.Empty<string>();
    public QuerySortSpec Sort { get; internal set; } = new();
    public IReadOnlyList<string> GroupBy { get; internal set; } = Array.Empty<string>();
    public string? NumericField { get; internal set; }
    public string? CatalogSection { get; internal set; }
    public string? WarningText { get; internal set; }
    public bool IncludeGeometry { get; internal set; }
    public bool IncludeElements { get; internal set; }
    public string? Relation { get; internal set; }
    public long? SourceId { get; internal set; }
    public string? SourceName { get; internal set; }
    public int PixelSize { get; internal set; } = 1600;
    public IReadOnlyList<long> ElementIds { get; internal set; } = [];
    public double PaddingMm { get; internal set; } = 1500;
    public string Mode { get; internal set; } = "3d";
    public string CameraCoordinateBase { get; internal set; } = "shared";
    public bool ZoomToFit { get; internal set; } = true;
    public string? TargetDocument { get; internal set; }
    public IReadOnlyList<ModelSnapshotParameterRule> ParameterRules { get; internal set; } = [];
    public int? TargetProcessId { get; internal set; }
    public bool IncludeLinked { get; internal set; }
    public bool IncludeUnplacedViews { get; internal set; } = true;
    public ActionJobContract? Action { get; internal set; }
    internal string? PackPayload { get; set; }
    public string? Error { get; }
    public Exception? Cause { get; }
    public static ControlJobParseResult Invalid(string command, string error, Exception? cause = null)
    {
        return new ControlJobParseResult(ControlJobKind.Invalid, command, error, cause);
    }

    internal static ControlJobParseResult Create(ControlJobKind kind, string command)
    {
        return new ControlJobParseResult(kind, command, null);
    }

    private static ControlJobParseResult ViewCommand(ControlJobKind kind, string command, string view)
    {
        var result = Create(kind, command);
        result.View = view;
        return result;
    }

    private static ControlJobParseResult Documents(bool includeLinked)
    {
        var result = Create(ControlJobKind.Documents, "documents");
        result.IncludeLinked = includeLinked;
        return result;
    }

    private static ControlJobParseResult ListViews(string? viewType, string? nameContains)
    {
        var result = Create(ControlJobKind.ListViews, "list-views");
        result.ViewType = Normalize(viewType);
        result.NameContains = Normalize(nameContains);
        return result;
    }

    private static ControlJobParseResult ViewElements(
        string view,
        IReadOnlyList<string> categories,
        int offset,
        int limit)
    {
        var result = ViewCommand(ControlJobKind.ViewElements, "view-elements", view);
        result.Categories = categories;
        result.Offset = offset;
        result.Limit = limit;
        return result;
    }


    private static ControlJobParseResult ExportView(string view, int pixelSize, bool zoomToFit)
    {
        var result = ViewCommand(ControlJobKind.ExportView, "export-view", view);
        result.PixelSize = pixelSize;
        result.ZoomToFit = zoomToFit;
        return result;
    }

    private static string? Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }
    public static ControlJobParseResult FromContract(ControlJobContract job, IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        var command = Normalize(job.Command);
        if (command is null)
        {
            return new ControlJobParseResult(ControlJobKind.Invalid, "invalid", "The command field is required.")
            {
                CorrelationId = job.CorrelationId,
                ClientId = string.IsNullOrWhiteSpace(job.ClientId) ? "unknown" : job.ClientId!,
                ClientName = string.IsNullOrWhiteSpace(job.ClientName) ? "unknown" : job.ClientName!
            };
        }

        var view = Normalize(job.View);
        var categories = NormalizeMany(job.Categories);
        var result = command switch
        {
            "ping" => Create(ControlJobKind.Ping, command),
            "batch-supervisor-start" => Create(ControlJobKind.BatchSupervisorStart, command),
            "batch-prepass" => Create(ControlJobKind.BatchPrePass, command),
            "batch-open" => Create(ControlJobKind.BatchOpen, command),
            "batch-snapshot" => ParseModelSnapshot(job, ControlJobKind.BatchSnapshot, command),
            "batch-close" => Create(ControlJobKind.BatchClose, command),
            "jobs" => Create(ControlJobKind.Jobs, command),
            "model-health" => Create(ControlJobKind.ModelHealth, command),
            "model-snapshot" => ParseModelSnapshot(job),
            "api-lookup" => ParseApiLookup(job),
            "compile-code" => ParseCompileCode(job),
            "links-status" => Create(ControlJobKind.LinksStatus, command),
            "shared-coordinates" => Create(ControlJobKind.SharedCoordinates, command),
            "parameter-fill-check" => ParseParameterFill(job),
            "document-info" => Create(ControlJobKind.DocumentInfo, command),
            "documents" => Documents(job.IncludeLinked ?? false),
            "ui-state" => Create(ControlJobKind.UiState, command),
            "list-views" => ListViews(job.ViewType, job.NameContains),
            "list-sheets" => ParseListSheets(job),
            "view-summary" => RequireView(ControlJobKind.ViewSummary, command, view),
            "view-info" => RequireView(ControlJobKind.ViewInfo, command, view),
            "view-elements" => ParseViewElements(command, view, categories, job.Offset, job.Limit),
            "element-details" => ParseElementDetails(command, job),
            "view-warnings" => RequireView(ControlJobKind.ViewWarnings, command, view),
            "capture-elements" => ParseCaptureElements(job),
            "export-view" => ParseExportView(command, view, job.PixelSize, job.ZoomToFit),
            "schedule-data" => view is null ? Invalid(command, "schedule is required.") : ParseScheduleData(job, view),
            "query-elements" => UniversalJobParser.ParseQuery(job),
            "aggregate-elements" => UniversalJobParser.ParseAggregate(job),
            "list-catalog" => UniversalJobParser.ParseCatalog(job),
            "list-warnings" => UniversalJobParser.ParseWarnings(job),
            "list-relations" => UniversalJobParser.ParseRelations(job),
            "family-audit" => ParseFamilyAudit(job),
            "nwc-settings-check" => ParseNwcSettingsCheck(job.SettingsXml, trustedNetworkRoots),
            "compare-link-datums" => ParseCompareLinkDatums(job),
            _ when ControlExecutionPolicy.IsPackCommand(command) => Create(ControlJobKind.Pack, command),
            _ when ActionJobParser.IsAction(command) => ActionJobParser.Parse(command, job, trustedNetworkRoots),
            _ => Invalid(command, $"Unknown command: {command}.")
        };
        result.CorrelationId = job.CorrelationId;
        result.JobId = job.JobId;
        result.Retry = job.Attempt == "retry";
        result.ClientId = string.IsNullOrWhiteSpace(job.ClientId) ? "unknown" : job.ClientId!;
        result.ClientName = string.IsNullOrWhiteSpace(job.ClientName) ? "unknown" : job.ClientName!;
        result.CoordinatorJob.CorrelationId = job.CorrelationId;
        if (command is "family-audit" or "nwc-settings-check" or "batch-supervisor-start" or "batch-prepass" or "batch-open" or "batch-snapshot" or "batch-close" or "model-snapshot") result.CoordinatorJob = job;
        result.TargetDocument = command == "family-audit" ? null : Normalize(job.TargetDocument);
        result.TargetProcessId = job.TargetProcessId;
        if (job.TargetProcessId is <= 0)
            return Invalid(command, "targetProcessId must be a strict positive integer.");
        return result;
    }

    private static ControlJobParseResult ParseApiLookup(ControlJobContract job)
    {
        const string command = "api-lookup";
        var query = Normalize(job.Query);
        if (query is null || job.Query!.Length > 200)
            return Invalid(command, "query must contain 1 to 200 characters.");
        var kind = job.DocumentKind ?? "search";
        if (kind is not ("type" or "member" or "search"))
            return Invalid(command, "kind must be type, member, or search.");
        var limit = job.Limit ?? 25;
        if (limit is < 1 or > 100)
            return Invalid(command, "limit must be between 1 and 100.");
        var offset = job.Offset ?? 0;
        if (offset < 0)
            return Invalid(command, "offset must be zero or greater.");
        if (job.Detail is not (null or "summary" or "full"))
            return Invalid(command, "detail must be summary or full.");
        var result = Create(ControlJobKind.ApiLookup, command);
        result.ApiLookup = new ApiLookupRequest(query, kind, limit, job.IncludeInherited ?? false, job.IncludeObsolete ?? true, offset, Detail: job.Detail);
        return result;
    }

    private static ControlJobParseResult ParseCompileCode(ControlJobContract job)
    {
        const string command = "compile-code";
        if (job.Code is not { Length: > 0 and <= 200000 })
            return Invalid(command, "code must contain 1 to 200000 characters.");
        var transaction = job.Transaction ?? "auto";
        if (transaction is not ("auto" or "group" or "read" or "none"))
            return Invalid(command, "transaction must be auto, group, read or none.");
        if (job.TargetYears is { } years && (years.Length == 0 || years.Distinct().Count() != years.Length || !years.All(ApiVersionIndex.Covers)))
            return Invalid(command, $"targetYears must contain distinct years from {ApiVersionIndex.FirstYear} to {ApiVersionIndex.LastYear}.");
        try
        {
            CodeSource.ValidateDisplayText(job.Code);
        }
        catch (InvalidDataException exception)
        {
            return Invalid(command, exception.Message);
        }
        var result = Create(ControlJobKind.CompileCode, command);
        result.Code = job.Code;
        result.CodeTransaction = transaction;
        result.IncludeWarnings = job.IncludeWarnings ?? true;
        result.TargetYears = job.TargetYears;
        return result;
    }

    private static ControlJobParseResult ParseFamilyAudit(ControlJobContract job)
    {
        var parsed = ActionJobParser.Parse("family-audit", job);
        if (parsed.Error is not null) return parsed;
        var result = ControlJobParseResult.Create(ControlJobKind.FamilyAudit, "family-audit");
        result.Action = parsed.Action;
        return result;
    }

    private static ControlJobParseResult ParseNwcSettingsCheck(string? path, IReadOnlyCollection<string>? trustedNetworkRoots)
    {
        const string command = "nwc-settings-check";
        try
        {
            NwcPathValidator.ValidateSettingsXml(path!, "settings_xml", trustedNetworkRoots);
            return Create(ControlJobKind.NwcSettingsCheck, command);
        }
        catch (ArgumentException exception)
        {
            return Invalid(command, exception.Message);
        }
    }

    private static ControlJobParseResult ParseCompareLinkDatums(ControlJobContract job)
    {
        const string command = "compare-link-datums";
        try
        {
            var result = Create(ControlJobKind.CompareLinkDatums, command);
            result.Action = new ActionJobContract { DatumOptions = ActionJobParser.ParseDatumOptions(job) };
            return result;
        }
        catch (ArgumentException exception)
        {
            return Invalid(command, exception.Message);
        }
    }

    private static ControlJobParseResult ParseParameterFill(ControlJobContract job)
    {
        const string command = "parameter-fill-check";
        var categories = NormalizeMany(job.Categories);
        var parameters = NormalizeMany(job.Parameters);
        if (categories.Count is < 1 or > 20 || job.Categories?.Count > 20)
            return Invalid(command, "The categories list requires 1–20 names.");
        if (parameters.Count is < 1 or > 30 || job.Parameters?.Count > 30)
            return Invalid(command, "The parameters list requires 1–30 names.");
        if (job.SampleLimit is < 1 or > 100)
            return Invalid(command, "The sampleLimit must be between 1 and 100.");
        var query = UniversalJobParser.ParseQuery(job);
        if (query.Kind == ControlJobKind.Invalid) return Invalid(command, query.Error!);
        var result = Create(ControlJobKind.ParameterFillCheck, command);
        result.CoordinatorJob = new ControlJobContract
        {
            Command = command,
            Categories = categories.ToList(),
            Parameters = parameters.ToList(),
            Level = query.Filters.Level,
            Workset = query.Filters.Workset,
            View = query.Filters.View,
            SampleLimit = job.SampleLimit ?? 20,
            IncludeTypes = job.IncludeTypes ?? true
        };
        return result;
    }

    private static ControlJobParseResult ParseModelSnapshot(ControlJobContract job,
        ControlJobKind kind = ControlJobKind.ModelSnapshot, string command = "model-snapshot")
    {
        var rules = new List<ModelSnapshotParameterRule>();
        foreach (var rule in job.ParameterRules ?? [])
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Category) || string.IsNullOrWhiteSpace(rule.Parameter))
                return Invalid(command, "Each parameterRules entry requires a non-blank category and parameter.");
            rules.Add(new ModelSnapshotParameterRule
            {
                Category = rule.Category.Trim(),
                Parameter = rule.Parameter.Trim()
            });
        }
        var result = Create(kind, command);
        result.ParameterRules = rules;
        return result;
    }

    private static ControlJobParseResult RequireView(ControlJobKind kind, string command, string? view)
    {
        return view is null
            ? Invalid(command, $"The {command} command requires the view field.")
            : ViewCommand(kind, command, view);
    }

    private static ControlJobParseResult ParseViewElements(
        string command,
        string? view,
        IReadOnlyList<string> categories,
        int? offset,
        int? limit)
    {
        if (view is null)
        {
            return Invalid(command, "The view-elements command requires the view field.");
        }

        var resolvedOffset = offset ?? 0;
        var resolvedLimit = limit ?? 100;
        if (resolvedOffset < 0)
        {
            return Invalid(command, "The offset must not be negative.");
        }

        return resolvedLimit <= 0
            ? Invalid(command, "The limit must be greater than zero.")
            : ViewElements(view, categories, resolvedOffset, Math.Min(resolvedLimit, ControlJobParser.MaximumQueryLimit));
    }

    private static ControlJobParseResult ParseElementDetails(string command, ControlJobContract job)
    {
        if ((job.Id.HasValue && job.Id <= 0) || job.Id.HasValue == !string.IsNullOrWhiteSpace(job.UniqueId))
            return Invalid(command, "element-details requires exactly one positive id or uniqueId.");
        try { RevitModelMcp.Core.Query.LinkSelector.Parse(job.Link); }
        catch (ArgumentException exception) { return Invalid(command, exception.Message); }
        var result = Create(ControlJobKind.ElementDetails, command);
        result.ElementId = job.Id;
        result.Link = job.Link;
        result.UniqueId = Normalize(job.UniqueId);
        return result;
    }

    private static ControlJobParseResult ParseExportView(
        string command,
        string? view,
        int? pixelSize,
        bool? zoomToFit)
    {
        if (view is null)
        {
            return Invalid(command, "The export-view command requires the view field.");
        }

        var resolvedPixelSize = pixelSize ?? 1600;
        return resolvedPixelSize is < ControlJobParser.MinPixelSize or > 4000
            ? Invalid(command, "The pixelSize must be between 32 and 4000 pixels; Revit rejects smaller images.")
            : ExportView(view, resolvedPixelSize, zoomToFit ?? true);
    }

    private static ControlJobParseResult ParseCaptureElements(ControlJobContract job)
    {
        const string command = "capture-elements";
        if (job.ElementIds is null || job.ElementIds.Count is < 1 or > 500 || job.ElementIds.Any(id => id <= 0))
            return Invalid(command, "elementIds requires 1 to 500 positive integer IDs.");
        if (job.PixelSize is < ControlJobParser.MinPixelSize or > 4000)
            return Invalid(command, "pixelSize must be between 32 and 4000 pixels; Revit rejects smaller images.");
        var padding = job.PaddingMm ?? 1500;
        if (double.IsNaN(padding) || double.IsInfinity(padding) || padding is < 0 or > 20000)
            return Invalid(command, "paddingMm must be between 0 and 20000.");
        var mode = job.Mode ?? "3d";
        if (mode is not ("3d" or "plan"))
            return Invalid(command, "mode must be 3d or plan.");
        var coordinateBase = job.CameraCoordinateBase ?? "shared";
        if (coordinateBase is not ("shared" or "internal"))
            return Invalid(command, "cameraCoordinateBase must be shared or internal.");
        var result = Create(ControlJobKind.CaptureElements, command);
        result.ElementIds = job.ElementIds.Distinct().ToList();
        result.PixelSize = job.PixelSize ?? 1600;
        result.PaddingMm = padding;
        result.Mode = mode;
        result.CameraCoordinateBase = coordinateBase;
        return result;
    }

    private static ControlJobParseResult ParseListSheets(ControlJobContract job)
    {
        const string command = "list-sheets";
        if (job.Offset is < 0 || job.Limit is < 1 or > 5000)
            return Invalid(command, "offset must be non-negative and limit must be 1 to 5000.");
        var result = Create(ControlJobKind.ListSheets, command);
        result.Offset = job.Offset ?? 0;
        result.Limit = job.Limit ?? 200;
        result.IncludeUnplacedViews = job.IncludeUnplacedViews ?? true;
        return result;
    }

    private static ControlJobParseResult ParseScheduleData(ControlJobContract job, string schedule)
    {
        if (job.Offset is < 0 || job.Limit is < 1 or > 5000)
            return Invalid("schedule-data", "offset must be non-negative and max_rows must be 1 to 5000.");
        var result = ViewCommand(ControlJobKind.ScheduleData, "schedule-data", schedule);
        result.Offset = job.Offset ?? 0;
        result.Limit = job.Limit ?? 500;
        return result;
    }

    private static IReadOnlyList<string> NormalizeMany(IEnumerable<string>? values)
    {
        return (values ?? Array.Empty<string>())
            .Select(Normalize)
            .Where(value => value is not null)
            .Select(value => value!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public static class ControlJobParser
{
    private static readonly DataContractJsonSerializer JobSerializer = new(typeof(ControlJobContract),
        new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
    private static readonly DataContractJsonSerializer EnvelopeSerializer = new(typeof(JobEnvelope));
    private static readonly Regex WorksetsProperty = new("\"worksets\"(?=\\s*:)", RegexOptions.Compiled);

    internal const int MaximumQueryLimit = 5000;
    internal const int MinPixelSize = 32;
    public static ControlJobParseResult Parse(string? content, IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return ControlJobParseResult.Invalid("invalid", "The job JSON is empty.");
        }

        var isNwcExport = Regex.IsMatch(content, "\"command\"\\s*:\\s*\"export-nwc\"");
        try
        {
            if (isNwcExport)
                content = Regex.Replace(content, "\"parameters\"(?=\\s*:)", "\"nwcParameters\"");
            if (Regex.IsMatch(content, "\"command\"\\s*:\\s*\"set-view-visibility\""))
                content = WorksetsProperty.Replace(content, "\"visibilityWorksets\"");
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
            var job = JobSerializer.ReadObject(stream) as ControlJobContract;
            if (job is null) return ControlJobParseResult.Invalid("invalid", "The job JSON is empty.");
            var result = ControlJobParseResult.FromContract(job, trustedNetworkRoots);
            if (result.Kind == ControlJobKind.Pack) result.PackPayload = content;
            return result;
        }
        catch (Exception exception)
        {
            var result = ControlJobParseResult.Invalid(
                "invalid",
                isNwcExport ? "Failed to parse the export-nwc job JSON." : $"Failed to parse the job JSON: {exception.Message}",
                isNwcExport ? null : exception);
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
                var envelope = EnvelopeSerializer.ReadObject(stream) as JobEnvelope;
                if (envelope is not null)
                {
                    result = ControlJobParseResult.Invalid(envelope.Command ?? "invalid", result.Error!, isNwcExport ? null : exception);
                    result.CorrelationId = envelope.CorrelationId;
                }
            }
            catch (SerializationException)
            {
                // Malformed JSON has no recoverable job envelope.
            }
            return result;
        }
    }

    [DataContract]
    private sealed class JobEnvelope
    {
        [DataMember(Name = "command")]
        public string? Command { get; set; }

        [DataMember(Name = "correlationId")]
        public string? CorrelationId { get; set; }
    }
}

[DataContract]
public sealed partial class ControlJobContract
{
    [DataMember(Name = "includeUnplacedViews")] public bool? IncludeUnplacedViews { get; set; }
    [DataMember(Name = "query")] public string? Query { get; set; }
    [DataMember(Name = "includeInherited")] public bool? IncludeInherited { get; set; }
    [DataMember(Name = "includeObsolete")] public bool? IncludeObsolete { get; set; }
    [DataMember(Name = "runId", EmitDefaultValue = false)]
    public string? RunId { get; set; }
    [DataMember(Name = "jobId", EmitDefaultValue = false)]
    public string? JobId { get; set; }
    [DataMember(Name = "attempt", EmitDefaultValue = false)]
    public string? Attempt { get; set; }
    [DataMember(Name = "clientId", EmitDefaultValue = false)]
    public string? ClientId { get; set; }
    [DataMember(Name = "clientName", EmitDefaultValue = false)]
    public string? ClientName { get; set; }
    [DataMember(Name = "correlationId", EmitDefaultValue = false)]
    public string? CorrelationId { get; set; }
    [DataMember(Name = "parameters", EmitDefaultValue = false)]
    public List<string>? Parameters { get; set; }
    [DataMember(Name = "parameterRules", EmitDefaultValue = false)]
    public List<ModelSnapshotParameterRule?>? ParameterRules { get; set; }
    [DataMember(Name = "savedInYear", EmitDefaultValue = false)]
    public int? SavedInYear { get; set; }
    [DataMember(Name = "upgradedInMemory", EmitDefaultValue = false)]
    public bool? UpgradedInMemory { get; set; }
    [DataMember(Name = "sampleLimit", EmitDefaultValue = false)]
    public int? SampleLimit { get; set; }
    [DataMember(Name = "includeTypes", EmitDefaultValue = false)]
    public bool? IncludeTypes { get; set; }
    [DataMember(Name = "command")]
    public string? Command { get; set; }
    [DataMember(Name = "views")]
    public List<string>? Views { get; set; }
    [DataMember(Name = "view")]
    public string? View { get; set; }
    [DataMember(Name = "format")] public string? Format { get; set; }
    [DataMember(Name = "sheets")] public List<string>? Sheets { get; set; }
    [DataMember(Name = "sheetSet")] public string? SheetSet { get; set; }
    [DataMember(Name = "allSheets")] public bool? AllSheets { get; set; }
    [DataMember(Name = "folder")] public string? Folder { get; set; }
    [DataMember(Name = "options")] public FileExportOptions? ExportOptions { get; set; }
    [DataMember(Name = "viewType")]
    public string? ViewType { get; set; }
    [DataMember(Name = "nameContains")]
    public string? NameContains { get; set; }
    [DataMember(Name = "categories")]
    public List<string>? Categories { get; set; }
    [DataMember(Name = "offset")]
    public int? Offset { get; set; }
    [DataMember(Name = "limit")]
    public int? Limit { get; set; }
    [DataMember(Name = "id")]
    public long? Id { get; set; }
    [DataMember(Name = "uniqueId")] public string? UniqueId { get; set; }
    [DataMember(Name = "family")]
    public string? Family { get; set; }
    [DataMember(Name = "type")]
    public string? Type { get; set; }
    [DataMember(Name = "level")]
    public string? Level { get; set; }
    [DataMember(Name = "workset")]
    public string? Workset { get; set; }
    [DataMember(Name = "phase")]
    public string? Phase { get; set; }
    [DataMember(Name = "areaScheme")]
    public string? AreaScheme { get; set; }
    [DataMember(Name = "parameterFilters")]
    public List<ParameterFilterContract>? ParameterFilters { get; set; }
    [DataMember(Name = "fields")]
    public List<string>? Fields { get; set; }
    [DataMember(Name = "sort")]
    public QuerySortContract? Sort { get; set; }
    [DataMember(Name = "groupBy")]
    public List<string>? GroupBy { get; set; }
    [DataMember(Name = "numericField")]
    public string? NumericField { get; set; }
    [DataMember(Name = "section")]
    public string? Section { get; set; }
    [DataMember(Name = "warningText")]
    public string? WarningText { get; set; }
    [DataMember(Name = "includeGeometry")]
    public bool? IncludeGeometry { get; set; }
    [DataMember(Name = "includeElements")]
    public bool? IncludeElements { get; set; }
    [DataMember(Name = "relation")]
    public string? Relation { get; set; }
    [DataMember(Name = "sourceId")]
    public long? SourceId { get; set; }
    [DataMember(Name = "sourceName")]
    public string? SourceName { get; set; }
    [DataMember(Name = "paddingMm")]
    public double? PaddingMm { get; set; }
    [DataMember(Name = "cameraCoordinateBase")]
    public string? CameraCoordinateBase { get; set; }

    [DataMember(Name = "pixelSize")]
    public int? PixelSize { get; set; }
    [DataMember(Name = "zoomToFit")]
    public bool? ZoomToFit { get; set; }
    [DataMember(Name = "targetDocument")]
    public string? TargetDocument { get; set; }
    [DataMember(Name = "targetProcessId")]
    public int? TargetProcessId { get; set; }
    [DataMember(Name = "includeLinked")]
    public bool? IncludeLinked { get; set; }
}

[DataContract]
public sealed class ParameterFilterContract
{
    [DataMember(Name = "parameter")]
    public string? Parameter { get; set; }
    [DataMember(Name = "operator")]
    public string? Operator { get; set; }
    [DataMember(Name = "value")]
    public string? Value { get; set; }
}

[DataContract]
public sealed class QuerySortContract
{
    [DataMember(Name = "field")]
    public string? Field { get; set; }
    [DataMember(Name = "direction")]
    public string? Direction { get; set; }
}
