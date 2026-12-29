using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Export;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Control;

public static class ActionJobParser
{
    public static void ValidateFamilyMode(ActionJobContract action, bool isFamilyDocument)
    {
        if (action is null) throw new ArgumentNullException(nameof(action));
        if (isFamilyDocument && action.Families is not null)
            throw new ArgumentException("families must be absent in family mode.");
        if (!isFamilyDocument && action.Families is null)
            throw new ArgumentException("families is required in project mode.");
    }

    public static string? TagElementLimitError(int count, int maxElements) => count > maxElements
        ? $"Matched {count} elements, exceeding max_elements={maxElements}. Narrow the selection or raise max_elements."
        : null;

    public static bool IsAction(string command) => command is
        "save-tool" or "run-tool" or "delete-tool" or "list-tools" or "get-tool" or "set-read-only" or "select" or "show" or "isolate" or "override-graphics" or "move" or "rotate" or "copy" or "mirror" or "change-type" or "update-parameters" or "place-family" or "load-family" or "place-families" or "create-wall" or "link-cad" or "walls-from-cad" or "create-mep-run" or "set-parameter" or "delete" or "batch" or "process-models" or "export-nwc" or "export" or "edit-families" or "align-link-datums" or "open-document" or "close-document" or "save-document" or "sync-document" or "activate-document" or "activate-view" or "close-views" or "new-document" or "set-view-visibility" or "remove-links" or "execute-code" or "undo-last" or "create-view" or "duplicate-view" or "apply-view-template" or "create-sheet" or "place-views-on-sheet" or "tag-elements" or "create-schedule";

    public static ControlJobParseResult Parse(string command, ControlJobContract job, IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        try
        {
            if (command == "set-read-only" && job.Enabled is null) throw new ArgumentException("enabled is required.");
            var action = new ActionJobContract
            {
                ToolParameters = job.ToolParameters,
                ToolTests = job.ToolTests,
                ToolBinding = job.ToolBinding,
                RedactPaths = job.RedactPaths,
                ToolArgs = job.ToolArgs ?? "{}",
                ToolDescription = job.ToolDescription,
                ToolMode = job.ToolMode ?? "action",
                ToolYears = job.ToolYears ?? [],
                Code = job.Code,
                Enabled = job.Enabled ?? false,
                DryRun = job.DryRun ?? false,
                ElementIds = (job.ElementIds ?? []).Distinct().ToList(),
                Select = job.Select ?? true,
                Reset = job.Reset ?? false,
                Color = job.Color ?? "#FF0000",
                ViewScope = job.ViewScope ?? "active",
                HalftoneOthers = job.HalftoneOthers ?? false,
                LineWeight = job.LineWeight,
                Fill = job.Fill ?? true,
                Transparency = job.Transparency ?? 0,
                DxMm = job.DxMm ?? 0,
                DyMm = job.DyMm ?? 0,
                DzMm = job.DzMm ?? 0,
                AngleDeg = job.AngleDeg ?? 0,
                CenterMm = job.CenterMm,
                Count = job.Count ?? 1,
                Axis = job.Axis,
                PointMm = job.PointMm,
                Copy = job.Copy ?? true,
                MaxElements = job.MaxElements ?? (command == "tag-elements" ? 500 : 5000),
                IncludeTypeParameters = job.IncludeTypeParameters ?? false,
                Family = job.Family,
                TypeName = job.TypeName,
                Paths = job.Paths,
                Load = job.Load,
                Placements = job.Placements,
                AtRooms = job.AtRooms,
                Level = job.Level,
                XMm = job.XMm ?? 0,
                YMm = job.YMm ?? 0,
                RotationDeg = job.RotationDeg ?? 0,
                StartMm = job.StartMm ?? [],
                EndMm = job.EndMm ?? [],
                WallType = job.WallType,
                HeightMm = job.HeightMm ?? 3000,
                CadId = job.CadId ?? 0,
                CadLink = job.CadLink ?? true,
                Origin = job.Origin ?? "internal",
                Units = job.Units ?? "auto",
                Layers = job.Layers,
                MinThicknessMm = job.MinThicknessMm ?? 80,
                MaxThicknessMm = job.MaxThicknessMm ?? 700,
                MinLengthMm = job.MinLengthMm ?? 300,
                MaxGapMm = job.MaxGapMm ?? 3000,
                Join = job.Join ?? true,
                ElementId = job.ActionElementId ?? 0,
                Parameter = job.Parameter,
                ParameterId = job.ParameterId,
                Value = job.Value,
                Nwc = new NwcExportJob
                {
                    Path = job.Path ?? string.Empty,
                    SettingsXml = job.SettingsXml,
                    Scope = job.Scope ?? "model",
                    View = job.View,
                    ExplicitOptions = NwcExportJob.GetExplicitOptions(job),
                    Coordinates = job.Coordinates ?? "shared",
                    Parameters = job.NwcParameters ?? "all",
                    ExportElementIds = job.ExportElementIds ?? true,
                    ConvertElementProperties = job.ConvertElementProperties ?? false,
                    ExportParts = job.ExportParts ?? false,
                    ExportRoomAsAttribute = job.ExportRoomAsAttribute ?? true,
                    ExportRoomGeometry = job.ExportRoomGeometry ?? true,
                    ConvertLights = job.ConvertLights ?? false,
                    ConvertLinkedCadFormats = job.ConvertLinkedCadFormats ?? true,
                    ExportLinks = job.ExportLinks ?? false,
                    ExportUrls = job.ExportUrls ?? true,
                    DivideFileIntoLevels = job.DivideFileIntoLevels ?? true,
                    FindMissingMaterials = job.FindMissingMaterials ?? true,
                    FacetingFactor = job.FacetingFactor ?? 1.0,
                    Overwrite = job.Overwrite ?? false
                },
                Export = new FileExportJob
                {
                    Format = job.Format ?? string.Empty,
                    Views = job.Views,
                    Sheets = job.Sheets,
                    SheetSet = job.SheetSet,
                    AllSheets = job.AllSheets ?? false,
                    Folder = job.Folder,
                    Options = job.ExportOptions ?? new FileExportOptions(),
                    Overwrite = job.Overwrite ?? false
                },
                Families = job.Families,
                Detail = job.Detail ?? "summary",
                Operations = job.Operations ?? [],
                OverwriteParameterValues = job.OverwriteParameterValues ?? false,
                StopOnError = job.StopOnError ?? true,
                Document = job.Document ?? job.TargetDocument,
                DocumentPath = job.Path,
                Mode = job.Mode ?? (command == "duplicate-view" ? "duplicate" : "detached"),
                Worksets = job.Worksets ?? "all",
                WorksetsOpenNames = job.WorksetsOpen,
                WorksetsCloseNames = job.WorksetsClose,
                Activate = job.Activate ?? false,
                ActivateDocument = job.ActivateDocument ?? false,
                View = job.View,
                Zoom = job.Zoom ?? "fit",
                ZoomElementIds = job.ZoomElementIds?.Distinct().ToList(),
                ViewType = string.IsNullOrWhiteSpace(job.ViewType) ? null : job.ViewType!.Trim(),
                Views = job.Views,
                KeepActive = job.KeepActive ?? true,
                Kind = job.DocumentKind ?? "project",
                Template = job.Template,
                NewDocumentName = job.Name,
                Audit = job.Audit ?? false,
                Save = job.Save ?? false,
                SaveAs = job.SaveAs,
                Overwrite = job.Overwrite ?? false,
                Compact = job.Compact ?? false,
                Comment = job.Comment,
                Relinquish = job.Relinquish ?? "all",
                RelinquishFlags = job.RelinquishFlags,
                SaveLocalBefore = job.SaveLocalBefore ?? true,
                SaveLocalAfter = job.SaveLocalAfter ?? true,
                ConfirmToken = job.ConfirmToken,
                Name = job.Name,
                ViewFamilyType = job.ViewFamilyType,
                Scale = job.Scale,
                DisplayStyle = job.DisplayStyle ?? (command == "create-view" && job.DocumentKind == "3d" ? "shaded" : null),
                DetailLevel = job.DetailLevel ?? (command == "create-view" && job.DocumentKind == "3d" ? "fine" : null),
                Box = job.Box,
                Sheet = job.Sheet,
                Number = job.Number,
                TitleBlock = job.TitleBlock,
                Categories = job.Categories,
                Category = job.Category,
                Leader = job.Leader ?? false,
                Orientation = job.Orientation ?? "horizontal",
                SkipTagged = job.SkipTagged ?? true,
                ScheduleFields = job.ScheduleFields,
                ScheduleFilters = job.ScheduleFilters,
                ScheduleSort = job.ScheduleSort,
                Itemized = job.Itemized ?? true,
                AreaSchemeId = job.AreaSchemeId,
                PointsMm = job.PointsMm,
                SystemType = job.SystemType,
                WidthMm = job.WidthMm,
                MepHeightMm = job.HeightMm,
                DiameterMm = job.DiameterMm,
                OffsetMm = job.OffsetMm,
                ConnectTo = job.ConnectTo
            };
            if (command == "save-tool" && action.Code is not null) CodeSource.ValidateDisplayText(action.Code);
            if (command == "process-models")
            {
                action.ProcessModels = job.ProcessModels ?? throw new ArgumentException("process is required.");
                action.ProcessModels.Validate(trustedNetworkRoots);
            }
            if (command is "execute-code" or "run-tool")
            {
                Require(command == "run-tool" || job.Code is { Length: > 0 and <= 200000 }, "code must contain 1 to 200000 characters.");
                action.Code = job.Code;
                if (action.Code is not null) CodeSource.ValidateDisplayText(action.Code);
                action.TransactionMode = job.Transaction ?? "auto";
                // A saved tool has no max_seconds argument, so a default limit there could not be raised.
                action.MaxSeconds = job.MaxSeconds ?? (command == "execute-code" ? CodeSource.DefaultMaxSeconds : null);
                action.Profile = job.Profile ?? false;
                Require(action.MaxSeconds is null or >= 1, "max_seconds must be positive.");
                Require(action.TransactionMode is "auto" or "group" or "none", "transaction must be auto, group or none.");
                Require(action.TransactionMode != "none", CodeExecutionPolicy.TransactionNoneRefusal);
            }
            if (command == "update-parameters")
            {
                Require(job.QueryFilters is not null, "filters is required.");
                var query = UniversalJobParser.ParseQuery(job.QueryFilters!);
                Require(query.Error is null, query.Error ?? "Invalid filters.");
                action.QueryFilters = query.Filters;
            }
            if (command == "open-document")
            {
                DocumentPathValidator.Validate(action.DocumentPath, "path", trustedNetworkRoots);
                Require(action.Mode is "detached" or "detached_discard_worksets" or "local_copy" or "read_only_local", "mode is invalid.");
                Require(action.Worksets is "all" or "none" or "open" or "close" &&
                    (action.Worksets == "open" ? ValidNames(action.WorksetsOpenNames) :
                        action.Worksets != "close" || ValidNames(action.WorksetsCloseNames)),
                    "worksets must be all, none, {open: [names]} or {close: [names]}.");
            }
            if (command == "activate-document") Require(!string.IsNullOrWhiteSpace(action.Document), "document is required.");
            if (command == "activate-view")
            {
                Require(!string.IsNullOrWhiteSpace(action.View), "view is required.");
                Require(action.Zoom is "fit" or "none" or "elements", "zoom must be fit, none or elements.");
                Require(action.Zoom == "elements"
                    ? action.ZoomElementIds is { Count: > 0 } && action.ZoomElementIds.All(id => id > 0)
                    : action.ZoomElementIds is null, "zoomElementIds requires zoom=elements and nonempty positive IDs.");
            }
            if (command == "close-views") Require(action.Views is null || ValidNames(action.Views), "views must contain names or ids.");
            if (command == "new-document")
            {
                Require(action.Kind is "project" or "family", "kind must be project or family.");
                if (action.NewDocumentName is not null)
                    Require(IsSafeFileName(action.NewDocumentName), "name must be a safe file name without an extension.");
                Require(action.Kind != "family" || action.Template is not null, "family requires a template.");
                if (action.Template is not null)
                {
                    NwcPathValidator.EnsureAbsoluteNoTraversal(action.Template, "template", trustedNetworkRoots);
                    Require(action.Template.EndsWith(action.Kind == "family" ? ".rft" : ".rte", StringComparison.OrdinalIgnoreCase), "template extension does not match kind.");
                }
                if (action.SaveAs is not null)
                {
                    DocumentPathValidator.Validate(action.SaveAs, "save_as", trustedNetworkRoots);
                    Require(action.SaveAs.EndsWith(action.Kind == "family" ? ".rfa" : ".rvt", StringComparison.OrdinalIgnoreCase),
                        "save_as extension does not match kind.");
                }
            }
            if (command is "close-document" or "save-document" or "sync-document")
                Require(!string.IsNullOrWhiteSpace(action.Document), "document is required.");
            if (command == "save-document" && action.SaveAs is not null)
            {
                DocumentPathValidator.Validate(action.SaveAs, "save_as", trustedNetworkRoots);
            }
            if (command == "sync-document")
            {
                Require(!string.IsNullOrWhiteSpace(action.Comment), "comment is required.");
                Require(action.Relinquish is "all" or "none" or "custom" &&
                    (action.Relinquish != "custom" || action.RelinquishFlags is not null &&
                        action.RelinquishFlags.Keys.All(key => key is "borrowed" or "user_worksets" or "family_worksets" or "view_worksets" or "standard_worksets")),
                    "relinquish is invalid.");
            }
            if (command == "set-view-visibility") action.Visibility = ParseVisibility(job);
            if (command == "remove-links") action.LinkRemoval = ParseLinkRemoval(job);
            if (command == "align-link-datums")
                action.DatumOptions = ParseDatumOptions(job);
            if (command == "batch")
            {
                Require(job.Steps is { Count: > 0 and <= 50 }, "batch requires 1 to 50 steps.");
                foreach (var step in job.Steps!)
                {
                    var stepCommand = step?.Command ?? string.Empty;
                    Require(stepCommand is "move" or "rotate" or "copy" or "mirror" or "change-type" or "update-parameters" or "place-family" or "load-family" or "create-wall" or "create-mep-run" or "set-parameter" or "delete" or "select" or "isolate" or "override-graphics" or "create-view" or "duplicate-view" or "apply-view-template" or "create-sheet",
                        "Unknown batch step.");
                    var parsed = Parse(stepCommand, step!, trustedNetworkRoots);
                    Require(parsed.Error is null, $"Step {action.Steps.Count}: {parsed.Error}");
                    action.Steps.Add(parsed);
                }
            }
            if (command is "edit-families" or "family-audit")
            {
                Require(job.Families is null || job.Families.Count is > 0 and <= 200,
                    "families must contain 1 to 200 names.");
                Require(job.Families is null || job.Families.All(name => !string.IsNullOrWhiteSpace(name)),
                    "Family names must not be blank.");
                Require(job.Families is null || !job.Families.Contains("*") || job.Families.Count == 1,
                    "The '*' family selector must be alone.");
            }
            if (command == "family-audit")
                Require(action.Detail is "summary" or "full", "detail must be summary or full.");
            if (command == "edit-families")
            {
                Require(action.Operations.Count > 0, "operations must not be empty.");
                foreach (var operation in action.Operations)
                {
                    if (operation is null) throw new ArgumentException("operations must not contain null.");
                    Require(operation.Op is "add_shared_parameters" or "remove_parameters" or "purge" or "set_shared",
                        $"Unknown family operation: {operation.Op}.");
                    if (operation.Op == "add_shared_parameters")
                    {
                        if (operation.SharedParameterFile is not null)
                            NwcPathValidator.EnsureAbsoluteNoTraversal(operation.SharedParameterFile, "shared_parameter_file", trustedNetworkRoots);
                        if (operation.Parameters is not { Count: > 0 })
                            throw new ArgumentException("add_shared_parameters requires parameters.");
                        Require(operation.Parameters.All(parameter => !string.IsNullOrWhiteSpace(parameter.Name) && !string.IsNullOrWhiteSpace(parameter.Group)),
                            "Shared parameter name and group are required.");
                        Require(operation.Parameters.All(parameter => parameter.Guid is null || Guid.TryParse(parameter.Guid, out _)),
                            "Shared parameter GUID is invalid.");
                    }
                    if (operation.Op == "remove_parameters")
                        Require(operation.Names is { Count: > 0 } && operation.Names.All(name => !string.IsNullOrWhiteSpace(name)),
                            "remove_parameters requires non-empty names.");
                    if (operation.Op == "set_shared")
                        Require(operation.Shared.HasValue, "set_shared requires shared.");
                }
            }
            if (command == "create-view")
            {
                Require(action.Kind is "floor_plan" or "ceiling_plan" or "structural_plan" or "section" or "3d" or "drafting", "kind is invalid.");
                Require(action.Kind is not ("floor_plan" or "ceiling_plan" or "structural_plan") || !string.IsNullOrWhiteSpace(action.Level), "level is required for plans.");
                Require(action.Kind != "section" || (action.Box is not null) != (job.ElementIds is { Count: > 0 }), "Supply exactly one of box or element_ids.");
                Require(action.Box is null || job.ElementIds is null, "Supply at most one of box or element_ids.");
                Require(action.DisplayStyle is null or "hidden_line" or "shaded" or "consistent_colors" or "realistic", "displayStyle is invalid.");
                Require(action.DetailLevel is null or "coarse" or "medium" or "fine", "detailLevel is invalid.");
                Require(action.Kind is "section" or "3d" || action.Box is null && job.ElementIds is null, "box and element_ids require section or 3d.");
                Require(action.Box is null || ValidBox(action.Box), "box requires finite min_mm and max_mm coordinates with positive extents.");
                Require(job.ElementIds is null || action.ElementIds.Count > 0 && action.ElementIds.All(id => id > 0), "element_ids must contain positive IDs.");
                Require(action.Scale is null || action.Scale > 0, "scale must be positive.");
                Require(ValidOptional(action.Name) && ValidOptional(action.ViewFamilyType) && ValidOptional(action.Template), "Optional names must not be blank.");
            }
            if (command == "duplicate-view")
            {
                Require(!string.IsNullOrWhiteSpace(action.View), "view is required.");
                Require(action.Mode is "duplicate" or "with_detailing" or "dependent", "mode is invalid.");
                Require(ValidOptional(action.Name), "name must not be blank.");
            }
            if (command == "apply-view-template")
            {
                Require(action.Views is { Count: > 0 } && action.Views.All(name => !string.IsNullOrWhiteSpace(name)), "views must contain names.");
                Require(!string.IsNullOrWhiteSpace(action.Template), "template is required.");
            }
            if (command == "create-sheet")
            {
                Require(!string.IsNullOrWhiteSpace(action.Number) && !string.IsNullOrWhiteSpace(action.Name), "number and name are required.");
                Require(ValidOptional(action.TitleBlock), "title_block must not be blank.");
            }
            if (command == "place-views-on-sheet")
            {
                Require(!string.IsNullOrWhiteSpace(action.Sheet), "sheet is required.");
                Require(action.Placements is { Count: > 0 } && action.Placements.All(item => item is not null && !string.IsNullOrWhiteSpace(item.View) &&
                    item.XMm.HasValue == item.YMm.HasValue && (!item.XMm.HasValue || Finite(item.XMm.Value, item.YMm!.Value))),
                    "views require names and paired finite coordinates.");
            }
            if (command == "tag-elements")
            {
                Require(!string.IsNullOrWhiteSpace(action.View), "view is required.");
                var byIds = job.ElementIds is { Count: > 0 };
                var byCategories = action.Categories is { Count: > 0 };
                Require(byIds != byCategories, "Supply exactly one of categories or element_ids.");
                Require(!byIds || action.ElementIds.All(id => id > 0), "element_ids must contain positive IDs.");
                Require(!byCategories || ValidNames(action.Categories), "categories must contain names.");
                Require(action.Orientation is "horizontal" or "vertical", "orientation must be horizontal or vertical.");
                Require(ValidOptional(action.TypeName), "tag_type must not be blank.");
                Require(action.MaxElements is >= 1 and <= 20000, "max_elements must be 1 to 20000.");
            }
            if (command == "create-schedule")
            {
                Require(!string.IsNullOrWhiteSpace(action.Category), "category is required.");
                Require(action.ScheduleFields is { Count: > 0 and <= 100 } && ValidNames(action.ScheduleFields), "fields must contain 1 to 100 names.");
                Require(ValidOptional(action.Name), "name must not be blank.");
                Require(action.AreaSchemeId is null or > 0, "area_scheme_id must be a positive ID.");
                var scheduleFilters = action.ScheduleFilters ?? [];
                Require(scheduleFilters.Count <= 20 && scheduleFilters.All(filter => filter is not null && !string.IsNullOrWhiteSpace(filter.Field) &&
                    ScheduleFilterOperators.IsKnown(filter.Operator) &&
                    ScheduleFilterOperators.RequiresValue(filter.Operator!) == (filter.Value is not null)),
                    "filters need a field, a known operator and a value (none for has_value and has_no_value).");
                var scheduleSort = action.ScheduleSort ?? [];
                Require(scheduleSort.Count <= 10 && scheduleSort.All(sort => sort is not null && !string.IsNullOrWhiteSpace(sort.Field)),
                    "sort needs at most 10 entries with a field.");
            }
            if (command is "select" or "show" or "isolate" or "override-graphics" or "move" or "rotate" or "copy" or "mirror" or "change-type" or "delete")
            {
                Require(job.ElementIds is not null, "elementIds is required.");
                Require(action.ElementIds.All(elementId => elementId > 0), "Element IDs must be positive.");
                Require(action.ElementIds.Count > 0 || command == "select" || command == "isolate" && action.Reset,
                    "elementIds must not be empty.");
            }
            if (command == "override-graphics")
            {
                Require(action.ViewScope is "active" or "all" or "list", "views must be active, all or a list.");
                Require(action.ViewScope != "list" || action.Views is { Count: > 0 } && ValidNames(action.Views), "views must contain names or IDs.");
                Require(System.Text.RegularExpressions.Regex.IsMatch(action.Color, "^#[0-9A-Fa-f]{6}$"), "color must be #RRGGBB.");
                Require(action.LineWeight is null or >= 1 and <= 16, "line_weight must be 1 to 16.");
                Require(action.Transparency is >= 0 and <= 100, "transparency must be 0 to 100.");
            }
            if (command == "move")
            {
                Require(job.DxMm.HasValue && job.DyMm.HasValue, "dxMm and dyMm are required.");
                Require(Finite(action.DxMm, action.DyMm, action.DzMm), "Move offsets must be finite millimetres.");
            }
            if (command == "rotate")
            {
                Require(job.AngleDeg.HasValue && Finite(action.AngleDeg), "angleDeg must be finite.");
                Require(action.CenterMm is null || action.CenterMm.Count == 2 && Finite(action.CenterMm.ToArray()), "centerMm must contain two finite coordinates.");
            }
            if (command == "copy")
            {
                Require(job.DxMm.HasValue && job.DyMm.HasValue && Finite(action.DxMm, action.DyMm, action.DzMm), "Copy offsets must be finite.");
                Require(action.Count is >= 1 and <= 100, "count must be 1 to 100.");
            }
            if (command == "mirror")
            {
                Require(action.Axis is "x" or "y", "axis must be x or y.");
                Require(action.PointMm is { Count: 2 } && Finite(action.PointMm.ToArray()), "pointMm must contain two finite coordinates.");
            }
            if (command == "change-type")
            {
                Require(!string.IsNullOrWhiteSpace(action.TypeName), "typeName is required.");
                Require(action.Family is null || !string.IsNullOrWhiteSpace(action.Family), "family must not be blank.");
            }
            if (command == "place-family")
            {
                Require(!string.IsNullOrWhiteSpace(action.Family), "family is required.");
                var familyParts = action.Family!.Split([':'], 2);
                action.Family = familyParts[0].Trim();
                Require(action.Family.Length > 0, "family is required.");
                if (familyParts.Length == 2)
                {
                    var embeddedType = familyParts[1].Trim();
                    Require(embeddedType.Length > 0, "The type in Family: Type must not be blank.");
                    Require(action.TypeName is null || string.Equals(action.TypeName.Trim(), embeddedType, StringComparison.OrdinalIgnoreCase),
                        "typeName conflicts with the type in Family: Type.");
                    action.TypeName = embeddedType;
                }
                else action.TypeName = action.TypeName?.Trim();
                Require(job.XMm.HasValue && job.YMm.HasValue, "xMm and yMm are required.");
                Require(Finite(action.XMm, action.YMm, action.RotationDeg), "Placement coordinates and rotation must be finite.");
                Require(action.TypeName is null || !string.IsNullOrWhiteSpace(action.TypeName), "typeName must not be blank.");
            }
            if (command == "load-family") ValidateFamilyPaths(action.Paths, "paths", trustedNetworkRoots);
            if (command == "place-families")
            {
                Require((action.Placements is null) != (action.AtRooms is null), "Exactly one of placements or atRooms is required.");
                if (action.Load is not null) ValidateFamilyPaths(action.Load, "load", trustedNetworkRoots);
                if (action.Placements is not null)
                {
                    Require(action.Placements.Count is > 0 and <= 2000, "placements must contain 1 to 2000 items.");
                    foreach (var placement in action.Placements)
                    {
                        if (placement is null) throw new ArgumentException("Placement must not be null.");
                        Require(!string.IsNullOrWhiteSpace(placement.Family) && !string.IsNullOrWhiteSpace(placement.TypeName) && !string.IsNullOrWhiteSpace(placement.Level), "Placement family, typeName and level are required.");
                        Require(placement.XMm.HasValue && placement.YMm.HasValue &&
                            Finite(placement.XMm.Value, placement.YMm.Value, placement.ZMm, placement.RotationDeg), "Placement coordinates and rotation must be finite.");
                        Require(placement.HostId is null or > 0, "hostId must be positive.");
                        ValidatePlacementParameters(placement.Parameters);
                    }
                }
                else
                {
                    var rooms = action.AtRooms!;
                    Require(!string.IsNullOrWhiteSpace(rooms.Family) && !string.IsNullOrWhiteSpace(rooms.TypeName), "atRooms family and typeName are required.");
                    Require(Finite(rooms.ZMm, rooms.RotationDeg), "Room offset and rotation must be finite.");
                    Require(rooms.Rooms is null || rooms.Rooms.Count > 0 && rooms.Rooms.All(name => !string.IsNullOrWhiteSpace(name)), "rooms must contain names or numbers.");
                    ValidatePlacementParameters(rooms.Parameters);
                }
            }
            if (command is "place-family" or "create-wall")
                Require(!string.IsNullOrWhiteSpace(action.Level), "level is required.");
            if (command == "create-wall")
            {
                Require(action.StartMm.Count == 2 && action.EndMm.Count == 2, "startMm and endMm must each contain two coordinates.");
                Require(Finite(action.StartMm.Concat(action.EndMm).ToArray()), "Wall coordinates must be finite millimetres.");
                Require(!action.StartMm.SequenceEqual(action.EndMm), "Wall endpoints must differ.");
                Require(Finite(action.HeightMm) && action.HeightMm > 0, "heightMm must be finite and positive.");
                Require(action.WallType is null || !string.IsNullOrWhiteSpace(action.WallType), "wallType must not be blank.");
            }
            if (command == "create-mep-run")
            {
                Require(action.Kind is "duct" or "pipe" or "cable_tray" or "conduit", "kind must be duct, pipe, cable_tray or conduit.");
                Require(!string.IsNullOrWhiteSpace(action.Level), "level is required.");
                Require(action.PointsMm is { Count: >= 2 and <= 200 } && action.PointsMm.All(point => point is { Count: 2 or 3 } && Finite(point.ToArray())),
                    "pointsMm must contain 2 to 200 finite XY or XYZ points.");
                Require(action.PointsMm!.Zip(action.PointsMm!.Skip(1), (start, end) =>
                    start.Count != end.Count || Math.Sqrt(Enumerable.Range(0, start.Count).Sum(index => Math.Pow(start[index] - end[index], 2))) > 2.54).All(valid => valid),
                    "Consecutive points must be more than 2.54 mm apart.");
                Require(ValidOptional(action.TypeName) && ValidOptional(action.SystemType), "Optional type names must not be blank.");
                Require(action.ConnectTo is null or > 0, "connectTo must be a positive element ID.");
                Require(action.OffsetMm is null || Finite(action.OffsetMm.Value), "offsetMm must be finite.");
                Require(new[] { action.WidthMm, action.MepHeightMm, action.DiameterMm }.All(value => value is null || Finite(value.Value) && value > 0),
                    "Sizes must be finite and positive.");
                Require(action.SystemType is null || action.Kind is "duct" or "pipe", "systemType requires duct or pipe.");
                Require(action.Kind is "duct" or "cable_tray" || action.WidthMm is null && action.MepHeightMm is null,
                    "widthMm and heightMm require duct or cable_tray.");
                Require(action.Kind is "duct" or "pipe" or "conduit" || action.DiameterMm is null,
                    "diameterMm is not supported for cable trays.");
                Require(action.Kind != "duct" || action.DiameterMm is null || action.WidthMm is null && action.MepHeightMm is null,
                    "Duct diameter cannot be combined with width or height.");
            }
            if (command == "link-cad")
            {
                NwcPathValidator.EnsureAbsoluteNoTraversal(action.DocumentPath!, "path", trustedNetworkRoots);
                Require(action.DocumentPath!.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase), "path must have the .dwg extension.");
                Require(action.Origin is "internal" or "shared" or "center", "origin is invalid.");
                Require(action.Units is "auto" or "mm" or "cm" or "m" or "in" or "ft", "units is invalid.");
                Require(ValidOptional(action.View) && ValidOptional(action.Level), "view and level must not be blank.");
                Require(action.Layers is null || ValidNames(action.Layers), "layers must contain names.");
            }
            if (command == "walls-from-cad")
            {
                Require(action.CadId > 0, "cadId must be positive.");
                Require(action.Layers is { Count: > 0 } && ValidNames(action.Layers), "layers must contain names.");
                Require(!string.IsNullOrWhiteSpace(action.Level), "level is required.");
                Require(ValidOptional(action.WallType), "wallType must not be blank.");
                Require(Finite(action.HeightMm, action.MinThicknessMm, action.MaxThicknessMm, action.MinLengthMm, action.MaxGapMm) &&
                    action.HeightMm > 0 && action.MinThicknessMm > 0 && action.MaxThicknessMm >= action.MinThicknessMm && action.MinLengthMm > 0 && action.MaxGapMm >= 0,
                    "height, thickness and length limits must be finite and positive; maxGapMm must be finite and non-negative.");
            }
            if (command is "set-parameter" or "update-parameters")
            {
                if (command == "set-parameter") Require(action.ElementId > 0, "elementId must be positive.");
                else Require(action.MaxElements is >= 1 and <= 20000, "maxElements must be 1 to 20000.");
                Require(!string.IsNullOrWhiteSpace(action.Parameter), "parameter is required.");
                Require(action.Value is not null, "value is required (an empty string is allowed).");
                if (action.ParameterId is not null) ParameterResolution.ValidateIdentifier(action.ParameterId);
                ParameterResolution.ValidateJsonValue(action.Parameter!, action.Value!);
            }
            if (command == "export-nwc")
            {
                var export = action.Nwc;
                NwcPathValidator.Validate(export.Path, trustedNetworkRoots);
                if (export.SettingsXml is not null)
                    NwcPathValidator.EnsureAbsoluteNoTraversal(export.SettingsXml, "settings_xml", trustedNetworkRoots);
                Require(export.Scope is "model" or "view" or "selection", "scope must be model, view or selection.");
                Require(export.Coordinates is "shared" or "internal", "coordinates must be shared or internal.");
                Require(export.Parameters is "all" or "elements" or "none", "parameters must be all, elements or none.");
                Require(Finite(export.FacetingFactor) && export.FacetingFactor is > 0 and <= 100,
                    "facetingFactor must be greater than 0 and at most 100.");
                Require(export.SettingsXml is not null || export.Scope != "view" || !string.IsNullOrWhiteSpace(export.View), "view is required for scope=view.");
                Require(export.SettingsXml is not null || export.Scope != "selection" || action.ElementIds.Count > 0, "elementIds must be non-empty for scope=selection.");
                Require(export.Scope != "selection" || action.ElementIds.All(id => id > 0), "Element IDs must be positive.");
            }
            if (command == "export") action.Export.Validate(trustedNetworkRoots);
            var result = ControlJobParseResult.Create(ControlJobKind.Action, command);
            result.Action = action;
            return result;
        }
        catch (ArgumentException exception)
        {
            return ControlJobParseResult.Invalid(command, exception.Message);
        }
    }

    private static bool ValidOptional(string? value) => value is null || !string.IsNullOrWhiteSpace(value);

    private static bool ValidBox(ViewBoxContract box) => box.MinMm is { Count: 3 } && box.MaxMm is { Count: 3 } &&
        Finite(box.MinMm.Concat(box.MaxMm).ToArray()) && Enumerable.Range(0, 3).All(index => box.MinMm[index] < box.MaxMm[index]);

    public static List<string> ClosestFamilyNames(string requested, IEnumerable<string> candidates) =>
        candidates.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(candidate => new
            {
                Name = candidate,
                Contains = candidate.IndexOf(requested, StringComparison.OrdinalIgnoreCase) >= 0,
                Similarity = 1.0 - (double)NameDistance(requested, candidate) / Math.Max(1, Math.Max(requested.Length, candidate.Length))
            })
            .Where(candidate => candidate.Contains || candidate.Similarity >= 0.5)
            .OrderByDescending(candidate => candidate.Contains)
            .ThenByDescending(candidate => candidate.Similarity)
            .ThenBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .Take(5).Select(candidate => candidate.Name).ToList();

    /// <param name="requested">The family name of the request.</param>
    /// <param name="closest">Similar loaded families; can be empty.</param>
    public static string FamilyNotLoadedMessage(string requested, IReadOnlyCollection<string> closest) => closest.Count == 0
        ? Loc.Source("Family '{0}' is not loaded.", requested)
        : Loc.Source("Family '{0}' is not loaded. Closest loaded families: {1}", requested, string.Join(", ", closest));

    private static int NameDistance(string requested, string candidate)
    {
        var previous = Enumerable.Range(0, candidate.Length + 1).ToArray();
        for (var requestedIndex = 1; requestedIndex <= requested.Length; requestedIndex++)
        {
            var current = new int[candidate.Length + 1];
            current[0] = requestedIndex;
            for (var candidateIndex = 1; candidateIndex <= candidate.Length; candidateIndex++)
            {
                var cost = char.ToUpperInvariant(requested[requestedIndex - 1]) == char.ToUpperInvariant(candidate[candidateIndex - 1]) ? 0 : 1;
                current[candidateIndex] = Math.Min(Math.Min(current[candidateIndex - 1] + 1, previous[candidateIndex] + 1), previous[candidateIndex - 1] + cost);
            }
            previous = current;
        }
        return previous[candidate.Length];
    }

    private static bool Finite(params double[] values) => values.All(value => !double.IsNaN(value) && !double.IsInfinity(value));

    private static void ValidateFamilyPaths(List<string>? paths, string label, IReadOnlyCollection<string>? trustedNetworkRoots)
    {
        Require(paths is { Count: > 0 and <= 100 }, $"{label} must contain 1 to 100 paths.");
        foreach (var path in paths!)
        {
            Require(path is not null && path.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase), $"{label} must contain .rfa paths.");
            DocumentPathValidator.Validate(path, label, trustedNetworkRoots);
        }
    }

    private static void ValidatePlacementParameters(Dictionary<string, object>? parameters)
    {
        if (parameters is null) return;
        foreach (var (name, value) in parameters)
        {
            Require(!string.IsNullOrWhiteSpace(name) && value is not null, "Parameter name and value are required.");
            ParameterResolution.ValidateJsonValue(name, value!);
        }
    }

    public static ViewVisibilityOptions ParseVisibility(ControlJobContract job)
    {
        Require(!string.IsNullOrWhiteSpace(job.View), "view is required.");
        Require(job.TemplateMode is null or "detach" or "edit_template" or "duplicate_view", "templateMode must be detach, edit_template or duplicate_view.");
        var classes = job.CategoryClasses ?? [];
        Require(classes.Keys.All(key => key is "model" or "annotation" or "analytical" or "import" or "point_clouds"), "Unknown category class.");
        var types = job.HideCategoriesByType ?? [];
        Require(types.All(type => type is "model" or "annotation" or "analytical" or "import" or "point_clouds"), "Unknown category type.");
        Require((job.HideCategories ?? []).All(name => !string.IsNullOrWhiteSpace(name)) &&
                (job.ShowCategories ?? []).All(name => !string.IsNullOrWhiteSpace(name)), "Category names must not be blank.");
        Require((job.Filters ?? []).All(filter => !string.IsNullOrWhiteSpace(filter.Name)), "Filter names must not be blank.");
        var hideMasks = job.VisibilityWorksets?.HideMask ?? [];
        var showMasks = job.VisibilityWorksets?.ShowMask ?? [];
        foreach (var mask in hideMasks.Concat(showMasks)) WorksetMask.Validate(mask);
        Require((job.HideCategories?.Count ?? 0) + (job.ShowCategories?.Count ?? 0) + classes.Count + types.Count +
                hideMasks.Count + showMasks.Count + (job.Filters?.Count ?? 0) > 0, "At least one visibility change is required.");
        return new ViewVisibilityOptions
        {
            View = job.View!.Trim(),
            HideCategories = job.HideCategories ?? [],
            ShowCategories = job.ShowCategories ?? [],
            CategoryClasses = classes,
            HideCategoriesByType = types,
            Worksets = job.VisibilityWorksets ?? new(),
            Filters = job.Filters ?? [],
            TemplateMode = job.TemplateMode
        };
    }

    public static LinkRemovalOptions ParseLinkRemoval(ControlJobContract job)
    {
        var links = job.Links ?? [];
        Require(links.Count > 0 && links.All(link => !string.IsNullOrWhiteSpace(link)), "links must contain names, IDs or '*'.");
        Require(!links.Contains("*") || links.Count == 1, "The '*' link selector must be alone.");
        var kinds = job.Kinds ?? ["revit", "cad", "point_cloud"];
        Require(kinds.Count > 0 && kinds.All(kind => kind is "revit" or "cad" or "point_cloud" or "image") &&
                kinds.Distinct().Count() == kinds.Count, "kinds must contain unique revit, cad, point_cloud or image values.");
        return new LinkRemovalOptions { Links = links, Kinds = kinds, IncludeImportedCad = job.IncludeImportedCad ?? false };
    }

    public static LinkDatumJobOptions ParseDatumOptions(ControlJobContract job)
    {
        Require(!string.IsNullOrWhiteSpace(job.Link), "link is required.");
        var kinds = job.Kinds ?? ["grids", "levels"];
        Require(kinds.Count > 0 && kinds.All(kind => kind is "grids" or "levels") &&
                kinds.Distinct().Count() == kinds.Count, "kinds must contain grids or levels without duplicates.");
        var tolerance = job.ToleranceMm ?? 0.5;
        var offset = job.LevelOffsetMm ?? 0;
        Require(Finite(tolerance, offset) && tolerance > 0, "toleranceMm must be finite and positive; levelOffsetMm must be finite.");
        Require(job.NameMap is null || job.NameMap.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value)),
            "nameMap names must not be blank.");
        return new LinkDatumJobOptions
        {
            Link = job.Link!.Trim(),
            Kinds = kinds,
            NameMap = job.NameMap ?? [],
            Prefix = job.Prefix ?? "",
            Suffix = job.Suffix ?? "",
            LevelOffsetMm = offset,
            ReuseMatching = job.ReuseMatching ?? true,
            ToleranceMm = tolerance,
            CreateMissing = job.CreateMissing ?? true,
            LevelType = job.LevelType,
            GridType = job.GridType,
            IncludePinned = job.IncludePinned ?? false,
            CreatePlanViews = job.CreatePlanViews ?? false,
            PlanViewType = job.PlanViewType
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new ArgumentException(message);
    }

    private static bool ValidNames(List<string>? names) => names is { Count: > 0 } &&
        names.All(name => !string.IsNullOrWhiteSpace(name) && !name.StartsWith("regex:", StringComparison.OrdinalIgnoreCase));

    private static bool IsSafeFileName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name == name.Trim() && !name.EndsWith('.') &&
        name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) < 0 &&
        !name.Any(char.IsControl) &&
        !Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase);
}

public static class DocumentPathValidator
{
    public static void Validate(string? path, string label = "path", IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        if (path!.StartsWith("RSN://", StringComparison.OrdinalIgnoreCase))
        {
            var parts = path.Substring(6).Split('/');
            if (parts.Length < 3 || parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or "..") || !parts[parts.Length - 1].EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Invalid RSN model path.");
            return;
        }
        if (path.IndexOf("://", StringComparison.Ordinal) >= 0 ||
            !path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".rte", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Cloud paths are unsupported; use a local or UNC .rvt/.rfa/.rte path, or RSN .rvt path.");
        NwcPathValidator.EnsureAbsoluteNoTraversal(path, label, trustedNetworkRoots);
    }

    public static bool SamePath(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        string.Equals(Canonical(first!), Canonical(second!), StringComparison.OrdinalIgnoreCase);

    public static void EnsureSafeOverwrite(bool isCentral, bool isWorkshared)
    {
        if (isCentral || isWorkshared)
            throw new InvalidOperationException("save_as cannot overwrite a central or workshared model.");
    }

    public static void EnsureSaveAsDiffersFromCentral(string saveAs, string? centralPath)
    {
        if (SamePath(saveAs, centralPath))
            throw new InvalidOperationException("save_as cannot overwrite a known central path.");
    }

    private static string Canonical(string path)
    {
        var normalized = path.Replace('/', '\\');
        if (normalized.Length >= 3 && char.IsLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\' ||
            normalized.StartsWith("\\\\", StringComparison.Ordinal))
            return Path.GetFullPath(normalized).TrimEnd('\\');
        return path.TrimEnd('\\', '/');
    }
}

public static class DocumentIdentityMatcher
{
    public static bool Contains<T>(IEnumerable<T> documents, T target, IEqualityComparer<T> comparer) where T : class =>
        documents.Any(document => comparer.Equals(document, target));

    public static bool AllPresent<T>(IEnumerable<T> before, IReadOnlyCollection<T> after, IEqualityComparer<T> comparer) where T : class =>
        before.All(document => Contains(after, document, comparer));
}

public sealed class DocumentIdentityComparer<T>(Func<T, T, bool> equals, Func<T, bool>? isValid = null) : IEqualityComparer<T> where T : class
{
    public bool Equals(T? first, T? second)
    {
        if (ReferenceEquals(first, second)) return true;
        if (first is null || second is null) return false;
        if (isValid is not null && (!isValid(first) || !isValid(second))) return false;
        return equals(first, second);
    }

    public int GetHashCode(T value) => 0;
}

public sealed class DocumentConfirmationTokens(Func<DateTimeOffset>? clock = null)
{
    private const int MaxTokens = 100;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, (string Command, string Document, string Arguments, string State, DateTimeOffset Expires)> _tokens = [];
    private readonly List<string> _issuedOrder = [];

    public string Issue(string command, string document, string arguments, string state)
    {
        var bytes = new byte[32];
        using (var generator = RandomNumberGenerator.Create()) generator.GetBytes(bytes);
        var token = BitConverter.ToString(bytes).Replace("-", string.Empty);
        lock (_syncRoot)
        {
            var now = _clock();
            for (var index = _issuedOrder.Count - 1; index >= 0; index--)
            {
                var issuedToken = _issuedOrder[index];
                if (_tokens[issuedToken].Expires > now) continue;
                _tokens.Remove(issuedToken);
                _issuedOrder.RemoveAt(index);
            }
            if (_issuedOrder.Count == MaxTokens)
            {
                _tokens.Remove(_issuedOrder[0]);
                _issuedOrder.RemoveAt(0);
            }
            _tokens[token] = (command, document, arguments, state, now.AddMinutes(5));
            _issuedOrder.Add(token);
        }
        return token;
    }

    public DocumentConfirmationResult Consume(string token, string command, string document, string arguments, string state)
    {
        lock (_syncRoot)
        {
            if (!_tokens.TryGetValue(token, out var stored)) return DocumentConfirmationResult.Invalid;
            _tokens.Remove(token);
            _issuedOrder.Remove(token);
            if (stored.Expires <= _clock() || stored.Command != command)
                return DocumentConfirmationResult.Invalid;
            if (stored.Document != document || stored.Arguments != arguments)
                return DocumentConfirmationResult.ArgumentsMismatch;
            return stored.State != state
                ? DocumentConfirmationResult.DocumentChanged
                : DocumentConfirmationResult.Valid;
        }
    }
}

public enum DocumentConfirmationResult { Invalid, Valid, DocumentChanged, ArgumentsMismatch }

/// <summary>
/// Builds the confirmation identity and argument fingerprint for a document action from stable,
/// content-based facts only (never a transient object identity, and never confirm_token or transport
/// metadata such as jobId/clientId/correlationId/timeouts). Paths are normalised so the issuing call
/// and the confirming call bind to the same values even when Revit hands back a different managed
/// wrapper for the same open document.
/// </summary>
public static class DocumentConfirmationBinding
{
    public static string State(Guid versionGuid, int numberOfSaves, Guid sessionId, long changeCount) =>
        $"{versionGuid:N}:{numberOfSaves}:{sessionId:N}:{changeCount}";

    public static string Identity(string? pathName, string title) =>
        string.IsNullOrWhiteSpace(pathName)
            ? "title:" + title.Trim().ToUpperInvariant()
            : "path:" + NormalizePath(pathName);

    public static string Arguments(ActionJobContract action, string? pathName, bool isModified)
    {
        var relinquishFlags = action.RelinquishFlags;
        return string.Join("|", action.Document, action.Save, action.SaveAs, action.Overwrite,
            action.Compact, action.Comment, action.Relinquish,
            relinquishFlags is null
                ? string.Empty
                : string.Join(",", relinquishFlags.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}")),
            action.SaveLocalBefore, action.SaveLocalAfter,
            NormalizePath(pathName), isModified);
    }

    public static string LinkRemovalArguments(IEnumerable<(string Kind, long Id, string Name)> links) =>
        "links:" + string.Join("\n", links.OrderBy(link => link.Kind, StringComparer.Ordinal)
            .ThenBy(link => link.Id).ThenBy(link => link.Name, StringComparer.Ordinal)
            .Select(link => $"{link.Kind}:{link.Id}:{link.Name}"));

    public static string DeleteArguments(IEnumerable<long> requestedIds, int deletedCount) =>
        "delete:" + deletedCount + ":" + string.Join(",", requestedIds.Distinct().OrderBy(id => id));

    public static string CodeHash(string code)
    {
        using var sha256 = SHA256.Create();
        return BitConverter.ToString(sha256.ComputeHash(Encoding.UTF8.GetBytes(code)))
            .Replace("-", string.Empty).ToLowerInvariant();
    }

    public static string CodeArguments(string code, string transactionMode) =>
        $"code:{CodeHash(code)}:{code.Length}:{transactionMode}";

    public static string ExportArguments(string command, IEnumerable<string> existingTargets) =>
        command + ":" + string.Join("\n", existingTargets.Select(NormalizePath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase));

    public static string ExportArguments(string command, IEnumerable<string> plannedTargets, string format, bool overwrite, bool dryRun) =>
        $"{command}:{format}:overwrite={overwrite}:dry_run={dryRun}:" +
        CodeHash(ExportArguments(command, plannedTargets));

    public static string FileState(IEnumerable<string> paths) =>
        string.Join("\n", paths.OrderBy(NormalizePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal).Select(path =>
            System.IO.File.Exists(path)
                ? $"{new System.IO.FileInfo(path).Length}:{System.IO.File.GetLastWriteTimeUtc(path).Ticks}"
                : "missing"));

    private static string NormalizePath(string? path) =>
        path is { Length: > 0 } ? path.Trim().TrimEnd('\\', '/').ToUpperInvariant() : string.Empty;
}


public static class CodeExecutionPolicy
{
    public const string TransactionNoneRefusal = "transaction=\"none\" is refused: scripts that own their transactions can change the model without a single undo entry. Use transaction=\"auto\" or transaction=\"group\". A workstation policy that can allow it is planned.";
}

public static class DeletionPolicy
{
    public const int ConfirmationThreshold = 500;

    public static bool RequiresConfirmation(int deletedCount) => deletedCount > ConfirmationThreshold;

    /// <summary>A supplied token is always checked. The threshold only decides whether a call without one is challenged.</summary>
    public static bool ChecksConfirmation(int deletedCount, string? token, bool dryRun) =>
        !dryRun && (token is not null || RequiresConfirmation(deletedCount));

    public static string BatchRefusal(int count) =>
        $"Deleting {count} elements (dependents included) exceeds {ConfirmationThreshold} and needs confirmation. Use revit_delete on its own.";
}

public sealed class ActionJobContract
{
    public string? ToolParameters { get; set; }
    public string? ToolTests { get; set; }
    public string? ToolBinding { get; set; }
    public bool RedactPaths { get; set; }
    public string ToolArgs { get; set; } = "{}";
    public string? ToolDescription { get; set; }
    public string ToolMode { get; set; } = "action";
    public int[] ToolYears { get; set; } = [];
    public string? ToolName { get; set; }
    public string? ToolRevision { get; set; }
    internal string? ToolConfirmationText { get; set; }
    public string? ToolApprovalBinding { get; set; }
    public IReadOnlyDictionary<string, object> Args { get; set; } = new Dictionary<string, object>();
    public ProcessModelsJob? ProcessModels { get; set; }
    public string? Code { get; set; }
    public string TransactionMode { get; set; } = "auto";
    public int? MaxSeconds { get; set; }
    public bool Profile { get; set; }
    public string? Document { get; set; }
    public string? DocumentPath { get; set; }
    public string Mode { get; set; } = "detached";
    public string Worksets { get; set; } = "all";
    public List<string>? WorksetsOpenNames { get; set; }
    public List<string>? WorksetsCloseNames { get; set; }
    public string Zoom { get; set; } = "fit";
    public List<long>? ZoomElementIds { get; set; }
    public bool ActivateDocument { get; set; }
    public string? View { get; set; }
    public string? ViewType { get; set; }
    public List<string>? Views { get; set; }
    public bool KeepActive { get; set; } = true;
    public string Kind { get; set; } = "project";
    public string? Template { get; set; }
    public string? NewDocumentName { get; set; }
    public bool Activate { get; set; }
    public bool Audit { get; set; }
    public bool Save { get; set; }
    public string? SaveAs { get; set; }
    public bool Overwrite { get; set; }
    public bool Compact { get; set; }
    public string? Comment { get; set; }
    public string Relinquish { get; set; } = "all";
    public Dictionary<string, bool>? RelinquishFlags { get; set; }
    public bool SaveLocalBefore { get; set; } = true;
    public bool SaveLocalAfter { get; set; } = true;
    public bool Enabled { get; set; }
    public string? ConfirmToken { get; set; }
    public ViewVisibilityOptions? Visibility { get; set; }
    public LinkRemovalOptions? LinkRemoval { get; set; }
    public bool ConfirmOverwrites { get; set; }
    public NwcExportJob Nwc { get; set; } = new();
    public FileExportJob Export { get; set; } = new();
    public LinkDatumJobOptions? DatumOptions { get; set; }
    public bool DryRun { get; set; }
    public List<ControlJobParseResult> Steps { get; set; } = [];
    public List<long> ElementIds { get; set; } = [];
    public bool Select { get; set; }
    public bool Reset { get; set; }
    public string Color { get; set; } = "#FF0000";
    public string ViewScope { get; set; } = "active";
    public bool HalftoneOthers { get; set; }
    public int? LineWeight { get; set; }
    public bool Fill { get; set; } = true;
    public int Transparency { get; set; }
    public double DxMm { get; set; }
    public double DyMm { get; set; }
    public double DzMm { get; set; }
    public double AngleDeg { get; set; }
    public List<double>? CenterMm { get; set; }
    public int Count { get; set; }
    public string? Axis { get; set; }
    public List<double>? PointMm { get; set; }
    public bool Copy { get; set; }
    public int MaxElements { get; set; }
    public bool IncludeTypeParameters { get; set; }
    public ElementFilterSpec? QueryFilters { get; set; }
    public string? Family { get; set; }
    public string? TypeName { get; set; }
    public List<string>? Paths { get; set; }
    public List<string>? Load { get; set; }
    public List<FamilyPlacementContract>? Placements { get; set; }
    public RoomPlacementContract? AtRooms { get; set; }
    public double XMm { get; set; }
    public double YMm { get; set; }
    public string? Level { get; set; }
    public double RotationDeg { get; set; }
    public List<double> StartMm { get; set; } = [];
    public List<double> EndMm { get; set; } = [];
    public string? WallType { get; set; }
    public double HeightMm { get; set; }
    public long CadId { get; set; }
    public bool CadLink { get; set; }
    public string Origin { get; set; } = "internal";
    public string Units { get; set; } = "auto";
    public List<string>? Layers { get; set; }
    public double MinThicknessMm { get; set; }
    public double MaxThicknessMm { get; set; }
    public double MinLengthMm { get; set; }
    public double MaxGapMm { get; set; }
    public bool Join { get; set; }
    public long ElementId { get; set; }
    public string? Parameter { get; set; }
    public string? ParameterId { get; set; }
    public object? Value { get; set; }
    public string Detail { get; set; } = "summary";
    public List<string>? Families { get; set; }
    public List<FamilyEditOperationContract> Operations { get; set; } = [];
    public bool OverwriteParameterValues { get; set; }
    public bool StopOnError { get; set; }
    public string? Name { get; set; }
    public string? ViewFamilyType { get; set; }
    public int? Scale { get; set; }
    public string? DisplayStyle { get; set; }
    public string? DetailLevel { get; set; }
    public ViewBoxContract? Box { get; set; }
    public string? Sheet { get; set; }
    public string? Number { get; set; }
    public string? TitleBlock { get; set; }
    public List<string>? Categories { get; set; }
    public string? Category { get; set; }
    public bool Leader { get; set; }
    public string Orientation { get; set; } = "horizontal";
    public bool SkipTagged { get; set; } = true;
    public List<string>? ScheduleFields { get; set; }
    public List<ScheduleFilterContract>? ScheduleFilters { get; set; }
    public List<ScheduleSortContract>? ScheduleSort { get; set; }
    public bool Itemized { get; set; } = true;
    public long? AreaSchemeId { get; set; }
    public List<List<double>>? PointsMm { get; set; }
    public string? SystemType { get; set; }
    public double? WidthMm { get; set; }
    public double? MepHeightMm { get; set; }
    public double? DiameterMm { get; set; }
    public double? OffsetMm { get; set; }
    public long? ConnectTo { get; set; }
}

[DataContract]
public sealed class ViewBoxContract
{
    [DataMember(Name = "minMm")] public List<double> MinMm { get; set; } = [];
    [DataMember(Name = "maxMm")] public List<double> MaxMm { get; set; } = [];
}

public static class ViewZoomBounds
{
    public static (double[] Min, double[] Max) Combine(IEnumerable<double[]> corners)
    {
        var points = corners.ToList();
        if (points.Count == 0) throw new ArgumentException("No bounding box is available for zoom.", nameof(corners));
        var minimum = Enumerable.Range(0, 3).Select(axis => points.Min(point => point[axis])).ToArray();
        var maximum = Enumerable.Range(0, 3).Select(axis => points.Max(point => point[axis])).ToArray();
        for (var axis = 0; axis < 2; axis++)
        {
            var padding = Math.Max((maximum[axis] - minimum[axis]) * 0.15, 0.01);
            minimum[axis] -= padding;
            maximum[axis] += padding;
        }
        minimum[2] = maximum[2] = (minimum[2] + maximum[2]) / 2;
        return (minimum, maximum);
    }
}

public static class SectionBoxBounds
{
    public static (double[] Min, double[] Max) FromExtents(double width, double depth, double height) =>
        ([-width / 2, -height / 2, -depth / 2], [width / 2, height / 2, 0]);
}

[DataContract]
public class SheetViewPlacement
{
    [DataMember(Name = "view")] public string View { get; set; } = "";
    [DataMember(Name = "xMm")] public double? XMm { get; set; }
    [DataMember(Name = "yMm")] public double? YMm { get; set; }
}

[DataContract]
public sealed class ProcessModelsJob
{
    public static (List<string> Writable, List<string> Refused) SelectWritableInPlacePaths(
        IEnumerable<string> paths, Func<string, bool> isReadOnly)
    {
        var writable = new List<string>();
        var refused = new List<string>();
        foreach (var path in paths)
        {
            if (isReadOnly(path)) refused.Add(path);
            else writable.Add(path);
        }
        return (writable, refused);
    }

    [DataMember(Name = "paths")] public List<string>? Paths { get; set; }
    [DataMember(Name = "folder")] public string? Folder { get; set; }
    [DataMember(Name = "recursive")] public bool Recursive { get; set; }
    [DataMember(Name = "pattern")] public string? Pattern { get; set; }
    [DataMember(Name = "open")] public ControlJobContract? Open { get; set; }
    [DataMember(Name = "steps")] public List<ControlJobContract>? Steps { get; set; }
    [DataMember(Name = "code")] public ControlJobContract? Code { get; set; }
    [DataMember(Name = "exports")] public List<ControlJobContract>? Exports { get; set; }
    [DataMember(Name = "save")] public ProcessSaveJob? Save { get; set; }
    [DataMember(Name = "stopOnError")] public bool StopOnError { get; set; }
    [DataMember(Name = "dryRun")] public bool DryRun { get; set; }
    [DataMember(Name = "confirmToken")] public string? ConfirmToken { get; set; }

    public void Validate(IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        if ((Paths is null) == (Folder is null))
            throw new ArgumentException("Provide paths or folder, but not both.");
        if (Paths is not null)
        {
            if (Paths.Count is < 1 or > 500) throw new ArgumentException("paths must contain 1 to 500 models.");
            foreach (var path in Paths)
            {
                DocumentPathValidator.Validate(path, "paths", trustedNetworkRoots);
                if (!path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Only .rvt models can be processed.");
            }
            if (Paths.Where((path, index) => Paths.Take(index).Any(previous =>
                DocumentPathValidator.SamePath(previous, path))).Any())
                throw new ArgumentException("paths must not contain duplicates.");
        }
        if (Folder is not null)
        {
            if (Folder.StartsWith("RSN://", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Folder discovery requires a local or UNC folder.");
            NwcPathValidator.EnsureAbsoluteNoTraversal(Folder.TrimEnd('\\', '/') + "\\model.rvt", "folder", trustedNetworkRoots);
            var pattern = Pattern ?? "*.rvt";
            if (string.IsNullOrWhiteSpace(pattern) || pattern.IndexOfAny(['\\', '/', ':']) >= 0 || !pattern.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("pattern must be a .rvt file name pattern.");
        }
        var opening = Open ?? new ControlJobContract();
        if (opening.Mode is not null and not ("detached" or "detached_discard_worksets" or "local_copy" or "read_only_local"))
            throw new ArgumentException("open.mode is invalid.");
        var worksets = opening.Worksets ?? "all";
        if (worksets is not ("all" or "none" or "open" or "close") ||
            worksets == "open" && !ValidWorksets(opening.WorksetsOpen) ||
            worksets == "close" && !ValidWorksets(opening.WorksetsClose))
            throw new ArgumentException("open.worksets is invalid.");
        if (opening.Activate == true) throw new ArgumentException("Processed models must open in the background.");
        if (Steps is not null)
        {
            var parsed = ActionJobParser.Parse("batch", new ControlJobContract { Steps = Steps }, trustedNetworkRoots);
            if (parsed.Error is not null) throw new ArgumentException(parsed.Error);
        }
        if (Code is not null)
        {
            var parsed = ActionJobParser.Parse("execute-code", new ControlJobContract
            {
                Code = Code.Code,
                Transaction = Code.Transaction,
                DryRun = DryRun
            });
            if (parsed.Error is not null) throw new ArgumentException(parsed.Error);
        }
        if (Exports is not null)
        {
            foreach (var export in Exports)
            {
                if (export is null || export.Document is not null || export.TargetDocument is not null)
                    throw new ArgumentException("exports must not address a document.");
                var folder = export.Folder;
                try
                {
                    export.Folder = folder?.Replace("{model}", "model");
                    var parsed = ActionJobParser.Parse("export", export, trustedNetworkRoots);
                    if (parsed.Error is not null) throw new ArgumentException(parsed.Error);
                }
                finally { export.Folder = folder; }
            }
        }
        var save = Save ?? new ProcessSaveJob();
        save.Validate(trustedNetworkRoots);
        if (save.Mode == "in_place" && opening.Mode is ("local_copy" or "read_only_local"))
            throw new ArgumentException("in_place requires opening the source model directly.");
        if (save.Mode == "in_place" && Paths?.Any(path => path.StartsWith("RSN://", StringComparison.OrdinalIgnoreCase)) == true)
            throw new ArgumentException("in_place requires local or UNC non-workshared files.");
        if (save.Mode == "output_dir" && Paths is not null && Paths.Any(path =>
            Paths.Any(source => DocumentPathValidator.SamePath(source,
                save.OutputDir!.TrimEnd('\\', '/') + "\\" + path.Split(['\\', '/']).Last()))))
            throw new ArgumentException("A save target matches a source model.");
    }

    private static bool ValidWorksets(List<string>? names) => names is { Count: > 0 } &&
        names.All(name => !string.IsNullOrWhiteSpace(name) && !name.StartsWith("regex:", StringComparison.OrdinalIgnoreCase));
}

[DataContract]
public sealed class ProcessSaveJob
{
    [DataMember(Name = "mode")] public string? Mode { get; set; }
    [DataMember(Name = "outputDir")] public string? OutputDir { get; set; }
    [DataMember(Name = "compact")] public bool? Compact { get; set; }
    [DataMember(Name = "overwrite")] public bool Overwrite { get; set; }

    public void Validate(IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        if (Mode is not (null or "none" or "output_dir" or "in_place"))
            throw new ArgumentException("save.mode must be none, output_dir or in_place.");
        if (Mode == "output_dir")
        {
            if (string.IsNullOrWhiteSpace(OutputDir)) throw new ArgumentException("save.output_dir is required.");
            NwcPathValidator.EnsureAbsoluteNoTraversal(OutputDir!.TrimEnd('\\', '/') + "\\model.rvt", "save.output_dir", trustedNetworkRoots);
        }
        else if (OutputDir is not null) throw new ArgumentException("save.output_dir requires output_dir mode.");
    }

    public void EnsureInPlaceAllowed(bool isWorkshared)
    {
        if (Mode == "in_place" && isWorkshared)
            throw new InvalidOperationException("in_place is available only for non-workshared models.");
    }
}

[DataContract]
public sealed class ProcessModelResult
{
    [DataMember(Name = "path")] public string Path { get; set; } = string.Empty;
    [DataMember(Name = "status")] public string Status { get; set; } = "failed";
    [DataMember(Name = "elapsedMs")] public long ElapsedMs { get; set; }
    [DataMember(Name = "opened", EmitDefaultValue = false)] public ProcessModelOpenedResult? Opened { get; set; }
    [DataMember(Name = "steps", EmitDefaultValue = false)] public ActionResultData? Steps { get; set; }
    [DataMember(Name = "code", EmitDefaultValue = false)] public ProcessModelCodeResult? Code { get; set; }
    [DataMember(Name = "exports", EmitDefaultValue = false)] public List<ActionResultData>? Exports { get; set; }
    [DataMember(Name = "saved", EmitDefaultValue = false)] public string? Saved { get; set; }
    [DataMember(Name = "dialogsDismissed")] public ProcessDialogSummary DialogsDismissed { get; set; } = new();
    [DataMember(Name = "error", EmitDefaultValue = false)] public string? Error { get; set; }
    [DataMember(Name = "warnings", EmitDefaultValue = false)] public List<string>? Warnings { get; set; }
}

[DataContract]
public sealed class ProcessDialogSummary
{
    [DataMember(Name = "messages")] public List<ProcessDialogCount> Messages { get; set; } = [];
    [DataMember(Name = "truncated")] public bool Truncated { get; set; }

    public static ProcessDialogSummary FromMessages(IEnumerable<string> messages)
    {
        var summary = new ProcessDialogSummary();
        var counts = new Dictionary<string, ProcessDialogCount>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (counts.TryGetValue(message, out var item))
            {
                item.Count++;
                continue;
            }
            if (counts.Count == 50)
            {
                summary.Truncated = true;
                continue;
            }
            item = new ProcessDialogCount { Message = message, Count = 1 };
            counts.Add(message, item);
            summary.Messages.Add(item);
        }
        return summary;
    }
}

[DataContract]
public sealed class ProcessDialogCount
{
    [DataMember(Name = "message")] public string Message { get; set; } = string.Empty;
    [DataMember(Name = "count")] public int Count { get; set; }
}

[DataContract]
public sealed class ProcessModelOpenedResult
{
    [DataMember(Name = "mode")] public string Mode { get; set; } = string.Empty;
    [DataMember(Name = "worksets")] public List<string> Worksets { get; set; } = [];
    [DataMember(Name = "audited")] public bool Audited { get; set; }
    [DataMember(Name = "worksetPatternsUnmatched")] public List<string> WorksetPatternsUnmatched { get; set; } = [];
    [DataMember(Name = "warning", EmitDefaultValue = false)] public string? Warning { get; set; }
}

[DataContract]
public sealed class ProcessModelCodeResult
{
    [IgnoreDataMember] public object? ReturnValue { get; set; }
    [DataMember(Name = "returnValue")] public string ReturnValueMarker { get; set; } = string.Empty;
    [DataMember(Name = "log")] public List<string> Log { get; set; } = [];
    [DataMember(Name = "logOmittedCount", EmitDefaultValue = false)] public int LogOmittedCount { get; set; }
    [DataMember(Name = "partial", EmitDefaultValue = false)] public bool Partial { get; set; }
    [DataMember(Name = "skipped", EmitDefaultValue = false)] public List<SkippedRead>? Skipped { get; set; }
    [DataMember(Name = "skippedCount", EmitDefaultValue = false)] public int SkippedCount { get; set; }
    [DataMember(Name = "documentReceipts", EmitDefaultValue = false)] public List<CodeDocumentReceipt>? DocumentReceipts { get; set; }
    [DataMember(Name = "warning", EmitDefaultValue = false)] public string? Warning { get; set; }
}

public sealed class FileExportJob
{
    public string Format { get; set; } = string.Empty;
    public List<string>? Views { get; set; }
    public List<string>? Sheets { get; set; }
    public string? SheetSet { get; set; }
    public bool AllSheets { get; set; }
    public string? Folder { get; set; }
    public FileExportOptions Options { get; set; } = new();
    public bool Overwrite { get; set; }

    public void Validate(IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        if (Format is not ("pdf" or "dwg" or "ifc" or "csv")) throw new ArgumentException("format must be pdf, dwg, ifc or csv.");
        if (Folder is not null)
            NwcPathValidator.Validate(Folder.TrimEnd('\\', '/') + "\\export.nwc", trustedNetworkRoots);
        if (Format is "pdf" or "dwg" && Views is null && Sheets is null && SheetSet is null && !AllSheets)
            throw new ArgumentException("At least one view, sheet, sheet_set or all_sheets target is required.");
        if (Format is "ifc" or "csv" && (Sheets is not null || SheetSet is not null || AllSheets))
            throw new ArgumentException("Sheets are supported only for pdf and dwg.");
        if (Format == "ifc" && Views is { Count: > 1 }) throw new ArgumentException("IFC accepts at most one view.");
        if (Views?.Any(string.IsNullOrWhiteSpace) == true || Sheets?.Any(string.IsNullOrWhiteSpace) == true)
            throw new ArgumentException("Targets must not be blank.");
        Options.Validate(Format);
    }

    public static string FileName(string name, string extension)
    {
        var safe = new string(name.Select(character => character < 32 || "<>:\"/\\|?*".Contains(character) ? '_' : character).ToArray()).Trim().TrimEnd('.', ' ');
        if (safe.Length == 0) throw new ArgumentException("Export file name is empty.");
        var stem = safe.Split('.')[0].ToUpperInvariant();
        if (NwcPathValidator.IsReservedDeviceName(stem)) safe = $"_{safe}";
        return safe.EndsWith($".{extension}", StringComparison.OrdinalIgnoreCase) ? safe : $"{safe}.{extension}";
    }

    public static string? FirstUnwritable(IEnumerable<string> paths)
    {
        if (paths is null) throw new ArgumentNullException(nameof(paths));
        foreach (var path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return path;
            }
        }
        return null;
    }

    public static IReadOnlyDictionary<string, string> CaptureState(IEnumerable<string> paths)
    {
        if (paths is null) throw new ArgumentNullException(nameof(paths));
        var state = new Dictionary<string, string>();
        foreach (var path in paths)
        {
            var file = new FileInfo(path);
            if (file.Exists) state[path] = $"{file.Length}:{file.LastWriteTimeUtc.Ticks}";
        }
        return state;
    }

    public static bool IsUnchanged(IReadOnlyDictionary<string, string> before, string path)
    {
        if (before is null) throw new ArgumentNullException(nameof(before));
        if (path is null) throw new ArgumentNullException(nameof(path));
        if (!before.TryGetValue(path, out var state)) return false;
        var file = new FileInfo(path);
        return file.Exists && state == $"{file.Length}:{file.LastWriteTimeUtc.Ticks}";
    }

    public static string FailureMessage(string error, IEnumerable<string> paths, IReadOnlyDictionary<string, string> before)
    {
        var written = new List<string>();
        var notWritten = new List<string>();
        foreach (var path in paths)
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length > 0 && !IsUnchanged(before, path))
                written.Add(file.Name);
            else
                notWritten.Add(file.Name);
        }
        return $"{error} Written files: [{string.Join(", ", written)}]. " +
            $"Not written files: [{string.Join(", ", notWritten)}]. " +
            "Completed file writes and replacements are not undone.";
    }

    public string ConfirmationArguments(IEnumerable<string> plannedTargets, IEnumerable<long> targetIds, bool dryRun)
    {
        var options = Format switch
        {
            "pdf" => new FileExportOptions
            {
                Combine = Options.Combine ?? true,
                Color = Options.Color ?? "color",
                ZoomPercent = Options.ZoomPercent ?? 100,
                HideCropBoundaries = Options.HideCropBoundaries ?? true,
                HideScopeBoxes = Options.HideScopeBoxes ?? true
            },
            "dwg" => new FileExportOptions
            {
                Setup = Options.Setup,
                MergedViews = Options.MergedViews ?? false,
                FileVersion = Options.FileVersion?.ToUpperInvariant()
            },
            "ifc" => new FileExportOptions
            {
                Version = Options.Version ?? "IFC2x3CV2",
                ExportBaseQuantities = Options.ExportBaseQuantities ?? true,
                SpaceBoundaries = Options.SpaceBoundaries ?? 0,
                SplitWallsByLevel = Options.SplitWallsByLevel ?? false
            },
            "csv" => new FileExportOptions
            {
                Delimiter = Options.Delimiter ?? ",",
                Headers = Options.Headers ?? true,
                Title = Options.Title ?? false,
                GroupHeaders = Options.GroupHeaders ?? false
            },
            _ => throw new ArgumentException("format must be pdf, dwg, ifc or csv.")
        };
        return DocumentConfirmationBinding.ExportArguments("export", plannedTargets, Format, Overwrite, dryRun) +
            ":" + DocumentConfirmationBinding.CodeHash(ToolJson.Serialize(targetIds.ToArray()) + ToolJson.Serialize(options));
    }
}

[DataContract]
public sealed class FileExportOptions
{
    [DataMember(Name = "combine")] public bool? Combine { get; set; }
    [DataMember(Name = "file_name")] public string? FileName { get; set; }
    [DataMember(Name = "naming")] public string? Naming { get; set; }
    [DataMember(Name = "color")] public string? Color { get; set; }
    [DataMember(Name = "zoom_percent")] public int? ZoomPercent { get; set; }
    [DataMember(Name = "paper")] public string? Paper { get; set; }
    [DataMember(Name = "hide_crop_boundaries")] public bool? HideCropBoundaries { get; set; }
    [DataMember(Name = "hide_scope_boxes")] public bool? HideScopeBoxes { get; set; }
    [DataMember(Name = "setup")] public string? Setup { get; set; }
    [DataMember(Name = "merged_views")] public bool? MergedViews { get; set; }
    [DataMember(Name = "file_version")] public string? FileVersion { get; set; }
    [DataMember(Name = "version")] public string? Version { get; set; }
    [DataMember(Name = "export_base_quantities")] public bool? ExportBaseQuantities { get; set; }
    [DataMember(Name = "space_boundaries")] public int? SpaceBoundaries { get; set; }
    [DataMember(Name = "split_walls_by_level")] public bool? SplitWallsByLevel { get; set; }
    [DataMember(Name = "delimiter")] public string? Delimiter { get; set; }
    [DataMember(Name = "headers")] public bool? Headers { get; set; }
    [DataMember(Name = "title")] public bool? Title { get; set; }
    [DataMember(Name = "group_headers")] public bool? GroupHeaders { get; set; }
    [DataMember(Name = "encoding")] public string? Encoding { get; set; }

    public void ValidateIfcVersion(string revitVersion, IReadOnlyCollection<string> apiVersions)
    {
        if (apiVersions is null) throw new ArgumentNullException(nameof(apiVersions));
        var requested = Version ?? "IFC2x3CV2";
        if (!apiVersions.Contains(requested))
        {
            var supported = new[] { "IFC2x3CV2", "IFC4RV", "IFC4x3" }.Where(apiVersions.Contains);
            throw new ArgumentException($"IFC version {requested} is not supported by this Revit {revitVersion} build. Supported values: {string.Join(", ", supported)}.");
        }
    }

    public void Validate(string format)
    {
        if (format == "ifc" && (Combine.HasValue || Naming is not null || Color is not null ||
            ZoomPercent.HasValue || Paper is not null || HideCropBoundaries.HasValue || HideScopeBoxes.HasValue ||
            Setup is not null || MergedViews.HasValue || FileVersion is not null || Delimiter is not null ||
            Headers.HasValue || Title.HasValue || GroupHeaders.HasValue || Encoding is not null))
            throw new ArgumentException("Unsupported IFC options. Supported keys: file_name, version, export_base_quantities, space_boundaries, split_walls_by_level.");
        if (format == "pdf" && (Naming is not null and not ("sheet_number_name" or "view_name") ||
            Color is not null and not ("color" or "grayscale" or "black_line") ||
            ZoomPercent is < 1 or > 1000 || Paper is not null and not "auto"))
            throw new ArgumentException("Invalid PDF options.");
        if (format == "ifc" && (Version is not null and not ("IFC2x3CV2" or "IFC4RV" or "IFC4x3") || SpaceBoundaries is < 0 or > 2))
            throw new ArgumentException("Invalid IFC options. Supported version values: IFC2x3CV2, IFC4RV, IFC4x3 (Revit 2023+); space_boundaries: 0, 1, 2.");
        if (format == "csv" && (Delimiter is not null && Delimiter.Length != 1 || Encoding is not null && Encoding != "utf-8"))
            throw new ArgumentException("CSV delimiter must be one character and encoding must be utf-8.");
        if (FileName is not null && (FileName.Length == 0 || FileName.IndexOfAny(['/', '\\']) >= 0 || FileName == "." || FileName == ".."))
            throw new ArgumentException("file_name must be a file name, not a path.");
    }
}

public sealed class NwcExportJob
{
    public string Path { get; set; } = string.Empty;
    public string? SettingsXml { get; set; }
    public HashSet<string> ExplicitOptions { get; set; } = [];
    public static HashSet<string> GetExplicitOptions(ControlJobContract job)
    {
        var options = new HashSet<string>(StringComparer.Ordinal);
        if (job.Scope is not null) options.Add("scope");
        if (job.Coordinates is not null) options.Add("coordinates");
        if (job.NwcParameters is not null) options.Add("parameters");
        if (job.ExportElementIds.HasValue) options.Add("export_element_ids");
        if (job.ConvertElementProperties.HasValue) options.Add("convert_element_properties");
        if (job.ExportParts.HasValue) options.Add("export_parts");
        if (job.ExportRoomAsAttribute.HasValue) options.Add("export_room_as_attribute");
        if (job.ExportRoomGeometry.HasValue) options.Add("export_room_geometry");
        if (job.ConvertLights.HasValue) options.Add("convert_lights");
        if (job.ConvertLinkedCadFormats.HasValue) options.Add("convert_linked_cad_formats");
        if (job.ExportLinks.HasValue) options.Add("export_links");
        if (job.ExportUrls.HasValue) options.Add("export_urls");
        if (job.DivideFileIntoLevels.HasValue) options.Add("divide_file_into_levels");
        if (job.FindMissingMaterials.HasValue) options.Add("find_missing_materials");
        if (job.FacetingFactor.HasValue) options.Add("faceting_factor");
        return options;
    }
    public string Scope { get; set; } = "model";
    public string? View { get; set; }
    public string Coordinates { get; set; } = "shared";
    public string Parameters { get; set; } = "all";
    public bool ExportElementIds { get; set; }
    public bool ConvertElementProperties { get; set; }
    public bool ExportParts { get; set; }
    public bool ExportRoomAsAttribute { get; set; }
    public bool ExportRoomGeometry { get; set; }
    public bool ConvertLights { get; set; }
    public bool ConvertLinkedCadFormats { get; set; }
    public bool ExportLinks { get; set; }
    public bool ExportUrls { get; set; }
    public bool DivideFileIntoLevels { get; set; }
    public bool FindMissingMaterials { get; set; }
    public double FacetingFactor { get; set; }
    public bool Overwrite { get; set; }
}

public sealed class LinkDatumJobOptions
{
    public string Link { get; set; } = "";
    public List<string> Kinds { get; set; } = ["grids", "levels"];
    public Dictionary<string, string> NameMap { get; set; } = [];
    public string Prefix { get; set; } = "";
    public string Suffix { get; set; } = "";
    public double LevelOffsetMm { get; set; }
    public bool ReuseMatching { get; set; } = true;
    public double ToleranceMm { get; set; } = 0.5;
    public bool CreateMissing { get; set; } = true;
    public string? LevelType { get; set; }
    public string? GridType { get; set; }
    public bool IncludePinned { get; set; }
    public bool CreatePlanViews { get; set; }
    public string? PlanViewType { get; set; }
}

[DataContract]
public sealed class WorksetMasks
{
    [DataMember(Name = "hideMask")] public List<string> HideMask { get; set; } = [];
    [DataMember(Name = "showMask")] public List<string> ShowMask { get; set; } = [];
}

[DataContract]
public sealed class VisibilityFilterOption
{
    [DataMember(Name = "name")] public string Name { get; set; } = "";
    [DataMember(Name = "visible")] public bool Visible { get; set; }
}

public sealed class ViewVisibilityOptions
{
    public string View { get; set; } = "";
    public List<string> HideCategories { get; set; } = [];
    public List<string> ShowCategories { get; set; } = [];
    public Dictionary<string, bool> CategoryClasses { get; set; } = [];
    public List<string> HideCategoriesByType { get; set; } = [];
    public WorksetMasks Worksets { get; set; } = new();
    public List<VisibilityFilterOption> Filters { get; set; } = [];
    public string? TemplateMode { get; set; }
}

public sealed class LinkRemovalOptions
{
    public List<string> Links { get; set; } = [];
    public List<string> Kinds { get; set; } = ["revit", "cad", "point_cloud"];
    public bool IncludeImportedCad { get; set; }
}

public static class WorksetMask
{
    public static void Validate(string mask)
    {
        if (string.IsNullOrWhiteSpace(mask)) throw new ArgumentException("Workset mask must not be blank.");
        if (mask.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            try { _ = new Regex(mask.Substring(6), RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
            catch (ArgumentException exception) { throw new ArgumentException($"Invalid workset regex: {exception.Message}"); }
        }
    }

    public static bool Matches(string name, string mask)
    {
        Validate(mask);
        var pattern = mask.StartsWith("regex:", StringComparison.OrdinalIgnoreCase)
            ? mask.Substring(6) : "^" + Regex.Escape(mask).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
    }
}

public static class OpenWorksetSelector
{
    public static (List<string> Selected, List<string> Unmatched) Select(
        IReadOnlyCollection<string> available, string mode, IReadOnlyCollection<string> requested)
    {
        var unmatched = new List<string>();
        foreach (var name in requested)
        {
            var pattern = name.IndexOfAny(['*', '?']) >= 0;
            if (!available.Any(item => WorksetMask.Matches(item, name)))
            {
                if (!pattern) throw new ArgumentException($"A requested workset was not found: {name}.");
                unmatched.Add(name);
            }
        }
        var selected = available.Where(name => mode == "close"
            ? !requested.Any(mask => WorksetMask.Matches(name, mask))
            : requested.Any(mask => WorksetMask.Matches(name, mask))).ToList();
        return (selected, unmatched);
    }
}

public static class CategoryTypeExpansion
{
    public static List<string> Expand(IEnumerable<string> requestedTypes, IEnumerable<(string Name, string Type)> categories)
    {
        var types = requestedTypes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return categories.Where(category => types.Contains(category.Type))
            .Select(category => category.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

[DataContract]
public sealed class VisibilityChange
{
    [DataMember(Name = "setting")] public string Setting { get; set; } = "";
    [DataMember(Name = "before")] public string Before { get; set; } = "";
    [DataMember(Name = "after")] public string After { get; set; } = "";
}

[DataContract]
public sealed class ViewVisibilityResult
{
    [DataMember(Name = "viewId")] public long ViewId { get; set; }
    [DataMember(Name = "viewName")] public string ViewName { get; set; } = "";
    [DataMember(Name = "changes")] public List<VisibilityChange> Changes { get; set; } = [];
    [DataMember(Name = "categoryFailures")] public List<string> CategoryFailures { get; set; } = [];
    [DataMember(Name = "matchedWorksets")] public List<string> MatchedWorksets { get; set; } = [];
    [DataMember(Name = "affectedViews")] public List<string> AffectedViews { get; set; } = [];
}

[DataContract]
public sealed class RemovedLink
{
    [DataMember(Name = "id")] public long Id { get; set; }
    [DataMember(Name = "name")] public string Name { get; set; } = "";
    [DataMember(Name = "kind")] public string Kind { get; set; } = "";
    [DataMember(Name = "instanceCount")] public int InstanceCount { get; set; }
}

[DataContract]
public sealed class LinkRemovalResult
{
    [DataMember(Name = "removed")] public List<RemovedLink> Removed { get; set; } = [];
    [DataMember(Name = "warning", EmitDefaultValue = false)] public string? Warning { get; set; }
}

public sealed partial class ControlJobContract
{
    [DataMember(Name = "toolParameters")] public string? ToolParameters { get; set; }
    [DataMember(Name = "toolTests")] public string? ToolTests { get; set; }
    [DataMember(Name = "toolBinding")] public string? ToolBinding { get; set; }
    [DataMember(Name = "redactPaths")] public bool RedactPaths { get; set; }
    [DataMember(Name = "toolArgs")] public string? ToolArgs { get; set; }
    [DataMember(Name = "toolDescription")] public string? ToolDescription { get; set; }
    [DataMember(Name = "toolMode")] public string? ToolMode { get; set; }
    [DataMember(Name = "toolYears")] public int[]? ToolYears { get; set; }
    [DataMember(Name = "process")] public ProcessModelsJob? ProcessModels { get; set; }
    [DataMember(Name = "code")] public string? Code { get; set; }
    [DataMember(Name = "transaction")] public string? Transaction { get; set; }
    [DataMember(Name = "maxSeconds")] public int? MaxSeconds { get; set; }
    [DataMember(Name = "profile")] public bool? Profile { get; set; }
    [DataMember(Name = "includeWarnings")] public bool? IncludeWarnings { get; set; }
    [DataMember(Name = "targetYears")] public int[]? TargetYears { get; set; }
    [DataMember(Name = "document")] public string? Document { get; set; }
    [DataMember(Name = "mode")] public string? Mode { get; set; }
    [DataMember(Name = "worksets")] public string? Worksets { get; set; }
    [DataMember(Name = "worksetsOpen")] public List<string>? WorksetsOpen { get; set; }
    [DataMember(Name = "worksetsClose")] public List<string>? WorksetsClose { get; set; }
    [DataMember(Name = "zoom")] public string? Zoom { get; set; }
    [DataMember(Name = "zoomElementIds")] public List<long>? ZoomElementIds { get; set; }
    [DataMember(Name = "activateDocument")] public bool? ActivateDocument { get; set; }
    [DataMember(Name = "keepActive")] public bool? KeepActive { get; set; }
    [DataMember(Name = "kind")] public string? DocumentKind { get; set; }
    [DataMember(Name = "template")] public string? Template { get; set; }
    [DataMember(Name = "name")] public string? Name { get; set; }
    [DataMember(Name = "activate")] public bool? Activate { get; set; }
    [DataMember(Name = "audit")] public bool? Audit { get; set; }
    [DataMember(Name = "save")] public bool? Save { get; set; }
    [DataMember(Name = "saveAs")] public string? SaveAs { get; set; }
    [DataMember(Name = "compact")] public bool? Compact { get; set; }
    [DataMember(Name = "comment")] public string? Comment { get; set; }
    [DataMember(Name = "relinquish")] public string? Relinquish { get; set; }
    [DataMember(Name = "relinquishFlags")] public Dictionary<string, bool>? RelinquishFlags { get; set; }
    [DataMember(Name = "saveLocalBefore")] public bool? SaveLocalBefore { get; set; }
    [DataMember(Name = "saveLocalAfter")] public bool? SaveLocalAfter { get; set; }
    [DataMember(Name = "enabled")] public bool? Enabled { get; set; }
    [DataMember(Name = "confirmToken")] public string? ConfirmToken { get; set; }
    [DataMember(Name = "hideCategories")] public List<string>? HideCategories { get; set; }
    [DataMember(Name = "showCategories")] public List<string>? ShowCategories { get; set; }
    [DataMember(Name = "categoryClasses")] public Dictionary<string, bool>? CategoryClasses { get; set; }
    [DataMember(Name = "hideCategoriesByType")] public List<string>? HideCategoriesByType { get; set; }
    [DataMember(Name = "visibilityWorksets")] public WorksetMasks? VisibilityWorksets { get; set; }
    [DataMember(Name = "filters")] public List<VisibilityFilterOption>? Filters { get; set; }
    [DataMember(Name = "templateMode")] public string? TemplateMode { get; set; }
    [DataMember(Name = "links")] public List<string>? Links { get; set; }
    [DataMember(Name = "includeImportedCad")] public bool? IncludeImportedCad { get; set; }
    [DataMember(Name = "path")] public string? Path { get; set; }
    [DataMember(Name = "settingsXml")] public string? SettingsXml { get; set; }
    [DataMember(Name = "scope")] public string? Scope { get; set; }
    [DataMember(Name = "coordinates")] public string? Coordinates { get; set; }
    [DataMember(Name = "exportElementIds")] public bool? ExportElementIds { get; set; }
    [DataMember(Name = "convertElementProperties")] public bool? ConvertElementProperties { get; set; }
    [DataMember(Name = "exportParts")] public bool? ExportParts { get; set; }
    [DataMember(Name = "exportRoomAsAttribute")] public bool? ExportRoomAsAttribute { get; set; }
    [DataMember(Name = "exportRoomGeometry")] public bool? ExportRoomGeometry { get; set; }
    [DataMember(Name = "convertLights")] public bool? ConvertLights { get; set; }
    [DataMember(Name = "convertLinkedCadFormats")] public bool? ConvertLinkedCadFormats { get; set; }
    [DataMember(Name = "exportLinks")] public bool? ExportLinks { get; set; }
    [DataMember(Name = "exportUrls")] public bool? ExportUrls { get; set; }
    [DataMember(Name = "divideFileIntoLevels")] public bool? DivideFileIntoLevels { get; set; }
    [DataMember(Name = "findMissingMaterials")] public bool? FindMissingMaterials { get; set; }
    [DataMember(Name = "facetingFactor")] public double? FacetingFactor { get; set; }
    [DataMember(Name = "overwrite")] public bool? Overwrite { get; set; }
    [DataMember(Name = "nwcParameters")] public string? NwcParameters { get; set; }
    [DataMember(Name = "link")] public string? Link { get; set; }
    [DataMember(Name = "kinds")] public List<string>? Kinds { get; set; }
    [DataMember(Name = "nameMap")] public Dictionary<string, string>? NameMap { get; set; }
    [DataMember(Name = "prefix")] public string? Prefix { get; set; }
    [DataMember(Name = "suffix")] public string? Suffix { get; set; }
    [DataMember(Name = "levelOffsetMm")] public double? LevelOffsetMm { get; set; }
    [DataMember(Name = "reuseMatching")] public bool? ReuseMatching { get; set; }
    [DataMember(Name = "toleranceMm")] public double? ToleranceMm { get; set; }
    [DataMember(Name = "createMissing")] public bool? CreateMissing { get; set; }
    [DataMember(Name = "levelType")] public string? LevelType { get; set; }
    [DataMember(Name = "gridType")] public string? GridType { get; set; }
    [DataMember(Name = "includePinned")] public bool? IncludePinned { get; set; }
    [DataMember(Name = "createPlanViews")] public bool? CreatePlanViews { get; set; }
    [DataMember(Name = "planViewType")] public string? PlanViewType { get; set; }
    [DataMember(Name = "viewFamilyType")] public string? ViewFamilyType { get; set; }
    [DataMember(Name = "scale")] public int? Scale { get; set; }
    [DataMember(Name = "displayStyle")] public string? DisplayStyle { get; set; }
    [DataMember(Name = "detailLevel")] public string? DetailLevel { get; set; }
    [DataMember(Name = "box")] public ViewBoxContract? Box { get; set; }
    [DataMember(Name = "sheet")] public string? Sheet { get; set; }
    [DataMember(Name = "number")] public string? Number { get; set; }
    [DataMember(Name = "titleBlock")] public string? TitleBlock { get; set; }
    [DataMember(Name = "category")] public string? Category { get; set; }
    [DataMember(Name = "leader")] public bool? Leader { get; set; }
    [DataMember(Name = "orientation")] public string? Orientation { get; set; }
    [DataMember(Name = "skipTagged")] public bool? SkipTagged { get; set; }
    [DataMember(Name = "scheduleFields")] public List<string>? ScheduleFields { get; set; }
    [DataMember(Name = "scheduleFilters")] public List<ScheduleFilterContract>? ScheduleFilters { get; set; }
    [DataMember(Name = "scheduleSort")] public List<ScheduleSortContract>? ScheduleSort { get; set; }
    [DataMember(Name = "itemized")] public bool? Itemized { get; set; }
    [DataMember(Name = "areaSchemeId")] public long? AreaSchemeId { get; set; }
    [DataMember(Name = "pointsMm")] public List<List<double>>? PointsMm { get; set; }
    [DataMember(Name = "systemType")] public string? SystemType { get; set; }
    [DataMember(Name = "widthMm")] public double? WidthMm { get; set; }
    [DataMember(Name = "diameterMm")] public double? DiameterMm { get; set; }
    [DataMember(Name = "offsetMm")] public double? OffsetMm { get; set; }
    [DataMember(Name = "connectTo")] public long? ConnectTo { get; set; }
    [DataMember(Name = "dryRun")] public bool? DryRun { get; set; }
    [DataMember(Name = "steps")] public List<ControlJobContract>? Steps { get; set; }
    [DataMember(Name = "elementIds")] public List<long>? ElementIds { get; set; }
    [DataMember(Name = "select")] public bool? Select { get; set; }
    [DataMember(Name = "reset")] public bool? Reset { get; set; }
    [DataMember(Name = "color")] public string? Color { get; set; }
    [DataMember(Name = "viewScope")] public string? ViewScope { get; set; }
    [DataMember(Name = "halftoneOthers")] public bool? HalftoneOthers { get; set; }
    [DataMember(Name = "lineWeight")] public int? LineWeight { get; set; }
    [DataMember(Name = "fill")] public bool? Fill { get; set; }
    [DataMember(Name = "transparency")] public int? Transparency { get; set; }
    [DataMember(Name = "dxMm")] public double? DxMm { get; set; }
    [DataMember(Name = "dyMm")] public double? DyMm { get; set; }
    [DataMember(Name = "dzMm")] public double? DzMm { get; set; }
    [DataMember(Name = "angleDeg")] public double? AngleDeg { get; set; }
    [DataMember(Name = "centerMm")] public List<double>? CenterMm { get; set; }
    [DataMember(Name = "count")] public int? Count { get; set; }
    [DataMember(Name = "axis")] public string? Axis { get; set; }
    [DataMember(Name = "pointMm")] public List<double>? PointMm { get; set; }
    [DataMember(Name = "copy")] public bool? Copy { get; set; }
    [DataMember(Name = "maxElements")] public int? MaxElements { get; set; }
    [DataMember(Name = "includeTypeParameters")] public bool? IncludeTypeParameters { get; set; }
    [DataMember(Name = "queryFilters")] public ControlJobContract? QueryFilters { get; set; }
    [DataMember(Name = "typeName")] public string? TypeName { get; set; }
    [DataMember(Name = "paths")] public List<string>? Paths { get; set; }
    [DataMember(Name = "load")] public List<string>? Load { get; set; }
    [DataMember(Name = "placements")] public List<FamilyPlacementContract>? Placements { get; set; }
    [DataMember(Name = "atRooms")] public RoomPlacementContract? AtRooms { get; set; }
    [DataMember(Name = "xMm")] public double? XMm { get; set; }
    [DataMember(Name = "yMm")] public double? YMm { get; set; }
    [DataMember(Name = "rotationDeg")] public double? RotationDeg { get; set; }
    [DataMember(Name = "startMm")] public List<double>? StartMm { get; set; }
    [DataMember(Name = "endMm")] public List<double>? EndMm { get; set; }
    [DataMember(Name = "wallType")] public string? WallType { get; set; }
    [DataMember(Name = "heightMm")] public double? HeightMm { get; set; }
    [DataMember(Name = "cadId")] public long? CadId { get; set; }
    [DataMember(Name = "cadLink")] public bool? CadLink { get; set; }
    [DataMember(Name = "origin")] public string? Origin { get; set; }
    [DataMember(Name = "units")] public string? Units { get; set; }
    [DataMember(Name = "layers")] public List<string>? Layers { get; set; }
    [DataMember(Name = "minThicknessMm")] public double? MinThicknessMm { get; set; }
    [DataMember(Name = "maxThicknessMm")] public double? MaxThicknessMm { get; set; }
    [DataMember(Name = "minLengthMm")] public double? MinLengthMm { get; set; }
    [DataMember(Name = "maxGapMm")] public double? MaxGapMm { get; set; }
    [DataMember(Name = "join")] public bool? Join { get; set; }
    [DataMember(Name = "elementId")] public long? ActionElementId { get; set; }
    [DataMember(Name = "parameter")] public string? Parameter { get; set; }
    [DataMember(Name = "parameterId")] public string? ParameterId { get; set; }
    [DataMember(Name = "value")] public object? Value { get; set; }
    [DataMember(Name = "detail")] public string? Detail { get; set; }
    [DataMember(Name = "families")] public List<string>? Families { get; set; }
    [DataMember(Name = "operations")] public List<FamilyEditOperationContract>? Operations { get; set; }
    [DataMember(Name = "overwriteParameterValues")] public bool? OverwriteParameterValues { get; set; }
    [DataMember(Name = "stopOnError")] public bool? StopOnError { get; set; }
}

[DataContract]
public sealed class ScheduleFilterContract
{
    [DataMember(Name = "field")] public string? Field { get; set; }
    [DataMember(Name = "operator")] public string? Operator { get; set; }
    [DataMember(Name = "value")] public string? Value { get; set; }
}

[DataContract]
public sealed class ScheduleSortContract
{
    [DataMember(Name = "field")] public string? Field { get; set; }
    [DataMember(Name = "descending")] public bool Descending { get; set; }
    [DataMember(Name = "header")] public bool Header { get; set; }
    [DataMember(Name = "footer")] public bool Footer { get; set; }
    [DataMember(Name = "blankLine")] public bool BlankLine { get; set; }
}

[DataContract]
public sealed class ScheduleFieldResult
{
    [DataMember(Name = "requested")] public string Requested { get; set; } = "";
    [DataMember(Name = "name")] public string Name { get; set; } = "";
}

public static class ScheduleFilterOperators
{
    private static readonly HashSet<string> WithValue = new(StringComparer.Ordinal)
    {
        "equal", "not_equal", "greater_than", "greater_than_or_equal", "less_than", "less_than_or_equal",
        "contains", "not_contains", "begins_with", "not_begins_with", "ends_with", "not_ends_with"
    };

    public static bool IsKnown(string? value) => value is not null && (WithValue.Contains(value) || value is "has_value" or "has_no_value");

    public static bool RequiresValue(string value) => WithValue.Contains(value);
}

[DataContract]
public sealed class FamilyPlacementContract : SheetViewPlacement
{
    public static bool OffsetMatches(double requestedMm, double actualMm) =>
        !double.IsNaN(actualMm) && !double.IsInfinity(actualMm) && Math.Abs(requestedMm - actualMm) <= 0.01;

    public static string? PlacementRefusal(string family, string placementType, bool hasHost)
    {
        if (!hasHost && placementType == "OneLevelBasedHosted")
            return $"Family '{family}' needs a host: pass host_id of a wall, floor or ceiling in a revit_place_families placement.";
        if (!hasHost && placementType is "CurveBased" or "CurveDrivenStructural" or "CurveBasedDetail")
            return $"Family '{family}' is placed along a line, which this tool does not support.";
        if (hasHost && placementType is not ("OneLevelBasedHosted" or "WorkPlaneBased"))
            return $"Family '{family}' is not hosted.";
        return null;
    }

    public static string? HostKindRefusal(string family, int? hostingBehavior, string hostKind, long hostId)
    {
        var expected = hostingBehavior switch
        {
            1 => "wall",
            2 => "floor",
            3 => "ceiling",
            4 => "roof",
            _ => null
        };
        return expected is not null && expected != hostKind
            ? $"Family '{family}' is {expected} hosted; host {hostId} is a {hostKind}."
            : null;
    }

    public static bool PointMatches(double requestedXMm, double requestedYMm, double actualXMm, double actualYMm) =>
        !double.IsNaN(actualXMm) && !double.IsInfinity(actualXMm) &&
        !double.IsNaN(actualYMm) && !double.IsInfinity(actualYMm) &&
        Math.Abs(requestedXMm - actualXMm) <= 1 && Math.Abs(requestedYMm - actualYMm) <= 1;

    [DataMember(Name = "family")] public string? Family { get; set; }
    [DataMember(Name = "typeName")] public string? TypeName { get; set; }
    [DataMember(Name = "zMm")] public double ZMm { get; set; }
    [DataMember(Name = "level")] public string? Level { get; set; }
    [DataMember(Name = "rotationDeg")] public double RotationDeg { get; set; }
    [DataMember(Name = "hostId")] public long? HostId { get; set; }
    [DataMember(Name = "parameters")] public Dictionary<string, object>? Parameters { get; set; }
}

[DataContract]
public sealed class RoomPlacementContract
{
    [DataMember(Name = "family")] public string? Family { get; set; }
    [DataMember(Name = "typeName")] public string? TypeName { get; set; }
    [DataMember(Name = "level")] public string? Level { get; set; }
    [DataMember(Name = "rooms")] public List<string>? Rooms { get; set; }
    [DataMember(Name = "zMm")] public double ZMm { get; set; }
    [DataMember(Name = "rotationDeg")] public double RotationDeg { get; set; }
    [DataMember(Name = "parameters")] public Dictionary<string, object>? Parameters { get; set; }
}

[DataContract]
public sealed class FamilyEditOperationContract
{
    [DataMember(Name = "op")] public string? Op { get; set; }
    [DataMember(Name = "parameters")] public List<SharedParameterSpec>? Parameters { get; set; }
    [DataMember(Name = "replaceFamilyParameter")] public bool ReplaceFamilyParameter { get; set; }
    [DataMember(Name = "sharedParameterFile")] public string? SharedParameterFile { get; set; }
    [DataMember(Name = "names")] public List<string>? Names { get; set; }
    [DataMember(Name = "includeShared")] public bool IncludeShared { get; set; }
    [DataMember(Name = "shared")] public bool? Shared { get; set; }
}

[DataContract]
public sealed class SharedParameterSpec
{
    private bool? _instance;

    [DataMember(Name = "name")] public string? Name { get; set; }
    [DataMember(Name = "guid")] public string? Guid { get; set; }
    [DataMember(Name = "group")] public string? Group { get; set; }
    [DataMember(Name = "instance")] public bool Instance { get => _instance ?? true; set => _instance = value; }
}

[DataContract]
public sealed class SkippedByReason
{
    [DataMember(Name = "missing", Order = 0)] public List<long> Missing { get; set; } = [];
    [DataMember(Name = "readOnly", Order = 1)] public List<long> ReadOnly { get; set; } = [];
    [DataMember(Name = "typeParameter", Order = 2)] public List<long> TypeParameter { get; set; } = [];
    [DataMember(Name = "inGroup", Order = 3)] public List<long> InGroup { get; set; } = [];
    [DataMember(Name = "pinned", Order = 4, EmitDefaultValue = false)] public List<long>? Pinned { get; set; }
    [DataMember(Name = "hosted", Order = 5, EmitDefaultValue = false)] public List<long>? Hosted { get; set; }
    [DataMember(Name = "constrained", Order = 6, EmitDefaultValue = false)] public List<long>? Constrained { get; set; }
}

/// <summary>Advisory note about a known Revit API pitfall found in script source.</summary>
[DataContract]
public sealed record ScriptWarning
{
    [DataMember(Name = "ruleId")] public string RuleId { get; init; } = string.Empty;
    [DataMember(Name = "member")] public string Member { get; init; } = string.Empty;
    [DataMember(Name = "message")] public string Message { get; init; } = string.Empty;
    [DataMember(Name = "line", EmitDefaultValue = false)] public int? Line { get; init; }
    [DataMember(Name = "severity", EmitDefaultValue = false)] public string? Severity { get; init; }
    [DataMember(Name = "category", EmitDefaultValue = false)] public string? Category { get; init; }
    [DataMember(Name = "confidence", EmitDefaultValue = false)] public string? Confidence { get; init; }
    [DataMember(Name = "suggestedFix", EmitDefaultValue = false)] public string? SuggestedFix { get; init; }
}

[DataContract]
public sealed record BlastRadiusCategory
{
    [DataMember(Name = "name")] public string Name { get; init; } = string.Empty;
    [DataMember(Name = "added")] public int Added { get; set; }
    [DataMember(Name = "modified")] public int Modified { get; set; }
    [DataMember(Name = "deleted")] public int Deleted { get; set; }
    [IgnoreDataMember] public int Total => Added + Modified + Deleted;
}

/// <summary>Element counts a script touched, in total and for the most touched categories.</summary>
[DataContract]
public sealed record BlastRadiusSummary
{
    public const int MaxCategories = 20;
    [DataMember(Name = "added")] public int Added { get; init; }
    [DataMember(Name = "modified")] public int Modified { get; init; }
    [DataMember(Name = "deleted")] public int Deleted { get; init; }
    [DataMember(Name = "categories")] public List<BlastRadiusCategory> Categories { get; init; } = [];
    [DataMember(Name = "categoriesOmitted", EmitDefaultValue = false)] public int CategoriesOmitted { get; init; }
}

/// <summary>Aggregates per-category change counts and caps them to the most touched categories.</summary>
public sealed class BlastRadiusCounter
{
    public const string UnknownCategory = "(no category)";
    private readonly Dictionary<string, BlastRadiusCategory> _categories = new(StringComparer.Ordinal);

    public void Add(string? category, int added = 0, int modified = 0, int deleted = 0)
    {
        if (added == 0 && modified == 0 && deleted == 0) return;
        var name = string.IsNullOrWhiteSpace(category) ? UnknownCategory : category!;
        if (!_categories.TryGetValue(name, out var counts)) _categories.Add(name, counts = new BlastRadiusCategory { Name = name });
        counts.Added += added;
        counts.Modified += modified;
        counts.Deleted += deleted;
    }

    public BlastRadiusSummary ToSummary(int maxCategories = BlastRadiusSummary.MaxCategories)
    {
        var ranked = _categories.Values.OrderByDescending(item => item.Total).ThenBy(item => item.Name, StringComparer.Ordinal).ToList();
        return new BlastRadiusSummary
        {
            Added = ranked.Sum(item => item.Added),
            Modified = ranked.Sum(item => item.Modified),
            Deleted = ranked.Sum(item => item.Deleted),
            Categories = ranked.Take(maxCategories).Select(item => item with { }).ToList(),
            CategoriesOmitted = Math.Max(0, ranked.Count - maxCategories)
        };
    }
}

[DataContract]
[KnownType(typeof(List<string>))]
[KnownType(typeof(List<PlacementFailure>))]
[KnownType(typeof(SkippedByReason))]
public sealed class ActionResultData
{
    [DataMember(Name = "failures", EmitDefaultValue = false)] public List<RevitModelMcp.Core.Batch.CallFailureRecord>? Failures { get; set; }
    [DataMember(Name = "dialogs", EmitDefaultValue = false)] public List<RevitModelMcp.Core.Batch.BatchDialogRecord>? Dialogs { get; set; }
    [DataMember(Name = "tool", EmitDefaultValue = false)] internal ToolDefinition? Tool { get; set; }
    [DataMember(Name = "toolBinding", EmitDefaultValue = false)] public string? ToolBinding { get; set; }
    [DataMember(Name = "testsHash", EmitDefaultValue = false)] public string? TestsHash { get; set; }
    [DataMember(Name = "executionStarted", EmitDefaultValue = false)] public bool? ExecutionStarted { get; set; }
    [DataMember(Name = "invalid", EmitDefaultValue = false)] internal List<InvalidTool>? Invalid { get; set; }
    [DataMember(Name = "tools", EmitDefaultValue = false)] internal List<ToolDefinition>? Tools { get; set; }
    [DataMember(Name = "installedPacks", EmitDefaultValue = false)] internal RevitModelMcp.Core.Tools.InstalledPackSummary[]? InstalledPacks { get; set; }
    [DataMember(Name = "packMembership", EmitDefaultValue = false)] internal RevitModelMcp.Core.Tools.PackToolMembership[]? PackMembership { get; set; }
    [DataMember(Name = "currentIndex", EmitDefaultValue = false)] public int? CurrentIndex { get; set; }
    [DataMember(Name = "currentPath", EmitDefaultValue = false)] public string? CurrentPath { get; set; }
    [DataMember(Name = "cancelled", EmitDefaultValue = false)] public bool? Cancelled { get; set; }
    [DataMember(Name = "models", EmitDefaultValue = false)] public List<ProcessModelResult>? Models { get; set; }
    [DataMember(Name = "total", EmitDefaultValue = false)] public int? Total { get; set; }
    [DataMember(Name = "done", EmitDefaultValue = false)] public int? Done { get; set; }
    [DataMember(Name = "failed", EmitDefaultValue = false)] public object? Failed { get; set; }
    [DataMember(Name = "skippedCount", EmitDefaultValue = false)] public int? SkippedCount { get; set; }
    [DataMember(Name = "previewId", EmitDefaultValue = false)] internal string? PreviewId { get; set; }
    [DataMember(Name = "artifacts", EmitDefaultValue = false)] internal RevitModelMcp.Core.Tools.PackArtifact[]? Artifacts { get; set; }
    [DataMember(Name = "artifactError", EmitDefaultValue = false)] internal string? ArtifactError { get; set; }
    [DataMember(Name = "inputDigests", EmitDefaultValue = false)] internal PackRunInputDigest[]? InputDigests { get; set; }
    [DataMember(Name = "elementCounts", EmitDefaultValue = false)] internal Dictionary<string, int>? ElementCounts { get; set; }
    [IgnoreDataMember] public string? CodeError { get; set; }
    [IgnoreDataMember] public object? ReturnValue { get; set; }
    [DataMember(Name = "resultCompleteness", EmitDefaultValue = false)] public CodeResult? ResultCompleteness { get; set; }
    [DataMember(Name = "resultArtifact", EmitDefaultValue = false)] public string? ResultArtifact { get; set; }
    [DataMember(Name = "log", EmitDefaultValue = false)] public List<string>? Log { get; set; }
    [DataMember(Name = "logOmittedCount", EmitDefaultValue = false)] public int LogOmittedCount { get; set; }
    [DataMember(Name = "diagnostics", EmitDefaultValue = false)] public List<CodeDiagnostic>? Diagnostics { get; set; }
    [DataMember(Name = "documentReceipts", EmitDefaultValue = false)] public List<CodeDocumentReceipt>? DocumentReceipts { get; set; }
    [DataMember(Name = "exceptionType", EmitDefaultValue = false)] public string? ExceptionType { get; set; }
    [DataMember(Name = "stackTrace", EmitDefaultValue = false)] public List<string>? StackTrace { get; set; }
    [DataMember(Name = "title", EmitDefaultValue = false)] public string? Title { get; set; }
    [DataMember(Name = "isWorkshared", EmitDefaultValue = false)] public bool? IsWorkshared { get; set; }
    [DataMember(Name = "deleteImpact", EmitDefaultValue = false)] public DeleteImpactPreview? DeleteImpact { get; set; }
    [DataMember(Name = "isDetached", EmitDefaultValue = false)] public bool? IsDetached { get; set; }
    [DataMember(Name = "isCentral", EmitDefaultValue = false)] public bool? IsCentral { get; set; }
    [DataMember(Name = "openedAs", EmitDefaultValue = false)] public string? OpenedAs { get; set; }
    [DataMember(Name = "active", EmitDefaultValue = false)] public bool? Active { get; set; }
    [DataMember(Name = "worksetsOpen", EmitDefaultValue = false)] public List<string>? WorksetsOpen { get; set; }
    [DataMember(Name = "worksetPatternsUnmatched", EmitDefaultValue = false)] public List<string>? WorksetPatternsUnmatched { get; set; }
    [DataMember(Name = "audited", EmitDefaultValue = false)] public bool? Audited { get; set; }
    [DataMember(Name = "changed", EmitDefaultValue = false)] public bool? Changed { get; set; }
    [DataMember(Name = "viewOpened", EmitDefaultValue = false)] public bool? ViewOpened { get; set; }
    [DataMember(Name = "closedViews", EmitDefaultValue = false)] public List<string>? ClosedViews { get; set; }
    [DataMember(Name = "refusedViews", EmitDefaultValue = false)] public List<string>? RefusedViews { get; set; }
    [DataMember(Name = "saved", EmitDefaultValue = false)] public bool? Saved { get; set; }
    [DataMember(Name = "centralPath", EmitDefaultValue = false)] public string? CentralPath { get; set; }
    [DataMember(Name = "needsConfirmation", EmitDefaultValue = false)] public bool? NeedsConfirmation { get; set; }
    [DataMember(Name = "confirmationText", EmitDefaultValue = false)] public string? ConfirmationText { get; set; }
    [DataMember(Name = "confirmToken", EmitDefaultValue = false)] public string? ConfirmToken { get; set; }
    [DataMember(Name = "visibility", EmitDefaultValue = false)] public ViewVisibilityResult? Visibility { get; set; }
    [DataMember(Name = "linkRemoval", EmitDefaultValue = false)] public LinkRemovalResult? LinkRemoval { get; set; }
    [DataMember(Name = "path", EmitDefaultValue = false)] public string? Path { get; set; }
    [DataMember(Name = "folder", EmitDefaultValue = false)] public string? Folder { get; set; }
    [DataMember(Name = "files", EmitDefaultValue = false)] public List<ExportedFile>? Files { get; set; }
    [DataMember(Name = "targets", EmitDefaultValue = false)] public List<string>? Targets { get; set; }
    [DataMember(Name = "skipped", EmitDefaultValue = false)] public object? Skipped { get; set; }
    [DataMember(Name = "bytes", EmitDefaultValue = false)] public long? Bytes { get; set; }
    [DataMember(Name = "sha256", EmitDefaultValue = false)] public string? Sha256 { get; set; }
    [DataMember(Name = "elapsedMs", EmitDefaultValue = false)] public long? ElapsedMs { get; set; }
    [DataMember(Name = "scope", EmitDefaultValue = false)] public string? Scope { get; set; }
    [DataMember(Name = "view", EmitDefaultValue = false)] public NwcViewResult? View { get; set; }
    [DataMember(Name = "viewsTouched", EmitDefaultValue = false)] public List<string>? ViewsTouched { get; set; }
    [DataMember(Name = "elementsPerView", EmitDefaultValue = false)] public Dictionary<string, int>? ElementsPerView { get; set; }
    [DataMember(Name = "viewId", EmitDefaultValue = false)] public long? ViewId { get; set; }
    [DataMember(Name = "viewName", EmitDefaultValue = false)] public string? ViewName { get; set; }
    [DataMember(Name = "templateControlled", EmitDefaultValue = false)] public List<string>? TemplateControlled { get; set; }
    [DataMember(Name = "viewTemplate", EmitDefaultValue = false)] public string? ViewTemplate { get; set; }
    [DataMember(Name = "sheetId", EmitDefaultValue = false)] public long? SheetId { get; set; }
    [DataMember(Name = "sheetNumber", EmitDefaultValue = false)] public string? SheetNumber { get; set; }
    [DataMember(Name = "sheetName", EmitDefaultValue = false)] public string? SheetName { get; set; }
    [DataMember(Name = "viewportIds", EmitDefaultValue = false)] public List<long>? ViewportIds { get; set; }
    [DataMember(Name = "scheduleInstanceIds", EmitDefaultValue = false)] public List<long>? ScheduleInstanceIds { get; set; }
    [DataMember(Name = "fields", EmitDefaultValue = false)] public List<ScheduleFieldResult>? Fields { get; set; }
    [DataMember(Name = "filtersApplied", EmitDefaultValue = false)] public int? FiltersApplied { get; set; }
    [DataMember(Name = "sortApplied", EmitDefaultValue = false)] public int? SortApplied { get; set; }
    [DataMember(Name = "elementCount", EmitDefaultValue = false)] public int? ElementCount { get; set; }
    [DataMember(Name = "options", EmitDefaultValue = false)] public NwcOptionsResult? Options { get; set; }
    [DataMember(Name = "overwritten", EmitDefaultValue = false)] public bool? Overwritten { get; set; }
    [DataMember(Name = "exporterAvailable", EmitDefaultValue = false)] public bool? ExporterAvailable { get; set; }
    [DataMember(Name = "pathChecks", EmitDefaultValue = false)] public NwcPathChecks? PathChecks { get; set; }
    [DataMember(Name = "link", EmitDefaultValue = false)] public RevitModelMcp.Core.Models.LinkDatumLink? Link { get; set; }
    [DataMember(Name = "toleranceMm", EmitDefaultValue = false)] public double? ToleranceMm { get; set; }
    [DataMember(Name = "levelOffsetMm", EmitDefaultValue = false)] public double? LevelOffsetMm { get; set; }
    [DataMember(Name = "items", EmitDefaultValue = false)] public List<RevitModelMcp.Core.Models.LinkDatumItem>? Items { get; set; }
    [DataMember(Name = "datumSummary", EmitDefaultValue = false)] public RevitModelMcp.Core.Models.LinkDatumSummary? DatumSummary { get; set; }
    [DataMember(Name = "warning", EmitDefaultValue = false)] public string? Warning { get; set; }
    [DataMember(Name = "dryRun", EmitDefaultValue = false)] public bool? DryRun { get; set; }
    [DataMember(Name = "rolledBack", EmitDefaultValue = false)] public bool? RolledBack { get; set; }
    [DataMember(Name = "verification", EmitDefaultValue = false)] public ActionVerification? Verification { get; set; }
    [DataMember(Name = "steps", EmitDefaultValue = false)] public List<BatchStepResult>? Steps { get; set; }
    [DataMember(Name = "progress", EmitDefaultValue = false)] public BatchProgress? Progress { get; set; }

    [DataMember(Name = "undoName", EmitDefaultValue = false)] public string? UndoName { get; set; }
    [DataMember(Name = "committed", EmitDefaultValue = false)] public bool? Committed { get; set; }
    [DataMember(Name = "failedStep")] public int? FailedStep { get; set; }
    [DataMember(Name = "summary", EmitDefaultValue = false)] public string? Summary { get; set; }

    [DataMember(Name = "count", EmitDefaultValue = false)] public int? Count { get; set; }
    [DataMember(Name = "matchedCount", EmitDefaultValue = false)] public int? MatchedCount { get; set; }
    /// <summary>True when an update found elements, but none of them has the parameter.</summary>
    [IgnoreDataMember]
    public bool ParameterMissing => Count == 0 && MatchedCount > 0 && Skipped is SkippedByReason skipped && skipped.Missing.Count == MatchedCount;
    [DataMember(Name = "affectedTypeIds", EmitDefaultValue = false)] public List<long>? AffectedTypeIds { get; set; }
    [DataMember(Name = "outsideFilterCount", EmitDefaultValue = false)] public int? OutsideFilterCount { get; set; }
    [DataMember(Name = "id", EmitDefaultValue = false)] public long? Id { get; set; }
    [DataMember(Name = "category", EmitDefaultValue = false)] public string? Category { get; set; }
    [DataMember(Name = "instanceOffsetsMm", EmitDefaultValue = false)] public Dictionary<string, double?>? InstanceOffsetsMm { get; set; }
    [DataMember(Name = "level", EmitDefaultValue = false)] public string? Level { get; set; }
    [DataMember(Name = "lengthMm", EmitDefaultValue = false)] public double? LengthMm { get; set; }
    [DataMember(Name = "segmentIds", EmitDefaultValue = false)] public List<long>? SegmentIds { get; set; }
    [DataMember(Name = "fittingIds", EmitDefaultValue = false)] public List<long>? FittingIds { get; set; }
    [DataMember(Name = "unjoinedPairs", EmitDefaultValue = false)] public List<List<long>>? UnjoinedPairs { get; set; }
    [DataMember(Name = "oldValue", EmitDefaultValue = false)] public string? OldValue { get; set; }
    [DataMember(Name = "newValue", EmitDefaultValue = false)] public string? NewValue { get; set; }
    [DataMember(Name = "parameterScope", EmitDefaultValue = false)] public string? ParameterScope { get; set; }
    [DataMember(Name = "names", EmitDefaultValue = false)] public List<string>? Names { get; set; }
    [DataMember(Name = "typeMismatches", EmitDefaultValue = false)] public List<string>? TypeMismatches { get; set; }
    [DataMember(Name = "closestFamilies", EmitDefaultValue = false)] public List<string>? ClosestFamilies { get; set; }
    [DataMember(Name = "copies", EmitDefaultValue = false)] public List<List<long>>? Copies { get; set; }
    [DataMember(Name = "values", EmitDefaultValue = false)] public List<ParameterChange>? Values { get; set; }
    [DataMember(Name = "loaded", EmitDefaultValue = false)] public List<FamilyLoadResult>? Loaded { get; set; }
    [DataMember(Name = "placed", EmitDefaultValue = false)] public int? Placed { get; set; }
    [DataMember(Name = "createdElementIds", EmitDefaultValue = false)] public List<long>? CreatedElementIds { get; set; }
    [DataMember(Name = "perTypeCounts", EmitDefaultValue = false)] public Dictionary<string, int>? PerTypeCounts { get; set; }
    [DataMember(Name = "layers", EmitDefaultValue = false)] public List<CadLayerResult>? CadLayers { get; set; }
    [DataMember(Name = "extentsMm", EmitDefaultValue = false)] public List<List<double>>? ExtentsMm { get; set; }
    [DataMember(Name = "walls", EmitDefaultValue = false)] public List<CadWallResult>? Walls { get; set; }
    [DataMember(Name = "mergedSegments", EmitDefaultValue = false)] public int? MergedSegments { get; set; }
    [DataMember(Name = "joinedEnds", EmitDefaultValue = false)] public int? JoinedEnds { get; set; }
    [DataMember(Name = "unjoinedEnds", EmitDefaultValue = false)] public int? UnjoinedEnds { get; set; }
    [DataMember(Name = "unjoinedReasons", EmitDefaultValue = false)] public Dictionary<string, int>? UnjoinedReasons { get; set; }
    [DataMember(Name = "unpairedLines", EmitDefaultValue = false)] public int? UnpairedLines { get; set; }
    [DataMember(Name = "skippedShortSegments", EmitDefaultValue = false)] public int? SkippedShortSegments { get; set; }
    [DataMember(Name = "compilationHash", EmitDefaultValue = false)] public string? CompilationHash { get; set; }
    [DataMember(Name = "scriptWarnings", EmitDefaultValue = false)] public List<ScriptWarning>? ScriptWarnings { get; set; }
    [DataMember(Name = "profile", EmitDefaultValue = false)] public ScriptProfileData? Profile { get; set; }
    [DataMember(Name = "blastRadius", EmitDefaultValue = false)] public BlastRadiusSummary? BlastRadius { get; set; }
    public void PublishBatchProgress(int total, string current, Action<string>? delivery)
    {
        Progress = new BatchProgress
        {
            Steps = new BatchStepProgress { Completed = Steps?.Count ?? 0, Total = total, Current = current }
        };
        delivery?.Invoke(CommandResponseJsonSerializer.Serialize(
            CommandResponse<BatchProgressData>.PartialResult(
                "batch", new BatchProgressData { Progress = Progress }, "Command accepted and running.", 0)));
    }

    [DataContract]
    private sealed record BatchProgressData
    {
        [DataMember(Name = "progress")] public BatchProgress Progress { get; init; } = new();
    }

}

[DataContract]
public sealed class CadLayerResult
{
    [DataMember(Name = "name")] public string Name { get; set; } = "";
    [DataMember(Name = "lineCount")] public int LineCount { get; set; }
}

[DataContract]
public sealed class CadWallResult
{
    [DataMember(Name = "id", EmitDefaultValue = false)] public long? Id { get; set; }
    [DataMember(Name = "type")] public string Type { get; set; } = "";
    [DataMember(Name = "thicknessMm")] public double ThicknessMm { get; set; }
    [DataMember(Name = "typeMismatchMm")] public double TypeMismatchMm { get; set; }
    [DataMember(Name = "lengthMm")] public double LengthMm { get; set; }
    [DataMember(Name = "startMm")] public List<double> StartMm { get; set; } = [];
    [DataMember(Name = "endMm")] public List<double> EndMm { get; set; } = [];
}

[DataContract]
public sealed class ParameterChange
{
    [DataMember(Name = "id")] public long Id { get; set; }
    [DataMember(Name = "oldValue")] public string? OldValue { get; set; }
    [DataMember(Name = "newValue")] public string? NewValue { get; set; }
}

[DataContract]
public sealed class ExportedFile
{
    [DataMember(Name = "name")] public string Name { get; set; } = string.Empty;
    [DataMember(Name = "sizeBytes")] public long SizeBytes { get; set; }
}

[DataContract]
public sealed class FamilyLoadResult
{
    [DataMember(Name = "family")] public string Family { get; set; } = string.Empty;
    [DataMember(Name = "status")] public string Status { get; set; } = string.Empty;
    [DataMember(Name = "types")] public List<string> Types { get; set; } = [];

    public static string StatusFor(string familyName, bool wasLoaded, bool loadSucceeded)
    {
        if (!loadSucceeded && !wasLoaded) throw new InvalidOperationException($"Could not load family '{familyName}'.");
        if (!loadSucceeded) return "unchanged";
        return wasLoaded ? "reloaded" : "loaded";
    }
}

[DataContract]
public sealed class PlacementFailure
{
    [DataMember(Name = "index")] public int Index { get; set; }
    [DataMember(Name = "reason")] public string Reason { get; set; } = string.Empty;
}


public readonly record struct CadPlanPoint(double X, double Y)
{
    public static CadPlanPoint operator +(CadPlanPoint left, CadPlanPoint right) => new(left.X + right.X, left.Y + right.Y);
    public static CadPlanPoint operator -(CadPlanPoint left, CadPlanPoint right) => new(left.X - right.X, left.Y - right.Y);
    public static CadPlanPoint operator *(CadPlanPoint point, double scale) => new(point.X * scale, point.Y * scale);
    public double Length => Math.Sqrt(X * X + Y * Y);
    public double Dot(CadPlanPoint other) => X * other.X + Y * other.Y;
    public double Cross(CadPlanPoint other) => X * other.Y - Y * other.X;
}

public sealed record CadPlanSegment(CadPlanPoint Start, CadPlanPoint End, string Layer)
{
    public double Length => (End - Start).Length;
    public CadPlanPoint Direction => (End - Start) * (1 / Length);
}

public sealed record CadWallPlan(CadPlanPoint Start, CadPlanPoint End, double ThicknessMm);
public sealed record CadWallPlanningResult(List<CadWallPlan> Walls, int UnpairedLines, int MergedSegments, int SkippedShortSegments);

public static class CadWallPlanner
{
    public static CadWallPlanningResult Build(IEnumerable<CadPlanSegment> source, double minThicknessMm,
        double maxThicknessMm, double minLengthMm, double maxGapMm, bool join)
    {
        var segments = source.Where(segment => segment.Length > 1e-6).ToList();
        var mergedSegments = 0;
        var angleTolerance = Math.Cos(Math.PI / 360);
        for (var first = 0; first < segments.Count; first++)
        {
            for (var second = first + 1; second < segments.Count; second++)
            {
                var left = segments[first];
                var right = segments[second];
                var direction = left.Direction;
                if (!string.Equals(left.Layer, right.Layer, StringComparison.OrdinalIgnoreCase) ||
                    Math.Abs(direction.Dot(right.Direction)) < angleTolerance ||
                    Math.Abs(direction.Cross(right.Start - left.Start)) > 5 ||
                    Math.Abs(direction.Cross(right.End - left.Start)) > 5) continue;
                var start = Math.Min(direction.Dot(right.Start - left.Start), direction.Dot(right.End - left.Start));
                var end = Math.Max(direction.Dot(right.Start - left.Start), direction.Dot(right.End - left.Start));
                if (Math.Max(0, Math.Max(start - left.Length, -end)) > maxGapMm) continue;
                segments[first] = left with
                {
                    Start = left.Start + direction * Math.Min(0, start),
                    End = left.Start + direction * Math.Max(left.Length, end)
                };
                segments.RemoveAt(second);
                mergedSegments++;
                second = first;
            }
        }
        var skippedShort = segments.Count(segment => segment.Length < minLengthMm);
        segments = segments.Where(segment => segment.Length >= minLengthMm).ToList();
        var remaining = segments.Select(segment => new List<(double Start, double End)> { (0, segment.Length) }).ToList();
        var paired = new HashSet<int>();
        var walls = new List<CadWallPlan>();
        while (true)
        {
            (int First, int Second, double Start, double End, double Thickness)? best = null;
            for (var first = 0; first < segments.Count; first++)
                for (var second = first + 1; second < segments.Count; second++)
                {
                    var left = segments[first];
                    var right = segments[second];
                    var direction = left.Direction;
                    var alignment = direction.Dot(right.Direction);
                    if (Math.Abs(alignment) < angleTolerance) continue;
                    var offset = right.Start - left.Start;
                    var thickness = Math.Abs(direction.Cross(offset));
                    if (thickness < minThicknessMm || thickness > maxThicknessMm) continue;
                    var origin = direction.Dot(offset);
                    foreach (var leftInterval in remaining[first])
                        foreach (var rightInterval in remaining[second])
                        {
                            var rightStart = origin + alignment * rightInterval.Start;
                            var rightEnd = origin + alignment * rightInterval.End;
                            var start = Math.Max(leftInterval.Start, Math.Min(rightStart, rightEnd));
                            var end = Math.Min(leftInterval.End, Math.Max(rightStart, rightEnd));
                            if (end - start < minLengthMm || best is not null && end - start <= best.Value.End - best.Value.Start) continue;
                            best = (first, second, start, end, thickness);
                        }
                }
            if (best is null) break;
            var pair = best.Value;
            var firstSegment = segments[pair.First];
            var secondSegment = segments[pair.Second];
            var firstDirection = firstSegment.Direction;
            var normalOffset = secondSegment.Start - firstSegment.Start -
                firstDirection * firstDirection.Dot(secondSegment.Start - firstSegment.Start);
            walls.Add(new CadWallPlan(firstSegment.Start + firstDirection * pair.Start + normalOffset * 0.5,
                firstSegment.Start + firstDirection * pair.End + normalOffset * 0.5, pair.Thickness));
            Consume(pair.First, pair.Start, pair.End);
            var secondStart = secondSegment.Direction.Dot(firstSegment.Start + firstDirection * pair.Start - secondSegment.Start);
            var secondEnd = secondSegment.Direction.Dot(firstSegment.Start + firstDirection * pair.End - secondSegment.Start);
            Consume(pair.Second, Math.Min(secondStart, secondEnd), Math.Max(secondStart, secondEnd));
            paired.Add(pair.First);
            paired.Add(pair.Second);
        }
        if (join) SnapJunctions(walls, maxThicknessMm);
        return new CadWallPlanningResult(walls, segments.Count - paired.Count, mergedSegments, skippedShort);

        void Consume(int index, double start, double end)
        {
            var intervals = new List<(double Start, double End)>();
            foreach (var interval in remaining[index])
            {
                if (end <= interval.Start || start >= interval.End) intervals.Add(interval);
                else
                {
                    if (start - interval.Start >= minLengthMm) intervals.Add((interval.Start, start));
                    if (interval.End - end >= minLengthMm) intervals.Add((end, interval.End));
                }
            }
            remaining[index] = intervals;
        }
    }

    private static void SnapJunctions(List<CadWallPlan> walls, double tolerance)
    {
        for (var first = 0; first < walls.Count; first++)
            for (var second = first + 1; second < walls.Count; second++)
            {
                var left = walls[first];
                var right = walls[second];
                var leftVector = left.End - left.Start;
                var rightVector = right.End - right.Start;
                var denominator = leftVector.Cross(rightVector);
                if (Math.Abs(denominator) < 1e-6) continue;
                var offset = right.Start - left.Start;
                var leftDistance = offset.Cross(rightVector) / denominator;
                var rightDistance = offset.Cross(leftVector) / denominator;
                if (leftDistance < -tolerance / leftVector.Length || leftDistance > 1 + tolerance / leftVector.Length ||
                    rightDistance < -tolerance / rightVector.Length || rightDistance > 1 + tolerance / rightVector.Length) continue;
                var intersection = left.Start + leftVector * leftDistance;
                walls[first] = Snap(left, intersection);
                walls[second] = Snap(right, intersection);
            }

        CadWallPlan Snap(CadWallPlan wall, CadPlanPoint intersection)
        {
            var startDistance = (wall.Start - intersection).Length;
            var endDistance = (wall.End - intersection).Length;
            if (startDistance <= tolerance && startDistance <= endDistance) return wall with { Start = intersection };
            if (endDistance <= tolerance) return wall with { End = intersection };
            return wall;
        }
    }
}

public static class MepRunConnection
{
    public const double MaximumDistanceMm = 50;

    public static void ValidateTarget(long targetId, bool hasConnectorManager)
    {
        if (!hasConnectorManager) throw new ArgumentException($"Element {targetId} has no MEP connectors.");
    }

    public static string? UnavailableReason(long targetId, int connectorCount, int compatibleCount,
        int freeCompatibleCount, double nearestDistanceMm)
    {
        if (connectorCount == 0) return $"connect_to {targetId} has no MEP connectors.";
        if (compatibleCount == 0) return $"connect_to {targetId} has no connector in the run's domain.";
        if (freeCompatibleCount == 0) return $"connect_to {targetId} has no free connector in the run's domain.";
        if (double.IsNaN(nearestDistanceMm) || double.IsInfinity(nearestDistanceMm) || nearestDistanceMm > MaximumDistanceMm)
            return $"connect_to {targetId} has no free connector within {MaximumDistanceMm} mm of the run start.";
        return null;
    }

    public static void ReportFailure(ActionResultData result, long segmentId, long targetId, string reason)
    {
        (result.UnjoinedPairs ??= []).Add([segmentId, targetId]);
        var reasons = result.UnjoinedReasons ??= [];
        reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
    }

    public static string RejectedReason(long targetId, string detail) =>
        $"connect_to {targetId} could not be joined: {detail}";
}

public static class MepRunSizing
{
    public static string DiameterParameter(string kind) => kind switch
    {
        "pipe" => "RBS_PIPE_DIAMETER_PARAM",
        "conduit" => "RBS_CONDUIT_DIAMETER_PARAM",
        "duct" => "RBS_CURVE_DIAMETER_PARAM",
        _ => throw new ArgumentException("Diameter requires pipe, conduit or round duct.", nameof(kind))
    };

    public static double ResolvePipeDiameter(double requestedMm, IEnumerable<double> availableSizesMm)
    {
        var sizes = availableSizesMm.Distinct().OrderBy(size => size).ToList();
        var match = sizes.FindIndex(size => Math.Abs(size - requestedMm) <= 0.01);
        if (match >= 0) return sizes[match];
        throw new ArgumentException(PipeSizeError(requestedMm, sizes));
    }

    public static string PipeSizeError(double requestedMm, IEnumerable<double> availableSizesMm)
    {
        var sizes = string.Join(", ", availableSizesMm.Distinct().OrderBy(size => size)
            .Select(size => size.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)));
        return $"Cannot set pipe diameter {requestedMm.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} mm. " +
            $"Available pipe segment sizes (mm): {(sizes.Length == 0 ? "none" : sizes)}.";
    }
}

[DataContract]
public sealed class BatchProgress
{
    [DataMember(Name = "steps")] public BatchStepProgress Steps { get; set; } = new();
}

[DataContract]
public sealed class BatchStepProgress
{
    [DataMember(Name = "completed")] public int Completed { get; set; }
    [DataMember(Name = "total")] public int Total { get; set; }
    [DataMember(Name = "current")] public string Current { get; set; } = string.Empty;
}
