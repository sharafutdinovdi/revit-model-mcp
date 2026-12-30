using System.Reflection;
using System.Runtime.ExceptionServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI.Events;
using Nice3point.TUnit.Revit;
using Nice3point.TUnit.Revit.Executors;
using RevitModelMcp.Core.Activity;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using TUnit.Core.Executors;

namespace RevitModelMcp.Addin.Tests;

public sealed class RevitTests : RevitApiUiTest
{
    private static readonly string SessionDirectory = Path.Combine(Path.GetTempPath(), "rmm-addin-tests", "session");
    private static readonly string SessionModel = Path.Combine(SessionDirectory, "rmm-session.rvt");
    private static string? _sessionFailure = "The class setup did not run.";
    private static Autodesk.Revit.ApplicationServices.Application Application => UiApplication.Application;
    private Document? _document;
    private string? _directory;
    private Document Model => _document ?? throw new InvalidOperationException("The model is not open.");
    private static Assembly Addin => typeof(RevitModelMcp.Application).Assembly;
    private static string SourceModel => Environment.GetEnvironmentVariable("RMM_TEST_MODEL")
        ?? @"C:\Projects\rmm-test\2027\Snowdon Towers Sample Architectural.rvt";

    // Revit cannot close its active document through the API, so tests that activate another document need a saved one to return to.
    // The copy stays open until Revit closes; the next run replaces it.
    [Before(Class)]
    [HookExecutor<RevitUiThreadExecutor>]
    public static void ActivateSessionModel()
    {
        try
        {
            if (Directory.Exists(SessionDirectory)) Directory.Delete(SessionDirectory, true);
            Directory.CreateDirectory(SessionDirectory);
            var copy = Path.Combine(SessionDirectory, "source.rvt");
            File.Copy(SourceModel, copy);
            File.SetAttributes(copy, FileAttributes.Normal);
            using var options = new OpenOptions();
            // A model without worksets opens later without questions about a copied central model.
            if (BasicFileInfo.Extract(copy).IsWorkshared)
                options.DetachFromCentralOption = DetachFromCentralOption.DetachAndDiscardWorksets;
            AnswerDialogs(() =>
            {
                var document = Application.OpenDocumentFile(ModelPathUtils.ConvertUserVisiblePathToModelPath(copy), options);
                try { document.SaveAs(SessionModel); }
                finally { document.Close(false); }
                return UiApplication.OpenAndActivateDocument(SessionModel);
            });
            _sessionFailure = null;
        }
        catch (Exception exception)
        {
            // Only the tests that need an active document fail; they repeat this message.
            _sessionFailure = $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    // A dialog would stop Revit until a person answers it. A failure names every dialog that appeared.
    private static T AnswerDialogs<T>(Func<T> open)
    {
        var dialogs = new List<string>();
        void Answer(object? sender, DialogBoxShowingEventArgs arguments)
        {
            dialogs.Add(arguments.DialogId);
            // The copy has no links next to it. Ignore them; cancel any other question.
            if (arguments.DialogId == "TaskDialog_Unresolved_References" && arguments.OverrideResult((int)Autodesk.Revit.UI.TaskDialogResult.CommandLink2)) return;
            arguments.OverrideResult((int)Autodesk.Revit.UI.TaskDialogResult.Cancel);
        }
        UiApplication.DialogBoxShowing += Answer;
        try { return open(); }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"{exception.Message} Dialogs shown: {(dialogs.Count == 0 ? "none" : string.Join(", ", dialogs))}.", exception);
        }
        finally { UiApplication.DialogBoxShowing -= Answer; }
    }

    private static Document RequireSessionModel()
    {
        if (_sessionFailure is not null)
            throw new InvalidOperationException($"Could not open a saved copy of '{SourceModel}' as the active document. {_sessionFailure}");
        var active = UiApplication.ActiveUIDocument?.Document;
        if (active is null || !File.Exists(active.PathName))
            throw new InvalidOperationException($"The active document is '{active?.Title ?? "none"}', but a saved document is needed to return to.");
        return active;
    }

    [Before(Test)]
    public void OpenModel()
    {
        var source = SourceModel;
        if (!File.Exists(source)) Skip.Test($"Set RMM_TEST_MODEL to an existing Revit model: {source}");
        _directory = Path.Combine(Path.GetTempPath(), "rmm-addin-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var copy = Path.Combine(_directory, Path.GetFileName(source));
        File.Copy(source, copy);
        File.SetAttributes(copy, FileAttributes.Normal);
        using var options = new OpenOptions();
        options.DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets;
        options.SetOpenWorksetsConfiguration(new WorksetConfiguration(WorksetConfigurationOption.OpenAllWorksets));
        _document = AnswerDialogs(() => Application.OpenDocumentFile(ModelPathUtils.ConvertUserVisiblePathToModelPath(copy), options));
        SkippedReadDiagnostics.Current = new SkippedReadDiagnostics();
    }

    [After(Test)]
    public void CloseModel()
    {
        SkippedReadDiagnostics.Current = null;
        // An open model keeps its file busy, so a failed close is reported and the folder stays.
        if (_document is not null) CloseDocument(_document);
        if (_directory is not null) DeleteDirectory(_directory);
    }

    // Revit refuses to close a model while it calculates color fills in the background, and then makes this model active.
    // The API cannot close the active model, so the session model becomes active first.
    private static void CloseDocument(Document document)
    {
        const int attempts = 60;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                AnswerDialogs(() =>
                {
                    if (document.Equals(UiApplication.ActiveUIDocument?.Document)) UiApplication.OpenAndActivateDocument(SessionModel);
                    return document.Close(false) ? true : throw new InvalidOperationException("Revit did not close the test model.");
                });
                return;
            }
            // AnswerDialogs adds the names of the dialogs and keeps the first exception inside.
            catch (InvalidOperationException exception) when (attempt < attempts &&
                exception.InnerException is InvalidOperationException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                Thread.Sleep(500);
            }
        }
    }

    // Revit can hold a model file for a short time after Document.Close.
    private static void DeleteDirectory(string directory)
    {
        for (var attempt = 1; Directory.Exists(directory); attempt++)
        {
            try
            {
                Directory.Delete(directory, true);
                return;
            }
            catch (Exception exception) when (attempt < 20 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ShowFarWallFromScheduleCompletesWithinThirtySecondsAsync(bool planAlreadyOpen, bool wallOutsideCrop)
    {
        var original = RequireSessionModel();
        var template = Environment.GetEnvironmentVariable("RMM_TEST_PROJECT_TEMPLATE")
            ?? Application.DefaultProjectTemplate;
        if (!File.Exists(template)) Skip.Test("Set RMM_TEST_PROJECT_TEMPLATE to an existing project template.");
        Document? shownDocument = null;
        try
        {
            RevitModelMcp.Control.DocumentActions.Execute(UiApplication, "new-document", new ActionJobContract
            {
                Kind = "project",
                Template = template,
                SaveAs = Path.Combine(_directory!, "show-wall.rvt"),
                Activate = true
            });
            var uiDocument = UiApplication.ActiveUIDocument
                ?? throw new InvalidOperationException("The regression document was not activated.");
            shownDocument = uiDocument.Document;
            ViewPlan plan;
            ViewSchedule schedule;
            View3D fallback;
            Wall wall;
            using (var transaction = new Transaction(shownDocument, "Create show regression model"))
            {
                transaction.Start();
                var level = Level.Create(shownDocument, 0);
                var planType = new FilteredElementCollector(shownDocument).OfClass(typeof(ViewFamilyType))
                    .Cast<ViewFamilyType>().First(type => type.ViewFamily == ViewFamily.FloorPlan);
                plan = ViewPlan.Create(shownDocument, planType.Id, level.Id);
                plan.CropBoxActive = wallOutsideCrop;
                if (wallOutsideCrop)
                {
                    using var crop = plan.CropBox;
                    crop.Min = new XYZ(-100, -100, crop.Min.Z);
                    crop.Max = new XYZ(100, 100, crop.Max.Z);
                    plan.CropBox = crop;
                }
                var threeDimensionalType = new FilteredElementCollector(shownDocument).OfClass(typeof(ViewFamilyType))
                    .Cast<ViewFamilyType>().First(type => type.ViewFamily == ViewFamily.ThreeDimensional);
                fallback = View3D.CreateIsometric(shownDocument, threeDimensionalType.Id);
                fallback.ViewTemplateId = ElementId.InvalidElementId;
                fallback.IsSectionBoxActive = false;
                wall = Wall.Create(shownDocument,
                    Line.CreateBound(new XYZ(3000, 3000, 0), new XYZ(3030, 3000, 0)), level.Id, false);
                schedule = ViewSchedule.CreateSchedule(shownDocument, new ElementId(BuiltInCategory.OST_Walls));
                transaction.Commit();
            }
            if (planAlreadyOpen) uiDocument.ActiveView = plan;
            uiDocument.ActiveView = schedule;
            var viewCount = new FilteredElementCollector(shownDocument).OfClass(typeof(View)).GetElementCount();
            var failures = Activator.CreateInstance(Type("Control.ActionCommandExecutor+ActionFailures"), true);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var result = Invoke<ActionResultData>(Type("Control.ActionCommandExecutor"), null, "ExecuteStep",
                shownDocument, uiDocument, "show", new ActionJobContract { ElementIds = [Id(wall.Id)], Select = true },
                failures, "RMM tests", false, true);
            await Assert.That(stopwatch.Elapsed < TimeSpan.FromSeconds(30)).IsTrue();
            await Assert.That(result.ElapsedMs.HasValue).IsTrue();
            var target = uiDocument.ActiveView;
            await Assert.That(wallOutsideCrop ? target is View3D : target.Id == plan.Id).IsTrue();
            await Assert.That(uiDocument.Selection.GetElementIds().Contains(wall.Id)).IsTrue();
            await Assert.That(new FilteredElementCollector(shownDocument).OfClass(typeof(View)).GetElementCount()).IsEqualTo(viewCount);
            await Assert.That(fallback.IsSectionBoxActive).IsFalse();
            var zoom = uiDocument.GetOpenUIViews().Single(view => view.ViewId == target.Id).GetZoomCorners();
            var bounds = wall.get_BoundingBox(target);
            var center = bounds.Transform.OfPoint((bounds.Min + bounds.Max) / 2);
            var offset = (zoom[0] + zoom[1]) / 2 - center;
            await Assert.That(Math.Abs(offset.DotProduct(target.RightDirection)) < 1).IsTrue();
            await Assert.That(Math.Abs(offset.DotProduct(target.UpDirection)) < 1).IsTrue();
        }
        finally
        {
            if (shownDocument is { IsValidObject: true })
            {
                UiApplication.OpenAndActivateDocument(original.PathName);
                shownDocument.Close(false);
            }
        }
    }

    [Test]
    public async Task CatalogLimitAndNameFilterAsync()
    {
        var result = Read<CatalogData>("CatalogReader", "Read", Model, "categories", null, 1);
        await Assert.That(result.Total > 1).IsTrue();
        await Assert.That(result.Items.Count).IsEqualTo(1);
        await Assert.That(result.HasMore).IsTrue();
        var filtered = Read<CatalogData>("CatalogReader", "Read", Model, "categories", result.Items[0].Name, 100);
        await Assert.That(filtered.Items.All(item => item.Name.Contains(result.Items[0].Name))).IsTrue();
    }

    [Test]
    public async Task AggregateMatchesCollectorAsync()
    {
        var result = Read<AggregateElementsData>("ElementQueryReader", "ReadAggregate", Model,
            Parse("""{"command":"aggregate-elements","categories":["OST_Walls"],"groupBy":["type"]}"""));
        await Assert.That(result.MatchedElements).IsEqualTo(WallElements().Count);
        await Assert.That(result.Groups.Sum(group => group.Count)).IsEqualTo(result.MatchedElements);
    }

    [Test]
    public async Task QueryPagesHaveNoOverlapAsync()
    {
        var first = Query(0, 2);
        var second = Query(2, 2);
        await Assert.That(first.Total).IsEqualTo(WallElements().Count);
        await Assert.That(first.Elements.Count).IsEqualTo(2);
        await Assert.That(second.Elements.Count).IsEqualTo(2);
        await Assert.That(first.HasMore).IsTrue();
        await Assert.That(first.Elements.Select(item => item.Id).Intersect(second.Elements.Select(item => item.Id)).Any()).IsFalse();
        await Assert.That(first.Elements.Last().Id < second.Elements.First().Id).IsTrue();
    }

    [Test]
    public async Task QueryPastEndIsEmptyAsync()
    {
        var result = Query(WallElements().Count, 2);
        await Assert.That(result.Elements.Count).IsEqualTo(0);
        await Assert.That(result.HasMore).IsFalse();
    }

    [Test]
    public async Task QueryParameterFilterMatchesApiAsync()
    {
        var parameter = WallElements()[0].get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
        var parameterName = parameter.Definition.Name;
        var job = ControlJobParseResult.FromContract(new ControlJobContract
        {
            Command = "query-elements",
            Categories = ["OST_Walls"],
            Limit = 10000,
            ParameterFilters = [new ParameterFilterContract
            {
                Parameter = parameterName,
                Operator = "empty"
            }]
        });
        if (job.Error is not null) throw new ArgumentException(job.Error);
        var result = Read<QueryElementsData>("ElementQueryReader", "ReadQuery", Model, job);
        var expected = WallElements().Count(wall =>
        {
            var comments = wall.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            return comments is not null && (!comments.HasValue || string.IsNullOrWhiteSpace(comments.AsString()));
        });
        await Assert.That(result.Total).IsEqualTo(expected);
    }

    [Test]
    public async Task MissingElementReportsSkippedReadAsync()
    {
        SkippedReadDiagnostics.Current = new SkippedReadDiagnostics();
        var missing = Read<Element?>("ElementQueryReader", "ReadElement", Model, ElementId.InvalidElementId);
        await Assert.That(missing is null).IsTrue();
        await Assert.That(SkippedReadDiagnostics.Current!.Items.Count).IsEqualTo(1);
        await Assert.That(SkippedReadDiagnostics.Current.Items[0].Reason).IsEqualTo("Element is unavailable.");
        var result = Query(0, 2);
        await Assert.That(result.Elements.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ElementDetailsMatchInstanceAndTypeAsync()
    {
        var wall = WallElements()[0];
        var reader = Activator.CreateInstance(Type("Capture.ViewElementReader"), Model, new HashSet<long>());
        var details = Invoke<ElementDetailsData>(Type("Capture.ViewElementReader"), reader, "ReadDetails", wall);
        await Assert.That(details.Element.Id).IsEqualTo(Id(wall.Id));
        await Assert.That(details.TypeElement!.Id).IsEqualTo(Id(wall.GetTypeId()));
        await Assert.That(details.Parameters.Count > 0).IsTrue();
    }

    [Test]
    public async Task WarningGroupsMatchApiAsync()
    {
        var result = Read<ModelWarningsData>("ModelWarningReader", "Read", Model, null, true);
        await Assert.That(result.TotalWarnings).IsEqualTo(Model.GetWarnings().Count);
        await Assert.That(result.Groups.Sum(group => group.Count)).IsEqualTo(result.TotalWarnings);
        await Assert.That(result.Groups.All(group => group.Elements is not null)).IsTrue();
    }

    [Test]
    public async Task HealthCountsMatchApiAsync()
    {
        var health = Read<ModelHealthData>("ModelHealthReader", "Read", Model, new ControlJobContract(), true);
        var counts = health.Counts;
        await Assert.That(health.RevitVersion).IsEqualTo(Application.VersionNumber);
        await Assert.That(counts["elements"]).IsEqualTo((int?)new FilteredElementCollector(Model).WhereElementIsNotElementType().GetElementCount());
        await Assert.That(counts["warnings"]).IsEqualTo((int?)Model.GetWarnings().Count);
        await Assert.That(counts["levels"]).IsEqualTo((int?)new FilteredElementCollector(Model).OfClass(typeof(Level)).GetElementCount());
    }

    [Test]
    public async Task FillCheckAccountsForEveryWallAsync()
    {
        var result = Read<ParameterFillData>("ParameterFillReader", "Read", Model, new ControlJobContract
        {
            Categories = ["OST_Walls"],
            Parameters = [WallElements()[0].get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS).Definition.Name],
            SampleLimit = 2
        });
        var item = result.Parameters.Single();
        await Assert.That(item.Filled + item.Empty + item.Missing).IsEqualTo(WallElements().Count);
        await Assert.That(item.EmptySampleIds.Count <= 2 && item.MissingSampleIds.Count <= 2).IsTrue();
    }

    [Test]
    [Arguments("summary")]
    [Arguments("full")]
    public async Task FamilyAuditDetailAsync(string detail)
    {
        var family = new FilteredElementCollector(Model).OfClass(typeof(Family)).Cast<Family>()
            .First(item => item.IsEditable && !item.IsInPlace);
        object?[] arguments = [UiApplication, Model, new List<string> { family.Name }, detail, (Func<bool>)(() => false), false];
        var result = Read<FamilyAuditData>("FamilyAuditReader", "Read", arguments);
        await Assert.That((bool)arguments[5]!).IsFalse();
        var audited = result.Families.Single();
        await Assert.That(audited.Status).IsEqualTo("audited");
        await Assert.That(audited.Name).IsEqualTo(family.Name);
        await Assert.That(detail == "full" ? audited.Parameters is not null : audited.Parameters is null && audited.ParameterCount.HasValue).IsTrue();
    }

    [Test]
    public async Task ApiLookupUsesInstalledRevitAssemblyAsync()
    {
        var result = ApiLookup.Lookup([typeof(Document).Assembly], new ApiLookupRequest("Autodesk.Revit.DB.Document", "type"), assembly =>
        {
            var path = Path.ChangeExtension(assembly.Location, ".xml");
            return File.Exists(path) ? path : null;
        });
        await Assert.That(result.Types.Single().FullName).IsEqualTo("Autodesk.Revit.DB.Document");
        await Assert.That(result.AssemblyVersions.Single().Version).IsEqualTo(typeof(Document).Assembly.GetName().Version!.ToString());
    }

    [Test]
    public async Task ListViewsMatchesNonTemplateViewsAsync()
    {
        var result = Read<ViewListData>("ReadCommandReader", "ReadViews", Model, null, null, null);
        var expected = new FilteredElementCollector(Model).OfClass(typeof(View)).Cast<View>().Count(view => !view.IsTemplate);
        await Assert.That(result.Views.Count).IsEqualTo(expected);
        await Assert.That(result.Processed).IsEqualTo(result.Total);
    }

    [Test]
    public async Task ReadersRecoverAfterAnotherDocumentClosesAsync()
    {
        var before = Query(0, 2);
        using (var other = Application.NewProjectDocument(UnitSystem.Metric))
        {
            var empty = Read<CatalogData>("CatalogReader", "Read", other, "levels", null, 100);
            await Assert.That(empty.Items.Count <= empty.Total).IsTrue();
            other.Close(false);
        }
        var after = Query(0, 2);
        await Assert.That(after.Elements.Select(item => item.Id).SequenceEqual(before.Elements.Select(item => item.Id))).IsTrue();
    }

    [Test]
    public async Task ClosedFamilyDocumentsDoNotPoisonDocumentIdentityAsync()
    {
        var template = Environment.GetEnvironmentVariable("RMM_TEST_PROJECT_TEMPLATE")
            ?? Application.DefaultProjectTemplate;
        if (!File.Exists(template)) Skip.Test("Set RMM_TEST_PROJECT_TEMPLATE to an existing project template.");
        var families = new FilteredElementCollector(Model).OfClass(typeof(Family)).Cast<Family>()
            .Where(family => family.IsEditable && !family.IsInPlace).Take(2).ToList();
        if (families.Count < 2) Skip.Test("The model needs two editable families.");
        var opened = new List<Document>();
        var closedIds = new List<string>();
        var survivorId = RevitModelMcp.Capture.ReadCommandReader.DocumentId(Model);
        var discovery = new RevitModelMcp.Application();
        var path = Path.Combine(_directory!, "after-family-close.rvt");
        Document? created = null;
        try
        {
            foreach (var family in families)
            {
                var document = Model.EditFamily(family);
                opened.Add(document);
                closedIds.Add(RevitModelMcp.Capture.ReadCommandReader.DocumentId(document));
            }
            foreach (var document in opened)
                await Assert.That(document.Close(false)).IsTrue();

            var documents = Invoke<IReadOnlyList<InstanceDocument>>(typeof(RevitModelMcp.Application),
                discovery, "ReadDocuments", (object?)null);
            await Assert.That(documents.Any(document => document.DocumentId == survivorId)).IsTrue();
            await Assert.That(documents.Any(document => closedIds.Contains(document.DocumentId!))).IsFalse();
            var listed = RevitModelMcp.Control.DocumentActions.List(UiApplication, false);
            await Assert.That(listed.Count).IsEqualTo(Application.Documents.Cast<Document>().Count(document => !document.IsLinked));

            var result = RevitModelMcp.Control.DocumentActions.Execute(UiApplication, "new-document", new ActionJobContract
            {
                Kind = "project",
                Template = template,
                SaveAs = path,
                Activate = false
            });
            created = Application.Documents.Cast<Document>().Single(document => document.PathName == path);
            await Assert.That(result.Path).IsEqualTo(path);
            await Assert.That(result.Saved).IsTrue();
            await Assert.That(File.Exists(path)).IsTrue();
            documents = Invoke<IReadOnlyList<InstanceDocument>>(typeof(RevitModelMcp.Application),
                discovery, "ReadDocuments", (object?)null);
            await Assert.That(documents.Any(document => document.Path == path)).IsTrue();
            await Assert.That(documents.Any(document => closedIds.Contains(document.DocumentId!))).IsFalse();
            await Assert.That(RevitModelMcp.Capture.ReadCommandReader.DocumentId(Model)).IsEqualTo(survivorId);
        }
        finally
        {
            created ??= Application.Documents.Cast<Document>().FirstOrDefault(document => document.PathName == path);
            if (created is { IsValidObject: true }) created.Close(false);
            foreach (var document in opened)
                if (document.IsValidObject) document.Close(false);
        }
    }

    [Test]
    public async Task PlanCaptureDetachesScopeBoxAndPreservesSourceAsync()
    {
        using var doors = new FilteredElementCollector(Model).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType();
        using var plans = new FilteredElementCollector(Model).OfClass(typeof(ViewPlan));
        var eligible = plans.Cast<ViewPlan>().Where(plan => !plan.IsTemplate && plan.ViewType == ViewType.FloorPlan).ToList();
        var door = doors.FirstOrDefault(element =>
        {
            var source = eligible.FirstOrDefault(plan => plan.GenLevel?.Id == element.LevelId);
            return element.get_BoundingBox(null) is not null &&
                source?.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP)?.AsElementId() is ElementId scopeId &&
                scopeId != ElementId.InvalidElementId;
        });
        if (door is null) Skip.Test("The model needs a door on a level whose first floor plan has a scope box.");
        var source = eligible.First(plan => plan.GenLevel?.Id == door!.LevelId);
        var originalScope = source.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP).AsElementId();
        var originalCrop = source.CropBox;
        var doorBounds = door!.get_BoundingBox(null);
        BoundingBoxXYZ? capturedCrop = null;
        ElementId? capturedScope = null;
        void Changed(object? sender, DocumentChangedEventArgs arguments)
        {
            if (!arguments.GetDocument().Equals(Model) ||
                !arguments.GetTransactionNames().Contains("Prepare element snapshot")) return;
            var snapshot = arguments.GetAddedElementIds().Select(Model.GetElement).OfType<ViewPlan>().Single();
            capturedCrop = snapshot.CropBox;
            capturedScope = snapshot.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP).AsElementId();
        }
        Application.DocumentChanged += Changed;
        try
        {
            var job = Parse($$"""{"command":"capture-elements","elementIds":[{{Id(door.Id)}}],"mode":"plan","paddingMm":1500,"pixelSize":1200}""");
            var result = Invoke<ElementCaptureData>(Type("Control.ReadCommandExecutor"), null, "CaptureElements", Model, job, DateTime.Now);
            await Assert.That(result.ElementCount).IsEqualTo(1);
            await Assert.That(capturedScope == ElementId.InvalidElementId).IsTrue();
            await Assert.That(capturedCrop is not null).IsTrue();
            var inverse = capturedCrop!.Transform.Inverse;
            var corners = new List<XYZ>();
            var padding = 1500 / 304.8;
            foreach (var coordinateX in new[] { doorBounds.Min.X - padding, doorBounds.Max.X + padding })
                foreach (var coordinateY in new[] { doorBounds.Min.Y - padding, doorBounds.Max.Y + padding })
                    foreach (var coordinateZ in new[] { doorBounds.Min.Z - padding, doorBounds.Max.Z + padding })
                        corners.Add(inverse.OfPoint(new XYZ(coordinateX, coordinateY, coordinateZ)));
            await Assert.That(capturedCrop.Min.X).IsEqualTo(corners.Min(point => point.X)).Within(1e-6);
            await Assert.That(capturedCrop.Min.Y).IsEqualTo(corners.Min(point => point.Y)).Within(1e-6);
            await Assert.That(capturedCrop.Max.X).IsEqualTo(corners.Max(point => point.X)).Within(1e-6);
            await Assert.That(capturedCrop.Max.Y).IsEqualTo(corners.Max(point => point.Y)).Within(1e-6);
            await Assert.That(source.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP).AsElementId() == originalScope).IsTrue();
            await Assert.That(source.CropBox.Min.IsAlmostEqualTo(originalCrop.Min)).IsTrue();
            await Assert.That(source.CropBox.Max.IsAlmostEqualTo(originalCrop.Max)).IsTrue();
        }
        finally
        {
            Application.DocumentChanged -= Changed;
        }
    }

    [Test]
    public async Task CreateViewKeepsDefaultTemplateControlledDisplaySettingsAsync()
    {
        using var rollback = new TransactionGroup(Model, "RMM test rollback");
        rollback.Start();
        View template;
        ViewFamilyType viewType;
        using (var seed = new Transaction(Model, "Create default view template"))
        {
            seed.Start();
            viewType = new FilteredElementCollector(Model).OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>().First(type => type.ViewFamily == ViewFamily.ThreeDimensional);
            var source = View3D.CreateIsometric(Model, viewType.Id);
            source.ViewTemplateId = ElementId.InvalidElementId;
            source.DisplayStyle = DisplayStyle.HLR;
            source.DetailLevel = ViewDetailLevel.Coarse;
            template = source.CreateViewTemplate();
            template.Name = "RMM controlled display " + Guid.NewGuid().ToString("N");
            template.SetNonControlledTemplateParameterIds(template.GetTemplateParameterIds()
                .Where(id => Id(id) != (long)BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_MODEL &&
                    Id(id) != (long)BuiltInParameter.VIEW_DETAIL_LEVEL).ToList());
            viewType.get_Parameter(BuiltInParameter.DEFAULT_VIEW_TEMPLATE).Set(template.Id);
            viewType.get_Parameter(BuiltInParameter.ASSIGN_TEMPLATE_ON_VIEW_CREATION).Set(1);
            seed.Commit();
        }
        await Assert.That(template.GetTemplateParameterIds().Any(
            id => Id(id) == (long)BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_MODEL)).IsTrue();
        await Assert.That(template.GetTemplateParameterIds().Any(
            id => Id(id) == (long)BuiltInParameter.VIEW_DETAIL_LEVEL)).IsTrue();
        var action = ControlJobParser.Parse("""{"command":"create-view","kind":"3d"}""").Action!;
        action.ViewFamilyType = viewType.Name;
        var failures = Activator.CreateInstance(Type("Control.ActionCommandExecutor+ActionFailures"), true);
        var result = Invoke<ActionResultData>(Type("Control.ActionCommandExecutor"), null, "ExecuteStep",
            Model, null, "create-view", action, failures, "RMM tests", false, true);
        var created = Model.GetElement(CreateId(result.ViewId!.Value)) as View3D;
        await Assert.That(created is not null).IsTrue();
        await Assert.That(created!.ViewTemplateId).IsEqualTo(template.Id);
        await Assert.That(created.DisplayStyle).IsEqualTo(template.DisplayStyle);
        await Assert.That(created.DetailLevel).IsEqualTo(template.DetailLevel);
        await Assert.That(string.Join(",", result.TemplateControlled!)).IsEqualTo("displayStyle,detailLevel");
        await Assert.That(result.ViewTemplate).IsEqualTo(template.Name);
        rollback.RollBack();
    }

    [Test]
    public async Task CreateViewAppliesScaleNotControlledByTemplateAsync()
    {
        using var rollback = new TransactionGroup(Model, "RMM test rollback");
        rollback.Start();
        View template;
        ViewFamilyType viewType;
        using (var seed = new Transaction(Model, "Create view template with uncontrolled scale"))
        {
            seed.Start();
            viewType = new FilteredElementCollector(Model).OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>().First(type => type.ViewFamily == ViewFamily.ThreeDimensional);
            var source = View3D.CreateIsometric(Model, viewType.Id);
            source.ViewTemplateId = ElementId.InvalidElementId;
            source.Scale = 100;
            template = source.CreateViewTemplate();
            template.Name = "RMM uncontrolled scale " + Guid.NewGuid().ToString("N");
            template.SetNonControlledTemplateParameterIds(template.GetTemplateParameterIds());
            seed.Commit();
        }
        var action = new ActionJobContract
        {
            Kind = "3d",
            ViewFamilyType = viewType.Name,
            Template = template.Name,
            Scale = 50
        };
        var failures = Activator.CreateInstance(Type("Control.ActionCommandExecutor+ActionFailures"), true);
        var result = Invoke<ActionResultData>(Type("Control.ActionCommandExecutor"), null, "ExecuteStep",
            Model, null, "create-view", action, failures, "RMM tests", false, true);
        var created = Model.GetElement(CreateId(result.ViewId!.Value)) as View3D;
        await Assert.That(created is not null).IsTrue();
        await Assert.That(created!.ViewTemplateId).IsEqualTo(template.Id);
        await Assert.That(created.Scale).IsEqualTo(50);
        await Assert.That(result.TemplateControlled).IsNull();
        await Assert.That(result.ViewTemplate).IsEqualTo(template.Name);
        rollback.RollBack();
    }

    [Test]
    [Arguments("set-parameter")]
    [Arguments("move")]
    [Arguments("copy")]
    [Arguments("delete")]
    public async Task ActionCommitsOneNamedEntryAndRollsBackAsync(string command)
    {
        using var rollback = new TransactionGroup(Model, "RMM test rollback");
        rollback.Start();
        ElementId target;
        using (var seed = new Transaction(Model, "RMM test seed"))
        {
            seed.Start();
            var level = new FilteredElementCollector(Model).OfClass(typeof(Level)).Cast<Level>().First();
            var wallType = new FilteredElementCollector(Model).OfClass(typeof(WallType)).Cast<WallType>()
                .First(type => type.Kind == WallKind.Basic);
            target = Wall.Create(Model, Line.CreateBound(new XYZ(10000, 10000, level.Elevation),
                new XYZ(10010, 10000, level.Elevation)), wallType.Id, level.Id, 10, 0, false, false).Id;
            WallUtils.DisallowWallJoinAtEnd((Wall)Model.GetElement(target), 0);
            WallUtils.DisallowWallJoinAtEnd((Wall)Model.GetElement(target), 1);
            seed.Commit();
        }
        var original = ((LocationCurve)Model.GetElement(target).Location).Curve.GetEndPoint(0);
        var parameter = Model.GetElement(target).get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
        var action = new ActionJobContract
        {
            ElementIds = [Id(target)],
            ElementId = Id(target),
            Parameter = parameter.Definition.Name,
            Value = "RMM regression",
            DxMm = 304.8,
            Count = 1,
            MaxElements = 10
        };
        var commits = new List<string>();
        void Changed(object? sender, DocumentChangedEventArgs arguments)
        {
            if (!arguments.GetDocument().Equals(Model)) return;
            var names = arguments.GetTransactionNames();
            if (arguments.Operation == UndoOperation.TransactionCommitted) commits.AddRange(names);
            if (arguments.Operation is UndoOperation.TransactionRolledBack or UndoOperation.TransactionGroupRolledBack)
                foreach (var name in names) commits.RemoveAll(committed => committed == name);
        }
        Application.DocumentChanged += Changed;
        try
        {
            var failures = Activator.CreateInstance(Type("Control.ActionCommandExecutor+ActionFailures"), true);
            var result = Invoke<ActionResultData>(Type("Control.ActionCommandExecutor"), null, "ExecuteStep",
                Model, null, command, action, failures, "RMM tests", false, true);
            var expectedSummary = command switch
            {
                "set-parameter" => $"Set parameter '{action.Parameter}' on 1 element in {Model.Title}.",
                "move" => $"Moved 1 element in {Model.Title}.",
                "copy" => $"Copied 1 element in {Model.Title}.",
                "delete" => $"Deleted 1 element in {Model.Title}.",
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            };
            await Assert.That(result.Summary).IsEqualTo(expectedSummary);
            await Assert.That(result.UndoName).IsEqualTo(ActionSummaryBuilder.BuildGroupName("RMM tests", result.Summary!));
            Console.WriteLine($"Committed transaction names: {string.Join(", ", commits)}; undo group: {result.UndoName}");
            await Assert.That(commits.Distinct().Single()).IsEqualTo("revit_" + command.Replace('-', '_'));
            if (command == "set-parameter") await Assert.That(parameter.AsString()).IsEqualTo("RMM regression");
            if (command == "move") await Assert.That(((LocationCurve)Model.GetElement(target).Location).Curve.GetEndPoint(0).X - original.X).IsEqualTo(1.0).Within(1e-6);
            if (command == "copy")
            {
                await Assert.That(result.Copies!.Single().Count).IsEqualTo(1);
                await Assert.That(Model.GetElement(CreateId(result.Copies!.Single().Single())) is Wall).IsTrue();
            }
            if (command == "delete")
            {
                await Assert.That(Model.GetElement(target) is null).IsTrue();
                await Assert.That(result.Verification!.Changed!).Contains(Id(target));
                await Assert.That(result.Verification.After!.StillPresent!.Count).IsEqualTo(0);
                await Assert.That(result.Warning is null).IsTrue();
            }
        }
        finally
        {
            Application.DocumentChanged -= Changed;
            rollback.RollBack();
        }
        await Assert.That(Model.GetElement(target) is null).IsTrue();
    }

    [Test]
    public async Task DeletePreviewOfLevelWithWallsMatchesDeletionAsync()
    {
        const int wallCount = 3;
        long level;
        List<long> walls;
        using (var seed = new Transaction(Model, "RMM test seed"))
        {
            seed.Start();
            // Far from the building, so no existing element joins the walls or depends on the level.
            var created = Level.Create(Model, 2000);
            var wallType = new FilteredElementCollector(Model).OfClass(typeof(WallType)).Cast<WallType>()
                .First(type => type.Kind == WallKind.Basic);
            walls = Enumerable.Range(0, wallCount).Select(index => Id(Wall.Create(Model,
                Line.CreateBound(new XYZ(2000, 2000 + index * 20, 2000), new XYZ(2010, 2000 + index * 20, 2000)),
                wallType.Id, created.Id, 10, 0, false, false).Id)).ToList();
            level = Id(created.Id);
            seed.Commit();
        }
        var before = InstanceIds(Model);

        var preview = Delete(Model, [level], dryRun: true);

        await Assert.That(preview.RolledBack).IsTrue();
        await Assert.That(InstanceIds(Model).SetEquals(before)).IsTrue();
        var impact = preview.DeleteImpact!;
        await Assert.That(impact.RequestedCount).IsEqualTo(1);
        await Assert.That(impact.CascadedCount).IsGreaterThanOrEqualTo(wallCount);
        // The preview can name elements that the collector does not return, so both sources count.
        var categories = before.Union(preview.Verification!.Changed!)
            .ToDictionary(id => id, id => Model.GetElement(CreateId(id))?.Category?.Name ?? string.Empty);
        var wallCategory = categories[walls[0]];

        var deletion = Delete(Model, [level]);

        var removed = categories.Where(pair => Model.GetElement(CreateId(pair.Key)) is null).ToList();
        await Assert.That(walls.All(id => removed.Any(pair => pair.Key == id))).IsTrue();
        await Assert.That(impact.TotalDeletedCount).IsEqualTo(removed.Count);
        await Assert.That(deletion.Count).IsEqualTo(removed.Count);
        await Assert.That(impact.Categories.Single(item => item.Category == wallCategory).Count).IsEqualTo(wallCount);
        foreach (var group in removed.Where(pair => pair.Value.Length > 0).GroupBy(pair => pair.Value))
            await Assert.That(impact.Categories.Single(item => item.Category == group.Key).Count).IsEqualTo(group.Count());
    }

    [Test]
    public async Task DeleteConfirmationFromOneModelIsRefusedInAnotherAsync()
    {
        const int lineCount = DeletionPolicy.ConfirmationThreshold + 1;
        var firstPath = Path.Combine(_directory!, "first.rvt");
        var secondPath = Path.Combine(_directory!, "second.rvt");
        List<long> lines;
        Document? second = null;
        var first = Application.NewProjectDocument(UnitSystem.Metric);
        try
        {
            using (var seed = new Transaction(first, "RMM test seed"))
            {
                seed.Start();
                using var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero);
                var sketch = SketchPlane.Create(first, plane);
                lines = Enumerable.Range(0, lineCount).Select(index => Id(first.Create.NewModelCurve(
                    Line.CreateBound(new XYZ(0, index, 0), new XYZ(10, index, 0)), sketch).Id)).ToList();
                seed.Commit();
            }
            first.SaveAs(firstPath);
            // A file copy keeps every element ID, so only the model differs between the two calls.
            File.Copy(firstPath, secondPath);
            second = AnswerDialogs(() => Application.OpenDocumentFile(secondPath));
            var firstPreview = Delete(first, lines);
            await Assert.That(firstPreview.NeedsConfirmation).IsTrue();
            await Assert.That(firstPreview.ConfirmToken).IsNotNull();

            await Assert.That(() => Delete(second, lines, token: firstPreview.ConfirmToken)).Throws<InvalidOperationException>();

            await Assert.That(lines.All(id => second.GetElement(CreateId(id)) is not null)).IsTrue();
            await Assert.That(lines.All(id => first.GetElement(CreateId(id)) is not null)).IsTrue();
            // The same call with a token of the second model works, so the first token was the only reason for the refusal.
            var secondPreview = Delete(second, lines);
            await Assert.That(lines.All(id => second.GetElement(CreateId(id)) is not null)).IsTrue();
            Delete(second, lines, token: secondPreview.ConfirmToken);
            await Assert.That(lines.All(id => second.GetElement(CreateId(id)) is null)).IsTrue();
            await Assert.That(lines.All(id => first.GetElement(CreateId(id)) is not null)).IsTrue();
        }
        finally
        {
            second?.Close(false);
            first.Close(false);
        }
    }

    private static HashSet<long> InstanceIds(Document document) =>
        new FilteredElementCollector(document).WhereElementIsNotElementType().ToElementIds().Select(Id).ToHashSet();

    private static ActionResultData Delete(Document document, List<long> ids, bool dryRun = false, string? token = null)
    {
        var failures = Activator.CreateInstance(Type("Control.ActionCommandExecutor+ActionFailures"), true);
        return Invoke<ActionResultData>(Type("Control.ActionCommandExecutor"), null, "ExecuteStep",
            document, null, "delete", new ActionJobContract { ElementIds = [.. ids], DryRun = dryRun, ConfirmToken = token },
            failures, "RMM tests", false, true);
    }

    [Test]
    [Arguments("auto")]
    [Arguments("group")]
    public async Task CodeExecution_FullClassUsesHostContextAsync(string mode)
    {
        var result = ExecuteCode(new ActionJobContract
        {
            TransactionMode = mode,
            DryRun = true,
            Code = """
                public static class Script
                {
                    public static object Execute(ScriptContext ctx) => ctx.Document.Title;
                }
                """
        });
        await Assert.That(result.CodeError).IsNull();
        await Assert.That(result.ReturnValue).IsEqualTo(Model.Title);
    }

    [Test]
    [Arguments("group", true, false)]
    [Arguments("group", false, true)]
    [Arguments("group", false, false)]
    [Arguments("auto", true, false)]
    [Arguments("auto", false, true)]
    [Arguments("auto", false, false)]
    public async Task CodeExecution_ProtectsBothDocumentsWithoutConstructorTrackingAsync(string mode, bool dryRun, bool fail)
    {
        using var other = Application.NewProjectDocument(UnitSystem.Metric);
        var initialTarget = Model.ProjectInformation.Number;
        var initialOther = other.ProjectInformation.Number;
        var marker = Guid.NewGuid().ToString("N");
        try
        {
            var result = ExecuteCode(new ActionJobContract
            {
                TransactionMode = mode,
                DryRun = dryRun,
                Args = new Dictionary<string, object>
                {
                    ["other"] = other.GetHashCode(),
                    ["marker"] = marker,
                    ["mode"] = mode,
                    ["fail"] = fail
                },
                Code = """
                    var other = ctx.Application.Documents.Cast<Document>().Single(document => document.GetHashCode() == (int)ctx.Args["other"]);
                    var marker = (string)ctx.Args["marker"];
                    void Change(Document target)
                    {
                        for (var index = 0; index < 2; index++)
                        {
                            using var transaction = (Transaction)Activator.CreateInstance(typeof(Transaction), new object[] { target, "Cross-document change " + index });
                            transaction.Start();
                            target.ProjectInformation.Number = marker + index;
                            transaction.Commit();
                        }
                    }
                    if ((string)ctx.Args["mode"] == "auto") ctx.Document.ProjectInformation.Number = marker + "1";
                    else Change(ctx.Document);
                    Change(other);
                    if ((bool)ctx.Args["fail"]) throw new InvalidOperationException("Cross-document failure");
                    return null;
                    """
            });
            await Assert.That(result.CodeError is not null).IsEqualTo(fail);
            var targetReceipt = result.DocumentReceipts!.Single(receipt => receipt.DocumentKey == Model.GetHashCode().ToString("X8"));
            var otherReceipt = result.DocumentReceipts!.Single(receipt => receipt.DocumentKey == other.GetHashCode().ToString("X8"));
            await Assert.That(targetReceipt.DocumentKey == otherReceipt.DocumentKey).IsFalse();
            if (dryRun || fail)
            {
                await Assert.That(Model.ProjectInformation.Number).IsEqualTo(initialTarget);
                await Assert.That(other.ProjectInformation.Number).IsEqualTo(initialOther);
                await Assert.That(targetReceipt.Outcome).IsEqualTo("rolledBack");
                await Assert.That(otherReceipt.Outcome).IsEqualTo("rolledBack");
                await Assert.That(result.RolledBack).IsTrue();
            }
            else
            {
                await Assert.That(Model.ProjectInformation.Number).IsEqualTo(marker + "1");
                await Assert.That(other.ProjectInformation.Number).IsEqualTo(marker + "1");
                await Assert.That(targetReceipt.Outcome).IsEqualTo("committed");
                await Assert.That(otherReceipt.Outcome).IsEqualTo("committed");
                var expectedUndo = ActionSummaryBuilder.BuildGroupName("RMM tests", "Execute code");
                await Assert.That(targetReceipt.UndoName).IsEqualTo(expectedUndo);
                await Assert.That(otherReceipt.UndoName).IsEqualTo(expectedUndo);
                await Assert.That(result.Committed).IsTrue();
            }
        }
        finally
        {
            other.Close(false);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CodeGroup_EditFamilyLoadFamilyUsesConflictOptionsAndHonorsDryRunAsync(bool dryRun)
    {
        var typeName = "CrossDocumentRollback" + Guid.NewGuid().ToString("N");
        var originalFamily = new FilteredElementCollector(Model).OfClass(typeof(Family)).Cast<Family>()
            .First(item => item.IsEditable && !item.IsInPlace);
        var familyName = originalFamily.Name;
        var initialDocuments = Application.Documents.Cast<Document>().Select(document => document.GetHashCode()).ToHashSet();
        var initialFamilies = new FilteredElementCollector(Model).OfClass(typeof(Family)).GetElementCount();
        try
        {
            var result = ExecuteCode(new ActionJobContract
            {
                TransactionMode = "group",
                DryRun = dryRun,
                Args = new Dictionary<string, object> { ["name"] = typeName },
                Code = """
                    var family = new FilteredElementCollector(ctx.Document).OfClass(typeof(Family)).Cast<Family>()
                        .First(item => item.IsEditable && !item.IsInPlace);
                    var edited = ctx.Document.EditFamily(family);
                    using (var transaction = new Transaction(edited, "Add edited family type"))
                    {
                        transaction.Start();
                        edited.FamilyManager.NewType((string)ctx.Args["name"]);
                        transaction.Commit();
                    }
                    var loaded = edited.LoadFamily(ctx.Document, new Nice3point.Revit.Toolkit.Options.FamilyLoadOptions());
                    return loaded.Name;
                    """
            });
            await Assert.That(result.CodeError).IsNull();
            await Assert.That(result.ReturnValue).IsEqualTo(familyName);
            var loadedFamily = new FilteredElementCollector(Model).OfClass(typeof(Family)).Cast<Family>()
                .Single(family => family.Name == familyName);
            var loadedTypeExists = loadedFamily.GetFamilySymbolIds()
                .Any(id => Model.GetElement(id).Name == typeName);
            if (dryRun)
            {
                await Assert.That(new FilteredElementCollector(Model).OfClass(typeof(Family)).GetElementCount()).IsEqualTo(initialFamilies);
                await Assert.That(loadedTypeExists).IsFalse();
                await Assert.That(Application.Documents.Cast<Document>().Select(document => document.GetHashCode()).ToHashSet()
                    .SetEquals(initialDocuments)).IsTrue();
                await Assert.That(result.DocumentReceipts!.Any(receipt => receipt.OpenedByCall && receipt.Outcome == "rolledBack")).IsTrue();
                await Assert.That(result.RolledBack).IsTrue();
            }
            else
            {
                await Assert.That(loadedTypeExists).IsTrue();
                await Assert.That(result.DocumentReceipts!.Single(receipt => receipt.DocumentKey == Model.GetHashCode().ToString("X8"))
                    .Outcome).IsEqualTo("committed");
                await Assert.That(result.DocumentReceipts!.Any(receipt => receipt.OpenedByCall && receipt.Outcome == "leftOpen")).IsTrue();
                await Assert.That(result.Committed).IsTrue();
            }
        }
        finally
        {
            foreach (var opened in Application.Documents.Cast<Document>()
                         .Where(document => !document.IsLinked && !initialDocuments.Contains(document.GetHashCode())).ToList())
                opened.Close(false);
        }
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task CodeRollback_ClosesDocumentsCreatedDuringTheCallAsync(bool dryRun, bool fail)
    {
        var initialDocuments = Application.Documents.Cast<Document>().Select(document => document.GetHashCode()).ToHashSet();
        var result = ExecuteCode(new ActionJobContract
        {
            TransactionMode = "group",
            DryRun = dryRun,
            Args = new Dictionary<string, object> { ["fail"] = fail },
            Code = """
                var created = ctx.Application.NewProjectDocument(UnitSystem.Metric);
                using (var transaction = new Transaction(created, "Create preview level"))
                {
                    transaction.Start();
                    Level.Create(created, 10);
                    transaction.Commit();
                }
                if ((bool)ctx.Args["fail"]) throw new InvalidOperationException("New document failure");
                return null;
                """
        });
        await Assert.That(result.CodeError is not null).IsEqualTo(fail);
        await Assert.That(Application.Documents.Cast<Document>().Select(document => document.GetHashCode()).ToHashSet()
            .SetEquals(initialDocuments)).IsTrue();
        await Assert.That(result.DocumentReceipts!.Single(receipt => receipt.OpenedByCall).Outcome).IsEqualTo("rolledBack");
        await Assert.That(result.RolledBack).IsTrue();
    }

    [Test]
    [Arguments("auto", true)]
    [Arguments("auto", false)]
    [Arguments("group", true)]
    [Arguments("group", false)]
    public async Task CodeExecution_RefusesBeforeRunningWhenAnotherDocumentHasAnOpenTransactionAsync(string mode, bool dryRun)
    {
        using var other = Application.NewProjectDocument(UnitSystem.Metric);
        try
        {
            using var callerTransaction = new Transaction(other, "Caller-owned transaction");
            callerTransaction.Start();
            other.ProjectInformation.Number = "Caller-owned change";
            try
            {
                var result = ExecuteCode(new ActionJobContract
                {
                    TransactionMode = mode,
                    DryRun = dryRun,
                    Args = new Dictionary<string, object> { ["other"] = other.GetHashCode() },
                    Code = """
                        ctx.Log("Script ran");
                        var other = ctx.Application.Documents.Cast<Document>().Single(document => document.GetHashCode() == (int)ctx.Args["other"]);
                        other.ProjectInformation.Number = "Unexpected script change";
                        return null;
                        """
                });
                await Assert.That(result.CodeError!).Contains("The script did not run");
                await Assert.That(result.CodeError!).Contains(other.Title);
                await Assert.That(result.CodeError!).Contains("open transaction or edit mode");
                await Assert.That(result.CodeError!).Contains("Finish the open edit or transaction");
                await Assert.That(result.Log!.Count).IsEqualTo(0);
                await Assert.That(other.ProjectInformation.Number).IsEqualTo("Caller-owned change");
                await Assert.That(callerTransaction.GetStatus()).IsEqualTo(TransactionStatus.Started);
            }
            finally
            {
                callerTransaction.RollBack();
            }
        }
        finally
        {
            other.Close(false);
        }
    }

    [Test]
    [Arguments("auto")]
    [Arguments("group")]
    public async Task CodeExecution_TimeLimitStopsEndlessLoopAndRollsBackAsync(string mode)
    {
        const int maxSeconds = 2;
        var initial = Model.ProjectInformation.Number;
        // The script ends itself after a minute, so a broken limit fails the test and does not hang Revit.
        const string loop = """
            var giveUp = DateTime.UtcNow.AddMinutes(1);
            while (true) { if (DateTime.UtcNow > giveUp) throw new InvalidOperationException("The time limit did not stop the loop."); }
            """;
        var change = mode == "auto"
            ? """ctx.Document.ProjectInformation.Number = "Unfinished change";"""
            : """
              using (var transaction = new Transaction(ctx.Document, "Unfinished change"))
              {
                  transaction.Start();
                  ctx.Document.ProjectInformation.Number = "Unfinished change";
                  transaction.Commit();
              }
              """;

        var stopped = ExecuteCode(new ActionJobContract
        {
            TransactionMode = mode,
            MaxSeconds = maxSeconds,
            Code = "ctx.Log(\"Script ran\");\n" + change + "\n" + loop
        });

        await Assert.That(stopped.Log!).Contains("Script ran");
        await Assert.That(stopped.CodeError).IsNotNull();
        await Assert.That(stopped.Cancelled).IsTrue();
        await Assert.That(stopped.RolledBack).IsTrue();
        await Assert.That(Model.ProjectInformation.Number).IsEqualTo(initial);
        await Assert.That(Model.IsModifiable).IsFalse();

        var next = ExecuteCode(new ActionJobContract
        {
            TransactionMode = "auto",
            MaxSeconds = maxSeconds,
            Code = """ctx.Document.ProjectInformation.Number = "Next change"; return ctx.Document.Title;"""
        });
        await Assert.That(next.CodeError).IsNull();
        await Assert.That(next.ReturnValue).IsEqualTo(Model.Title);
        await Assert.That(Model.ProjectInformation.Number).IsEqualTo("Next change");
    }

    // Cooperative cancellation is on for every call that comes from a client.
    private ActionResultData ExecuteCode(ActionJobContract action)
    {
        var failures = Activator.CreateInstance(Type("Control.ActionCommandExecutor+ActionFailures"), true);
        return Invoke<ActionResultData>(Type("Control.CodeExecution"), null, "Execute",
            UiApplication, Model, null, action, failures, "RMM tests", null, false, false, true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NewDocumentActivationFailureAccountsForReplacementDocumentAsync(bool retainActiveDocument)
    {
        var originalActive = RequireSessionModel();
        var template = Environment.GetEnvironmentVariable("RMM_TEST_PROJECT_TEMPLATE")
            ?? Application.DefaultProjectTemplate;
        if (!File.Exists(template)) Skip.Test("Set RMM_TEST_PROJECT_TEMPLATE to an existing project template.");
        var before = Application.Documents.Cast<Document>().ToList();
        var path = Path.Combine(_directory!, "activation-failure.rvt");
        Document? replacement = null;
        string? identity = null;
        var injected = false;
        try
        {
            Exception? failure = null;
            try
            {
                RevitModelMcp.Control.DocumentActions.Execute(UiApplication, "new-document", new ActionJobContract
                {
                    Kind = "project",
                    Template = template,
                    SaveAs = path,
                    Activate = true
                }, (application, savedPath) =>
                {
                    // Force a replacement wrapper; normal activation can reuse the background document.
                    var background = Application.Documents.Cast<Document>().Single(document => document.PathName == savedPath);
                    if (!background.Close(false)) throw new InvalidOperationException("Could not prepare replacement activation.");
                    replacement = application.OpenAndActivateDocument(savedPath).Document;
                    identity = $"{replacement.Title} [{replacement.GetHashCode():X}]";
                    if (!retainActiveDocument) application.OpenAndActivateDocument(originalActive.PathName);
                    injected = true;
                    throw new InvalidOperationException("Injected activation failure after opening the UI document.");
                });
            }
            catch (InvalidOperationException exception)
            {
                failure = exception;
            }
            await Assert.That(injected).IsTrue();
            await Assert.That(failure is not null).IsTrue();
            await Assert.That(failure!.Message.Contains("Injected activation failure")).IsTrue();
            await Assert.That(failure.Message.Contains(retainActiveDocument
                ? $"Retained document '{identity}'" : $"Closed '{identity}'")).IsTrue();
            await Assert.That(replacement!.IsValidObject).IsEqualTo(retainActiveDocument);
            await AssertInventoryAsync(retainActiveDocument ? [.. before, replacement!] : before);
        }
        finally
        {
            if (replacement is { IsValidObject: true })
            {
                UiApplication.OpenAndActivateDocument(originalActive.PathName);
                replacement.Close(false);
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NewDocumentSaveFailurePreservesExistingDocumentsAsync(bool refuseClosure)
    {
        var template = Environment.GetEnvironmentVariable("RMM_TEST_PROJECT_TEMPLATE")
            ?? Application.DefaultProjectTemplate;
        if (!File.Exists(template)) Skip.Test("Set RMM_TEST_PROJECT_TEMPLATE to an existing project template.");
        var before = Application.Documents.Cast<Document>().ToList();
        Document? created = null;
        string? identity = null;
        var closureAttempted = false;
        void Created(object? sender, DocumentCreatedEventArgs arguments)
        {
            created = arguments.Document;
            identity = $"{created.Title} [{created.GetHashCode():X}]";
        }
        void Closing(object? sender, DocumentClosingEventArgs arguments)
        {
            if (!arguments.Document.Equals(created)) return;
            closureAttempted = true;
            if (refuseClosure) arguments.Cancel();
        }
        Application.DocumentCreated += Created;
        Application.DocumentClosing += Closing;
        try
        {
            Exception? failure = null;
            try
            {
                Invoke<ActionResultData>(Type("Control.DocumentActions"), null, "Execute",
                    UiApplication, "new-document", new ActionJobContract
                    {
                        Kind = "project",
                        Template = template,
                        Activate = false,
                        SaveAs = Path.Combine(_directory!, "missing", "project.rvt")
                    });
            }
            catch (InvalidOperationException exception)
            {
                failure = exception;
            }
            await Assert.That(failure is not null).IsTrue();
            await Assert.That(created is not null).IsTrue();
            await Assert.That(closureAttempted).IsTrue();
            await Assert.That(created!.IsValidObject).IsEqualTo(refuseClosure);
            await Assert.That(failure!.Message.Contains(refuseClosure
                ? $"Retained document '{identity}'" : $"Closed '{identity}'")).IsTrue();
            await AssertInventoryAsync(refuseClosure ? [.. before, created!] : before);
        }
        finally
        {
            Application.DocumentCreated -= Created;
            Application.DocumentClosing -= Closing;
            if (created is { IsValidObject: true }) created.Close(false);
        }
    }

    [Test]
    [Arguments("edit")]
    [Arguments("load")]
    [Arguments("closure")]
    public async Task FamilyEditFailureReportsDocumentClosureAsync(string failureStage)
    {
        var family = EditableFamily();
        var before = Application.Documents.Cast<Document>().ToList();
        Document? edited = null;
        string? identity = null;
        var loadAttempted = false;
        void Loading(object? sender, FamilyLoadingIntoDocumentEventArgs arguments)
        {
            if (!arguments.Document.Equals(Model)) return;
            loadAttempted = true;
            arguments.Cancel();
        }
        void Closing(object? sender, DocumentClosingEventArgs arguments)
        {
            if (before.Any(document => document.Equals(arguments.Document))) return;
            edited = arguments.Document;
            identity = $"{edited.Title} [{edited.GetHashCode():X}]";
            if (failureStage == "closure") arguments.Cancel();
        }
        Application.FamilyLoadingIntoDocument += Loading;
        Application.DocumentClosing += Closing;
        try
        {
            var result = EditFamilies(new ActionJobContract
            {
                Families = [family.Name],
                StopOnError = true,
                Operations = failureStage == "load"
                    ? [new FamilyEditOperationContract
                    {
                        Op = "set_shared",
                        Shared = family.get_Parameter(BuiltInParameter.FAMILY_SHARED).AsInteger() != 1
                    }]
                    : [new FamilyEditOperationContract
                    {
                        Op = "add_shared_parameters",
                        SharedParameterFile = Path.Combine(_directory!, "missing-parameters.txt"),
                        Parameters = []
                    }]
            });
            var receipt = result.Families.Single();
            await Assert.That(receipt.Status).IsEqualTo("failed");
            await Assert.That(receipt.Reason is not null).IsTrue();
            await Assert.That(result.FailedFamily).IsEqualTo(family.Name);
            await Assert.That(result.RolledBack).IsTrue();
            await Assert.That(result.Committed).IsFalse();
            await Assert.That(loadAttempted).IsEqualTo(failureStage == "load");
            await Assert.That(edited is not null).IsTrue();
            await Assert.That(receipt.Closure is not null).IsTrue();
            await Assert.That(receipt.Closure!.Identity).IsEqualTo(identity);
            await Assert.That(receipt.Closure.Closed).IsEqualTo(failureStage != "closure");
            await Assert.That(edited!.IsValidObject).IsEqualTo(failureStage == "closure");
            await Assert.That(result.HasRetainedDocument).IsEqualTo(failureStage == "closure");
            await AssertInventoryAsync(failureStage == "closure" ? [.. before, edited!] : before);
        }
        finally
        {
            Application.FamilyLoadingIntoDocument -= Loading;
            Application.DocumentClosing -= Closing;
            foreach (var document in Application.Documents.Cast<Document>().ToList())
                if (!before.Any(existing => existing.Equals(document))) document.Close(false);
        }
    }

    [Test]
    public async Task FamilyEditKeepsPreExistingFamilyDocumentOpenAsync()
    {
        var family = EditableFamily();
        var existing = Model.EditFamily(family);
        try
        {
            var before = Application.Documents.Cast<Document>().ToList();
            var result = EditFamilies(new ActionJobContract
            {
                Families = [family.Name],
                StopOnError = true,
                Operations = [new FamilyEditOperationContract
                {
                    Op = "add_shared_parameters",
                    SharedParameterFile = Path.Combine(_directory!, "missing-parameters.txt"),
                    Parameters = []
                }]
            });
            await Assert.That(result.Families.Single().Status).IsEqualTo("failed");
            await Assert.That(result.Families.Single().Closure is null).IsTrue();
            await Assert.That(existing.IsValidObject).IsTrue();
            await AssertInventoryAsync(before);
        }
        finally
        {
            if (existing.IsValidObject) existing.Close(false);
        }
    }

    private Family EditableFamily() =>
        new FilteredElementCollector(Model).OfClass(typeof(Family)).Cast<Family>()
            .First(family => family.IsEditable && !family.IsInPlace &&
                family.get_Parameter(BuiltInParameter.FAMILY_SHARED) is not null);

    private FamilyEditData EditFamilies(ActionJobContract job)
    {
        var failures = Activator.CreateInstance(Type("Control.ActionCommandExecutor+ActionFailures"), true);
        return Invoke<FamilyEditData>(Type("Control.FamilyEditor"), null, "Execute",
            Model, job, failures, UiApplication, "RMM tests");
    }

    private static async Task AssertInventoryAsync(List<Document> expected)
    {
        var actual = Application.Documents.Cast<Document>().ToList();
        await Assert.That(actual.Count).IsEqualTo(expected.Count);
        await Assert.That(expected.All(document => document.IsValidObject &&
            actual.Any(candidate => candidate.Equals(document)))).IsTrue();
    }

    private List<Element> WallElements() => new FilteredElementCollector(Model).OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().ToElements().ToList();

    private QueryElementsData Query(int offset, int limit) => Read<QueryElementsData>("ElementQueryReader", "ReadQuery", Model,
        ControlJobParseResult.FromContract(new ControlJobContract
        {
            Command = "query-elements",
            Categories = ["OST_Walls"],
            Offset = offset,
            Limit = limit,
            Sort = new QuerySortContract { Field = "id" }
        }));

    private static ControlJobParseResult Parse(string json)
    {
        var result = ControlJobParser.Parse(json);
        if (result.Error is not null) throw new ArgumentException(result.Error);
        return result;
    }

    private static ElementId CreateId(long value)
    {
#if REVIT2024_OR_GREATER
        return new ElementId(value);
#else
        return new ElementId(checked((int)value));
#endif
    }

    private static long Id(ElementId id) => long.Parse(id.ToString(), System.Globalization.CultureInfo.InvariantCulture);
    private static Type Type(string name) => Addin.GetType("RevitModelMcp." + name, true)!;
    private static T Read<T>(string type, string method, params object?[] arguments) => Invoke<T>(Type("Capture." + type), null, method, arguments);

    // Readers and executors remain internal; reflection avoids changing the shipped API for tests.
    private static T Invoke<T>(Type type, object? instance, string method, params object?[] arguments)
    {
        var methods = type.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(candidate => candidate.Name == method).ToArray();
        var candidates = methods.Where(candidate => candidate.GetParameters().Length == arguments.Length).ToArray();
        if (candidates.Length == 0)
        {
            candidates = methods.Where(candidate =>
            {
                var parameters = candidate.GetParameters();
                return parameters.Length > arguments.Length &&
                    parameters.Skip(arguments.Length).All(parameter => parameter.IsOptional && parameter.HasDefaultValue);
            }).ToArray();
        }
        if (candidates.Length != 1)
        {
            var signatures = methods.Length == 0 ? "<none>" : string.Join("; ", methods.Select(candidate => candidate.ToString()));
            throw new InvalidOperationException(
                $"Cannot resolve {type.FullName}.{method} with {arguments.Length} arguments: {candidates.Length} matching methods. Signatures found: {signatures}");
        }
        var member = candidates[0];
        var memberParameters = member.GetParameters();
        var invocationArguments = arguments;
        if (memberParameters.Length > arguments.Length)
        {
            invocationArguments = new object?[memberParameters.Length];
            Array.Copy(arguments, invocationArguments, arguments.Length);
            for (var index = arguments.Length; index < memberParameters.Length; index++)
                invocationArguments[index] = memberParameters[index].DefaultValue;
        }
        try
        {
            var result = (T)member.Invoke(instance, invocationArguments)!;
            if (!ReferenceEquals(invocationArguments, arguments))
                Array.Copy(invocationArguments, arguments, arguments.Length);
            return result;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }
}
