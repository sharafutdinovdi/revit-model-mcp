using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.Json;
using RevitModelMcp.Core.Batch;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Serialization;

public sealed class CommandResponseJsonSerializerTests
{
    [Test]
    public async Task NewDocument_RedactsSavedPathAndPreservesActivationExplanation()
    {
        const string warning = "Saved to the returned path: activation requires a saved path.";
        var response = CommandResponse<ActionResultData>.Ok("new-document", new ActionResultData
        {
            Path = @"C:\Private\New\Project.rvt",
            Saved = true,
            Active = true,
            Warning = warning
        }, 1);
        var redacted = CommandResponseJsonSerializer.RedactPaths(CommandResponseJsonSerializer.Serialize(response));
        using var json = JsonDocument.Parse(redacted);
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("path").GetString()).IsEqualTo("Project.rvt");
        await Assert.That(data.GetProperty("saved").GetBoolean()).IsTrue();
        await Assert.That(data.GetProperty("warning").GetString()).IsEqualTo(warning);
        await Assert.That(redacted.Contains("Private")).IsFalse();
    }

    [Test]
    public async Task NewDocument_OmitsAbsentWarning()
    {
        var response = CommandResponse<ActionResultData>.Ok("new-document", new ActionResultData
        {
            Path = @"C:\New\Project.rvt",
            Saved = true,
            Warning = null
        }, 1);
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));
        await Assert.That(json.RootElement.GetProperty("data").TryGetProperty("warning", out _)).IsFalse();
    }

    [Test]
    public async Task CreateView_SerializesTemplateControlledSettings()
    {
        var result = new ActionResultData
        {
            ViewId = 42,
            TemplateControlled = ["scale", "displayStyle", "detailLevel"],
            ViewTemplate = "Company 3D"
        };
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ActionResultData>.Ok("create-view", result, 1)));
        var data = json.RootElement.GetProperty("data");
        await Assert.That(string.Join(",", data.GetProperty("templateControlled").EnumerateArray()
            .Select(setting => setting.GetString())))
            .IsEqualTo("scale,displayStyle,detailLevel");
        await Assert.That(data.GetProperty("viewTemplate").GetString()).IsEqualTo("Company 3D");
    }

    [Test]
    public async Task CreateView_OmitsUnsetTemplateFields()
    {
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ActionResultData>.Ok("create-view", new ActionResultData { ViewId = 42 }, 1)));
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.TryGetProperty("templateControlled", out _)).IsFalse();
        await Assert.That(data.TryGetProperty("viewTemplate", out _)).IsFalse();
    }

    [Test]
    public async Task CreateView_SerializesTemplateWithoutSkippedSettings()
    {
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ActionResultData>.Ok("create-view",
                new ActionResultData { ViewId = 42, ViewTemplate = "Company 3D" }, 1)));
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.TryGetProperty("templateControlled", out _)).IsFalse();
        await Assert.That(data.GetProperty("viewTemplate").GetString()).IsEqualTo("Company 3D");
    }

    [Test]
    public async Task CaptureCamera_TransformsMetricPositionAndRotatesVectorsWithoutTranslation()
    {
        var camera = new CaptureCamera
        {
            Position = [10, 20, 30],
            Direction = [1, 0, 0],
            Up = [0, 1, 0],
            Scale = 40
        };
        var transform = new DatumTransform(new(417700, 78600, 5),
            new(0, 1, 0), new(-1, 0, 0), new(0, 0, 1));
        var shared = camera.Transform(transform, "shared");
        await Assert.That(string.Join(",", shared.Position)).IsEqualTo("417680,78610,35");
        await Assert.That(string.Join(",", shared.Direction)).IsEqualTo("0,1,0");
        await Assert.That(string.Join(",", shared.Up)).IsEqualTo("-1,0,0");
        await Assert.That(shared.Scale).IsEqualTo(40);
        await Assert.That(shared.CoordinateBase).IsEqualTo("shared");
        var internalCamera = camera.Transform(DatumTransform.Identity, "internal");
        await Assert.That(string.Join(",", internalCamera.Position)).IsEqualTo("10,20,30");
        await Assert.That(string.Join(",", internalCamera.Direction)).IsEqualTo("1,0,0");
        await Assert.That(camera.Position[0]).IsEqualTo(10);
    }

    [Test]
    public async Task CaptureElements_MixedMissingIdsSerializePartialDiagnostics()
    {
        var capture = new ElementCaptureData { ElementCount = 1, MissingIds = [999999999] };
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ElementCaptureData>.Ok("capture-elements", capture, 1)));
        var response = json.RootElement;
        await Assert.That(response.GetProperty("partial").GetBoolean()).IsTrue();
        await Assert.That(response.GetProperty("skippedCount").GetInt32()).IsEqualTo(1);
        await Assert.That(response.GetProperty("skipped")[0].GetProperty("what").GetString())
            .IsEqualTo("element 999999999 capture");
        await Assert.That(response.GetProperty("data").GetProperty("missingIds")[0].GetInt64()).IsEqualTo(999999999L);
    }

    [Test]
    public async Task CaptureElements_MissingIdDiagnosticsRetainTotalBeyondDetailLimit()
    {
        var capture = new ElementCaptureData
        {
            ElementCount = 1,
            MissingIds = Enumerable.Range(1, 499).Select(id => (long)id).ToList()
        };
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ElementCaptureData>.Ok("capture-elements", capture, 1)));
        await Assert.That(json.RootElement.GetProperty("partial").GetBoolean()).IsTrue();
        await Assert.That(json.RootElement.GetProperty("skippedCount").GetInt32()).IsEqualTo(499);
        await Assert.That(json.RootElement.GetProperty("skipped").GetArrayLength()).IsEqualTo(100);
    }

    [Test]
    public async Task CaptureElements_SerializesBcfIdentityAndMetricCamera()
    {
        var capture = new ElementCaptureData
        {
            Components =
            [
                new CaptureComponent { AuthoringToolId = "2147483648", IfcGuid = "0000000000000000000000" },
                new CaptureComponent { AuthoringToolId = "42" }
            ],
            Camera = new CaptureCamera
            {
                Position = [1, 2, 3],
                Direction = [0, 0, -1],
                Up = [0, 1, 0],
                Scale = 10
            }
        };
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ElementCaptureData>.Ok("capture-elements", capture, 1)));
        var data = json.RootElement.GetProperty("data");
        var components = data.GetProperty("components");
        await Assert.That(components[0].GetProperty("authoringToolId").GetString()).IsEqualTo("2147483648");
        await Assert.That(components[0].GetProperty("ifcGuid").GetString()).IsEqualTo("0000000000000000000000");
        await Assert.That(components[1].TryGetProperty("ifcGuid", out _)).IsFalse();
        await Assert.That(components[1].GetProperty("originatingSystem").GetString()).IsEqualTo("Autodesk Revit");
        await Assert.That(data.GetProperty("camera").GetProperty("scale").GetDouble()).IsEqualTo(10);
        await Assert.That(data.GetProperty("camera").GetProperty("position")[2].GetDouble()).IsEqualTo(3);
    }

    [Test]
    public async Task ListSheets_SerializesAuditContractAndDiagnostics()
    {
        var diagnostics = new SkippedReadDiagnostics();
        diagnostics.Add("sheet 99", new InvalidOperationException("Unavailable"));
        SkippedReadDiagnostics.Current = diagnostics;
        try
        {
            var result = new SheetListData
            {
                Sheets = [new SheetListItem
                {
                    Id = 2147483648, Number = "A01", Name = "Ground floor", TitleBlock = "A1",
                    RevisionCount = 2, ViewportCount = 1, ViewIds = [42, 43]
                }, new SheetListItem { Id = 2, Number = "A02", Name = "Placeholder" }],
                UnplacedViews = [new UnplacedViewItem { Id = 3, Name = "Doors", ViewType = "Schedule" }],
                Total = 201,
                Offset = 0,
                Limit = 200,
                HasMore = true,
                SheetCount = 201,
                UnplacedViewCount = 2
            };
            var serialized = CommandResponseJsonSerializer.Serialize(CommandResponse<SheetListData>.Ok("list-sheets", result, 1));
            using var json = JsonDocument.Parse(serialized);
            var data = json.RootElement.GetProperty("data");
            var sheet = data.GetProperty("sheets")[0];
            await Assert.That(string.Join(",", sheet.EnumerateObject().Select(property => property.Name).OrderBy(name => name)))
                .IsEqualTo("id,name,number,revisionCount,titleBlock,viewIds,viewportCount");
            await Assert.That(sheet.GetProperty("id").GetInt64()).IsEqualTo(2147483648L);
            await Assert.That(sheet.GetProperty("revisionCount").GetInt32()).IsEqualTo(2);
            await Assert.That(sheet.GetProperty("viewportCount").GetInt32()).IsEqualTo(1);
            await Assert.That(sheet.GetProperty("viewIds").GetArrayLength()).IsEqualTo(2);
            await Assert.That(data.GetProperty("sheets")[1].GetProperty("titleBlock").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(data.GetProperty("unplacedViews")[0].GetProperty("viewType").GetString()).IsEqualTo("Schedule");
            await Assert.That(data.GetProperty("total").GetInt32()).IsEqualTo(201);
            await Assert.That(data.GetProperty("offset").GetInt32()).IsEqualTo(0);
            await Assert.That(data.GetProperty("limit").GetInt32()).IsEqualTo(200);
            await Assert.That(data.GetProperty("hasMore").GetBoolean()).IsTrue();
            await Assert.That(data.GetProperty("sheets").GetArrayLength()).IsEqualTo(2);
            await Assert.That(data.GetProperty("sheetCount").GetInt32()).IsEqualTo(201);
            await Assert.That(data.GetProperty("unplacedViews").GetArrayLength()).IsEqualTo(1);
            await Assert.That(data.GetProperty("unplacedViewCount").GetInt32()).IsEqualTo(2);
            await Assert.That(json.RootElement.GetProperty("skippedCount").GetInt32()).IsEqualTo(1);
            await Assert.That(json.RootElement.GetProperty("skipped")[0].GetProperty("what").GetString()).IsEqualTo("sheet 99");
            var roundTrip = RoundTripCoordinator("list-sheets", result);
            await Assert.That(roundTrip.Sheets[0].TitleBlock).IsEqualTo("A1");
            await Assert.That(roundTrip.UnplacedViews[0].Id).IsEqualTo(3);
            await Assert.That(roundTrip.SheetCount).IsEqualTo(201);
            await Assert.That(roundTrip.UnplacedViewCount).IsEqualTo(2);
        }
        finally { SkippedReadDiagnostics.Current = null; }
    }

    [Test]
    public async Task ListSheets_EmptyPagePreservesArraysAndPaging()
    {
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<SheetListData>.Ok("list-sheets", new SheetListData { Offset = 200, Limit = 200 }, 1)));
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("sheets").GetArrayLength()).IsEqualTo(0);
        await Assert.That(data.GetProperty("unplacedViews").GetArrayLength()).IsEqualTo(0);
        await Assert.That(data.GetProperty("hasMore").GetBoolean()).IsFalse();
        await Assert.That(data.GetProperty("offset").GetInt32()).IsEqualTo(200);
        await Assert.That(data.GetProperty("sheetCount").GetInt32()).IsEqualTo(0);
        await Assert.That(data.TryGetProperty("unplacedViewCount", out _)).IsFalse();
    }

    [Test]
    public async Task ListSheets_IncludedEmptyUnplacedViewsSerializeZeroCount()
    {
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<SheetListData>.Ok("list-sheets", new SheetListData { UnplacedViewCount = 0 }, 1)));
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("unplacedViews").GetArrayLength()).IsEqualTo(0);
        await Assert.That(data.GetProperty("unplacedViewCount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task ApiLookup_RoundTripsPublicMetadataAndDiagnostics()
    {
        var data = new ApiLookupResult
        {
            Types = [new ApiTypeInfo { FullName = "Autodesk.Revit.DB.Element", Kind = "class", BaseType = "System.Object" }],
            Members = [new ApiMemberInfo
            {
                DeclaringType = "Autodesk.Revit.DB.Element", Name = "Old", MemberKind = "method",
                Signature = "public static void Old(int count = default)", ReturnType = "void", IsStatic = true,
                IsObsolete = true, ObsoleteMessage = "Use Current.", Summary = "An old method.",
                Parameters = [new ApiParameterInfo { Name = "count", Type = "int", IsOptional = true }]
            }],
            Candidates = ["Autodesk.Revit.DB.Element"],
            Truncated = true,
            AssemblyVersions = [new ApiAssemblyVersion { Name = "RevitAPI", Version = "27.0.0.0" }],
            Skipped = [new SkippedRead { What = "RevitAPI", Reason = "A type could not be loaded." }],
            SkippedCount = 1
        };
        var serialized = CommandResponseJsonSerializer.Serialize(CommandResponse<ApiLookupResult>.Ok("api-lookup", data, 5));
        using var json = JsonDocument.Parse(serialized);
        var payload = json.RootElement.GetProperty("data");
        await Assert.That(payload.GetProperty("types")[0].GetProperty("summary").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(payload.GetProperty("members")[0].GetProperty("memberKind").GetString()).IsEqualTo("method");
        await Assert.That(payload.GetProperty("members")[0].GetProperty("parameters")[0].GetProperty("isOptional").GetBoolean()).IsTrue();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(serialized));
        var restored = (CommandResponse<ApiLookupResult>)new DataContractJsonSerializer(typeof(CommandResponse<ApiLookupResult>)).ReadObject(stream)!;
        await Assert.That(restored.Data!.Types.Single()).IsEqualTo(data.Types.Single());
        await Assert.That(restored.Data.Members.Single().Signature).IsEqualTo(data.Members.Single().Signature);
        await Assert.That(restored.Data.Members.Single().Parameters.Single()).IsEqualTo(data.Members.Single().Parameters.Single());
        await Assert.That(restored.Data.Members.Single().ObsoleteMessage).IsEqualTo("Use Current.");
        await Assert.That(restored.Data.Candidates.Single()).IsEqualTo(data.Candidates.Single());
        await Assert.That(restored.Data.Truncated).IsTrue();
        await Assert.That(restored.Data.AssemblyVersions.Single()).IsEqualTo(data.AssemblyVersions.Single());
        await Assert.That(restored.Data.SkippedCount).IsEqualTo(1);
        await Assert.That(restored.Data.Skipped.Single()).IsEqualTo(data.Skipped.Single());
    }

    [Test]
    [Arguments("https://host/a/b", "https://host/a/b")]
    [Arguments("file:///a/b.rvt", "file:///a/b.rvt")]
    [Arguments(@"C:\a\b.rvt", "b.rvt")]
    [Arguments(@"\\srv\share\x.rvt", "x.rvt")]
    [Arguments(@"C:\Models\A.rvt; rollback unverified for D:\Models\B.rvt", "A.rvt; rollback unverified for B.rvt")]
    [Arguments(@"C:\Models\A.rvt and \\srv\share\B.rvt", "A.rvt and B.rvt")]
    [Arguments(@"C:\Clients, Inc\A.rvt, RSN://srv/Clients/B.rvt", "A.rvt, B.rvt")]
    [Arguments(@"C:\O'Brien; Sons, Inc\A.rvt", "A.rvt")]
    [Arguments(@"C:\\Clients, Inc\\A.rvt", "A.rvt")]
    [Arguments(@"\\?\C:\Clients, Inc\A.rvt", "A.rvt")]
    [Arguments(@"Cannot open C:\Smith, Jones\Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"Cannot open C:\Smith; Jones\O'Brien\Tower.rvt.", "Cannot open Tower.rvt.")]
    [Arguments(@"Cannot open 'C:\O'Brien, Inc\Tower.rvt', skipped", "Cannot open 'Tower.rvt', skipped")]
    [Arguments(@"Cannot open ""C:\Smith, Jones\Tower.rvt"", skipped", @"Cannot open ""Tower.rvt"", skipped")]
    [Arguments(@"Cannot open C:\\Smith, Jones\\Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"Cannot open \\?\C:\Smith, Jones\Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"Copied C:\Smith, Jones\A.rvt, \\srv\Smith, Jones\B.rvt and RSN://srv/Smith, Jones/C.rvt", "Copied A.rvt, B.rvt and C.rvt")]
    [Arguments(@"Cannot open C:\'24 Projects\Private\Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"Cannot open C:\, old\; new\Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"Saved C:\Models\A.rvt; rollback unverified (1/2 elements).", "Saved A.rvt; rollback unverified (1/2 elements).")]
    [Arguments(@"C:\Models\A.rvt; rollback unverified (1/2 elements).", "A.rvt; rollback unverified (1/2 elements).")]
    [Arguments(@"Saved C:/Smith, Jones/A.rvt; rollback unverified (1/2 elements).", "Saved A.rvt; rollback unverified (1/2 elements).")]
    [Arguments(@"Saved RSN://srv/AR/A.rvt; view/sheet skipped", "Saved A.rvt; view/sheet skipped")]
    [Arguments(@"Saved 'C:\Models\A.rvt'; view/sheet skipped", "Saved 'A.rvt'; view/sheet skipped")]
    [Arguments(@"Exported to C:\Smith\Out; 1/2 views done", "Exported to Out; 1/2 views done")]
    [Arguments(@"Cannot open C:\v1.2; final\Private\Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"Cannot open C:/Smith, 2024/01/Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"Cannot open C:\Smith; 1/2 done\Private\Tower.rvt", "Cannot open Tower.rvt")]
    [Arguments(@"path=/\\srv\Smith, Jones\Tower.rvt", "path=/Tower.rvt")]
    [Arguments(@"Drive C:\ is full", "Drive  is full")]
    [Arguments(@"Drive 'C:\' is full", @"Drive 'C:\' is full")]
    [Arguments(@"Copied C:\Smith, Jones\A.rvt, see https://host/a/b", "Copied A.rvt, see https://host/a/b")]
    public async Task RedactPaths_PreservesUrlsAndRedactsWindowsPaths(string value, string expected)
    {
        var response = CommandResponse<string>.Ok("test", value, 1);
        var redacted = CommandResponseJsonSerializer.RedactPaths(CommandResponseJsonSerializer.Serialize(response));
        using var json = JsonDocument.Parse(redacted);
        await Assert.That(json.RootElement.GetProperty("data").GetString()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("", @"\", 8000)]
    [Arguments("", "/", 8000)]
    [Arguments("", @"\\/", 3000)]
    [Arguments("C:", @"\", 8000)]
    [Arguments(@"C:\a", @"\", 8000)]
    [Arguments(@"C:\", "a, ", 3000)]
    public async Task RedactPaths_IsFastOnLongSeparatorRuns(string start, string part, int count)
    {
        var json = CommandResponseJsonSerializer.Serialize(
            CommandResponse<string>.Ok("test", "Log " + start + string.Concat(Enumerable.Repeat(part, count)) + "\"", 1));
        // The fastest of several runs does not depend on the first compilation or on other tests that run at the same time.
        var fastest = Enumerable.Range(0, 5).Min(_ =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            CommandResponseJsonSerializer.RedactPaths(json);
            return watch.Elapsed;
        });
        await Assert.That(fastest).IsLessThan(TimeSpan.FromMilliseconds(500));
    }

    [Test]
    public async Task RedactPaths_CoversTheFullResultAndNamesTheLostFields()
    {
        var full = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """[{"file":"C:\\Clients, Inc\\Tower.rvt","C:\\Clients\\A.rvt":1,"D:\\Clients\\A.rvt":null}]"""));
        var redacted = CommandResponseJsonSerializer.RedactPaths(
            """{"command":"run-tool","error":"Cannot open C:\\Clients\\Tower.rvt","data":{"returnValue":null,"resultArtifact":"FULL"}}"""
                .Replace("FULL", full));
        redacted = CommandResponseJsonSerializer.RedactPaths(redacted);
        using var json = JsonDocument.Parse(redacted);
        await Assert.That(redacted).DoesNotContain("Clients");
        var fields = json.RootElement.GetProperty("redactedFields").EnumerateArray().Select(item => item.GetString()!).ToArray();
        await Assert.That(fields).IsEquivalentTo(new[] { "error", "returnValue" });
        var artifact = Encoding.UTF8.GetString(Convert.FromBase64String(
            json.RootElement.GetProperty("data").GetProperty("resultArtifact").GetString()!));
        await Assert.That(artifact).IsEqualTo("""[{"file":"Tower.rvt","A.rvt":1,"A.rvt (2)":null}]""");
    }

    [Test]
    public async Task RedactJson_NumbersManyKeysWithTheSameFileName()
    {
        const int count = 400;
        var keys = Enumerable.Range(0, count).Select(index => $"\"C:\\\\{index}\\\\a.rvt\":{index}");
        var redacted = CommandResponseJsonSerializer.RedactJson("{" + string.Join(",", keys) + ",\"a.rvt (2)\":-1}");
        using var json = JsonDocument.Parse(redacted);
        var names = json.RootElement.EnumerateObject().Select(property => property.Name).ToArray();
        // The literal key keeps "a.rvt (2)", so numbering continues at 3.
        string[] expected = ["a.rvt", .. Enumerable.Range(3, count - 1).Select(number => $"a.rvt ({number})"), "a.rvt (2)"];
        await Assert.That(names.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    [Arguments("""{"command":"run-tool","data":{"returnValue":{"path":"Tower.rvt"}}}""", false)]
    [Arguments("""{"command":"run-tool","data":{"returnValue":{"path":"C:\\Clients\\Tower.rvt"}}}""", true)]
    [Arguments("""{"command":"run-tool","data":{"returnValue":{"C:\\Clients\\Tower.rvt":1}}}""", true)]
    [Arguments("""{"command":"ping","data":{"returnValue":{"path":"C:\\Clients\\Tower.rvt"}}}""", false)]
    public async Task RedactPaths_MarksOnlyChangedScriptResults(string response, bool marked)
    {
        var redacted = CommandResponseJsonSerializer.RedactPaths(response);
        using var json = JsonDocument.Parse(redacted);
        await Assert.That(json.RootElement.TryGetProperty("redactedFields", out _)).IsEqualTo(marked);
        await Assert.That(redacted).DoesNotContain("Clients");
    }

    [Test]
    public async Task FamilyAudit_SerializesAllSkippedFamilies()
    {
        var data = new FamilyAuditData
        {
            Mode = "project",
            SkippedCount = 150,
            Skipped = Enumerable.Range(201, 150).Select(index => new SkippedRead
            {
                What = $"Family {index}",
                Reason = "The audit is limited to the first 200 editable families."
            }).ToList()
        };
        using var json = Parse(CommandResponse<FamilyAuditData>.Ok("family-audit", data, 1));
        var result = json.RootElement.GetProperty("data");
        await Assert.That(result.GetProperty("skippedCount").GetInt32()).IsEqualTo(150);
        await Assert.That(result.GetProperty("skipped").GetArrayLength()).IsEqualTo(150);
        await Assert.That(result.GetProperty("skipped")[0].GetProperty("what").GetString()).IsEqualTo("Family 201");
        await Assert.That(result.GetProperty("skipped")[149].GetProperty("reason").GetString()).Contains("200");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FamilyAudit_SerializesReadBoundaryOutsideCappedDiagnostics(bool stoppedAtReadBoundary)
    {
        var data = new FamilyAuditData
        {
            Mode = "project",
            StoppedAtReadBoundary = stoppedAtReadBoundary,
            SkippedCount = 241,
            Skipped = Enumerable.Range(201, 241).Select(index => new SkippedRead
            {
                What = $"Family {index}",
                Reason = "The audit is limited to the first 200 editable families."
            }).ToList()
        };
        var marker = new SkippedRead
        {
            What = "family-audit remaining families",
            Reason = "Inspection stopped at the read budget or cancellation boundary."
        };
        var response = CommandResponse<FamilyAuditData>.PartialResult("family-audit", data, "Partial.", 60_000);
        response.Skipped = [.. data.Skipped, marker];
        response.SkippedCount = 242;
        using var json = Parse(response);
        var root = json.RootElement;
        await Assert.That(root.GetProperty("partial").GetBoolean()).IsTrue();
        await Assert.That(root.GetProperty("skipped").GetArrayLength()).IsEqualTo(100);
        await Assert.That(root.GetProperty("skippedCount").GetInt32()).IsEqualTo(242);
        var result = root.GetProperty("data");
        await Assert.That(result.GetProperty("stoppedAtReadBoundary").GetBoolean()).IsEqualTo(stoppedAtReadBoundary);
        await Assert.That(result.GetProperty("skippedCount").GetInt32()).IsEqualTo(241);
        await Assert.That(result.GetProperty("skipped").GetArrayLength()).IsEqualTo(241);
        await Assert.That(result.GetProperty("skipped")[240].GetProperty("what").GetString()).IsEqualTo("Family 441");
    }

    [Test]
    public async Task ProcessModels_SerializesProgressAndCancelledResult()
    {
        var data = new ActionResultData
        {
            CurrentIndex = 2,
            Total = 4,
            CurrentPath = @"C:\Private\Second.rvt",
            Models = [new ProcessModelResult { Path = @"C:\Private\First.rvt", Status = "done" }],
            Cancelled = true
        };
        var response = CommandResponse<ActionResultData>.PartialResult("process-models", data,
            "Cancelled before the next model; completed changes remain committed.", 5);
        var stored = CommandResponseJsonSerializer.RedactPaths(CommandResponseJsonSerializer.Serialize(response));
        using var json = JsonDocument.Parse(stored);
        var progress = json.RootElement.GetProperty("data");
        await Assert.That(progress.GetProperty("currentIndex").GetInt32()).IsEqualTo(2);
        await Assert.That(progress.GetProperty("total").GetInt32()).IsEqualTo(4);
        await Assert.That(progress.GetProperty("currentPath").GetString()).IsEqualTo("Second.rvt");
        await Assert.That(progress.GetProperty("models")[0].GetProperty("path").GetString()).IsEqualTo("First.rvt");
        await Assert.That(progress.GetProperty("cancelled").GetBoolean()).IsTrue();
        await Assert.That(stored).DoesNotContain("Private");
    }

    [Test]
    public async Task ProcessModels_SerializesDoneFailedAndSkippedModels()
    {
        var data = new ActionResultData
        {
            Total = 3,
            Done = 1,
            Failed = 1,
            SkippedCount = 1,
            Summary = "Processed 1 of 3 models; 1 failed, 1 skipped.",
            Models =
            [
                new ProcessModelResult
                {
                    Path = @"C:\Models\Done.rvt", Status = "done",
                    Opened = new ProcessModelOpenedResult { Mode = "detached" },
                    Code = new ProcessModelCodeResult { ReturnValue = 42, ReturnValueMarker = "return-marker", Log = ["ran"] },
                    Exports = [new ActionResultData { Folder = @"C:\Out\Done", Files = [new ExportedFile { Name = "Done.ifc", SizeBytes = 10 }] }],
                    Saved = @"C:\Out\Done.rvt",
                    DialogsDismissed = ProcessDialogSummary.FromMessages(["Space warning", "Space warning", "Other warning"])
                },
                new ProcessModelResult { Path = @"C:\Models\Missing.rvt", Status = "failed", Error = "File not found." },
                new ProcessModelResult { Path = @"C:\Models\Open.rvt", Status = "skipped", Error = "Already open." }
            ]
        };

        using var json = Parse(CommandResponse<ActionResultData>.PartialResult("process-models", data, data.Summary!, 5));
        var models = json.RootElement.GetProperty("data").GetProperty("models");
        await Assert.That(models.GetArrayLength()).IsEqualTo(3);
        await Assert.That(models[0].GetProperty("code").GetProperty("returnValue").GetInt32()).IsEqualTo(42);
        await Assert.That(models[0].GetProperty("exports")[0].GetProperty("files")[0].GetProperty("name").GetString()).IsEqualTo("Done.ifc");
        await Assert.That(models[0].GetProperty("saved").GetString()).IsEqualTo(@"C:\Out\Done.rvt");
        var dismissed = models[0].GetProperty("dialogsDismissed");
        await Assert.That(dismissed.GetProperty("messages")[0].GetProperty("count").GetInt32()).IsEqualTo(2);
        await Assert.That(dismissed.GetProperty("truncated").GetBoolean()).IsFalse();
        await Assert.That(models[1].GetProperty("error").GetString()).IsEqualTo("File not found.");
        await Assert.That(models[1].GetProperty("dialogsDismissed").GetProperty("messages").GetArrayLength()).IsEqualTo(0);
        await Assert.That(models[2].GetProperty("status").GetString()).IsEqualTo("skipped");
    }

    [Test]
    public async Task ProcessModels_DismissedMessagesLimitDistinctEntries()
    {
        var summary = ProcessDialogSummary.FromMessages(
            Enumerable.Range(0, 51).Select(index => $"Warning {index}").Concat(["Warning 0"]));

        await Assert.That(summary.Messages.Count).IsEqualTo(50);
        await Assert.That(summary.Messages[0].Count).IsEqualTo(2);
        await Assert.That(summary.Truncated).IsTrue();
    }

    [Test]
    public async Task ExecuteCode_SerializesLimitedJsonValuesAndDiagnostics()
    {
        var response = CommandResponse<ActionResultData>.Ok("execute-code", new ActionResultData
        {
            ReturnValue = CodeResultLimiter.Limit(new Dictionary<string, object?>
            {
                ["count"] = 3,
                ["items"] = new[] { "a", "b" }
            }, value => value).Value,
            Log = ["ready"],
            Diagnostics = [new CodeDiagnostic { Line = 2, Column = 4, Id = "CS1002", Message = "; expected" }],
            Summary = "Executed code in Model.rvt."
        }, 5);
        var json = CommandResponseJsonSerializer.Serialize(response);
        await Assert.That(json.Contains("\"returnValue\"")).IsTrue();
        await Assert.That(json.Contains("\"count\":3")).IsTrue();
        await Assert.That(json.Contains("\"line\":2")).IsTrue();
    }

    [Test]
    [Arguments("execute-code")]
    [Arguments("run-tool")]
    public async Task ExecuteCode_TruncationMarksEnvelopePartial(string command)
    {
        var limited = CodeResultLimiter.Limit(Enumerable.Range(0, 6000), value => value);
        var response = CommandResponse<ActionResultData>.Ok(command, new ActionResultData
        {
            ReturnValue = limited.Value,
            ResultCompleteness = limited
        }, 5);
        using var json = System.Text.Json.JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));
        await Assert.That(json.RootElement.GetProperty("partial").GetBoolean()).IsTrue();
        await Assert.That(json.RootElement.GetProperty("skippedCount").GetInt32()).IsEqualTo(1);
        await Assert.That(json.RootElement.GetProperty("data").GetProperty("resultCompleteness")
            .GetProperty("omittedCount").GetInt32()).IsEqualTo(1000);
        await Assert.That(json.RootElement.GetProperty("skipped")[0].GetProperty("what").GetString()).IsEqualTo("returnValue");
    }

    [Test]
    [Arguments("execute-code")]
    [Arguments("run-tool")]
    public async Task ExecuteCode_TruncationDoesNotMarkAFailedRunPartial(string command)
    {
        var response = CommandResponse<ActionResultData>.Fail(command, "Script cancelled.", 5);
        response.Data = new ActionResultData { ResultCompleteness = CodeResultLimiter.Limit(Enumerable.Range(0, 6000), value => value) };
        var read = ResultEnvelope.TryReadFlags(CommandResponseJsonSerializer.Serialize(response), out var success, out var partial);
        await Assert.That((read, success, partial)).IsEqualTo((true, false, false));
    }

    [Test]
    public async Task CodeResult_ReportsReadsSkippedWhileALazyValueIsRead()
    {
        var diagnostics = new SkippedReadDiagnostics();
        IEnumerable<int> Lazy()
        {
            yield return 1;
            diagnostics.Add("element 7", new InvalidOperationException("unreadable"));
            yield return 2;
        }
        var limited = CodeResultLimiter.Limit(Lazy(), value => value, () => diagnostics);
        using var json = JsonDocument.Parse(CodeResultLimiter.ToJson(limited.Value));
        await Assert.That(json.RootElement.GetProperty("skippedCount").GetInt32()).IsEqualTo(1);
        await Assert.That(json.RootElement.GetProperty("skipped")[0].GetProperty("What").GetString()).IsEqualTo("element 7");
        await Assert.That(json.RootElement.GetProperty("value").GetArrayLength()).IsEqualTo(2);
    }

    [Test]
    public async Task ScriptLog_CountsEveryLineLoggedInParallel()
    {
        var log = new ScriptLog();
        Parallel.For(0, 50_000, _ => log.Add("line"));
        await Assert.That(log.Lines.Count).IsEqualTo(2000);
        await Assert.That(log.Lines.Count(line => line == "line")).IsEqualTo(1999);
        await Assert.That(log.Lines[1000]).IsEqualTo("\u2026 192004 characters left out \u2026");
        await Assert.That(log.OmittedCount).IsEqualTo(48_001);
    }

    [Test]
    [Arguments("execute-code", 2000)]
    [Arguments("execute-code", 2001)]
    [Arguments("run-tool", 2000)]
    [Arguments("run-tool", 2001)]
    public async Task ScriptLog_LimitReportsOnlyOmittedLines(string command, int lineCount)
    {
        var log = new ScriptLog();
        for (var index = 0; index < lineCount; index++) log.Add($"line {index}");
        var limited = CodeResultLimiter.Limit(1, value => value);
        var data = new ActionResultData { ReturnValue = limited.Value, ResultCompleteness = limited };
        log.ApplyTo(data);
        var response = CommandResponse<ActionResultData>.Ok(command, data, 5);
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));
        var completeness = json.RootElement.GetProperty("data").GetProperty("resultCompleteness");
        // The line between the two parts takes the place of one more line.
        var omitted = lineCount > 2000 ? lineCount - 1999 : 0;

        await Assert.That(log.Lines.Count).IsEqualTo(2000);
        await Assert.That(log.Lines[0]).IsEqualTo("line 0");
        await Assert.That(log.Lines[^1]).IsEqualTo($"line {lineCount - 1}");
        await Assert.That(log.Lines[1000]).IsEqualTo(omitted > 0 ? "\u2026 18 characters left out \u2026" : "line 1000");
        await Assert.That(log.OmittedCount).IsEqualTo(omitted);
        await Assert.That(completeness.GetProperty("omittedCount").GetInt32()).IsEqualTo(0);
        await Assert.That(completeness.GetProperty("truncated").GetBoolean()).IsFalse();
        await Assert.That(ReferenceEquals(data.ResultCompleteness, limited)).IsTrue();
        await Assert.That(completeness.TryGetProperty("logOmittedCount", out _)).IsFalse();
        await Assert.That(json.RootElement.GetProperty("partial").GetBoolean()).IsEqualTo(omitted > 0);
        await Assert.That(response.SkippedCount ?? 0).IsEqualTo(omitted > 0 ? 1 : 0);
        if (omitted > 0)
        {
            await Assert.That(json.RootElement.GetProperty("skippedCount").GetInt32()).IsEqualTo(1);
            await Assert.That(json.RootElement.GetProperty("data").GetProperty("logOmittedCount").GetInt32()).IsEqualTo(2);
            var skipped = json.RootElement.GetProperty("skipped");
            await Assert.That(skipped.GetArrayLength()).IsEqualTo(1);
            await Assert.That(skipped[0].GetProperty("what").GetString()).IsEqualTo("log");
            await Assert.That(skipped[0].GetProperty("reason").GetString())
                .IsEqualTo("Script log truncated: 2 lines omitted or cut in the middle (limit of 2000 lines and 262144 characters).");
        }
        else
        {
            await Assert.That(json.RootElement.GetProperty("data").TryGetProperty("logOmittedCount", out _)).IsFalse();
        }
    }

    [Test]
    public async Task ScriptLog_MultilineEntryCountsNonEmptyLinesAcrossLimit()
    {
        var log = new ScriptLog();
        for (var index = 0; index < 1999; index++) log.Add($"line {index}");
        log.Add("\r\nfirst of five\r\nsecond\n\nthird\rfourth\n");
        log.Add(null);
        log.Add("\r\n");
        log.Add("last");
        var data = new ActionResultData();
        log.ApplyTo(data);
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ActionResultData>.Ok("execute-code", data, 5)));

        await Assert.That(log.Lines.Count).IsEqualTo(2000);
        await Assert.That(string.Join("|", log.Lines.Skip(1995))).IsEqualTo("first of five|second|third|fourth|last");
        await Assert.That(log.Lines[999]).IsEqualTo("line 999");
        await Assert.That(log.Lines[1001]).IsEqualTo("line 1005");
        await Assert.That(log.OmittedCount).IsEqualTo(5);
        await Assert.That(data.LogOmittedCount).IsEqualTo(5);
        await Assert.That(data.ResultCompleteness is null).IsTrue();
        await Assert.That(json.RootElement.GetProperty("data").TryGetProperty("resultCompleteness", out _)).IsFalse();
        await Assert.That(json.RootElement.GetProperty("partial").GetBoolean()).IsTrue();
        await Assert.That(json.RootElement.GetProperty("skipped")[0].GetProperty("reason").GetString())
            .IsEqualTo("Script log truncated: 5 lines omitted or cut in the middle (limit of 2000 lines and 262144 characters).");
    }

    [Test]
    public async Task ScriptLog_StopsAtTheCharacterLimit()
    {
        var log = new ScriptLog();
        var line = new string('x', 100_000);
        for (var index = 0; index < 4; index++) log.Add(line);
        log.Add("short");
        var data = new ActionResultData();
        log.ApplyTo(data);
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ActionResultData>.Ok("execute-code", data, 5)));

        await Assert.That(log.Lines.Select(kept => kept.Length)).IsEquivalentTo(new[] { 100_000, 31_072, 30, 100_000, 5 });
        await Assert.That(log.Lines[2]).IsEqualTo("\u2026 168928 characters left out \u2026");
        await Assert.That(log.Lines[^1]).IsEqualTo("short");
        await Assert.That(data.LogOmittedCount).IsEqualTo(2);
        await Assert.That(json.RootElement.GetProperty("partial").GetBoolean()).IsTrue();
        await Assert.That(json.RootElement.GetProperty("skipped")[0].GetProperty("reason").GetString())
            .IsEqualTo("Script log truncated: 2 lines omitted or cut in the middle (limit of 2000 lines and 262144 characters).");
    }

    [Test]
    [Arguments(262_144, 1, 0)]
    [Arguments(262_145, 3, 1)]
    [Arguments(5_000_001, 3, 1)]
    public async Task ScriptLog_OneLongLineKeepsBothEnds(int length, int expectedLines, int expectedOmitted)
    {
        var text = "start" + new string('x', length - 8) + "end";
        var log = new ScriptLog();
        log.Add(text);

        await Assert.That(log.Lines.Count).IsEqualTo(expectedLines);
        await Assert.That(log.OmittedCount).IsEqualTo(expectedOmitted);
        await Assert.That(log.Lines[0].StartsWith("start", StringComparison.Ordinal)).IsTrue();
        await Assert.That(log.Lines[^1].EndsWith("end", StringComparison.Ordinal)).IsTrue();
        await Assert.That(log.Lines.Sum(line => line.Length) <= ScriptLog.MaximumCharacters).IsTrue();
        if (expectedOmitted == 0) return;
        var omitted = length - log.Lines[0].Length - log.Lines[2].Length;
        await Assert.That(log.Lines[1]).IsEqualTo($"\u2026 {omitted} characters left out \u2026");
    }

    [Test]
    [Arguments("")]
    [Arguments("x")]
    public async Task ScriptLog_DoesNotCutInsideACharacterPair(string prefix)
    {
        var log = new ScriptLog();
        log.Add(prefix + string.Concat(Enumerable.Repeat("\U0001F600", 200_000)) + prefix);

        await Assert.That(char.IsHighSurrogate(log.Lines[0][^1])).IsFalse();
        await Assert.That(char.IsLowSurrogate(log.Lines[2][0])).IsFalse();
    }

    [Test]
    public async Task ScriptLog_EndlessLogStaysWithinTheLimits()
    {
        var log = new ScriptLog();
        long total = 0;
        for (var index = 0; index < 300_000; index++)
        {
            var line = $"line {index} " + new string('x', index % 700);
            total += line.Length;
            log.Add(line);
        }
        var lines = log.Lines;
        var marker = lines.Single(line => line[0] == '\u2026');
        var kept = lines.Sum(line => (long)line.Length) - marker.Length;

        await Assert.That(lines.Count <= ScriptLog.MaximumLines).IsTrue();
        await Assert.That(kept + marker.Length <= ScriptLog.MaximumCharacters).IsTrue();
        await Assert.That(marker).IsEqualTo($"\u2026 {total - kept} characters left out \u2026");
        await Assert.That(lines[0]).IsEqualTo("line 0 ");
        await Assert.That(lines[^1].StartsWith("line 299999 ", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task ScriptLog_CombinesReturnTruncationWithoutDuplicatingDiagnostics()
    {
        var log = new ScriptLog();
        log.Add(string.Join("\n", Enumerable.Range(0, 2001)));
        var limited = CodeResultLimiter.Limit(Enumerable.Range(0, 6000), value => value);
        var data = new ActionResultData { ReturnValue = limited.Value, ResultCompleteness = limited };
        log.ApplyTo(data);
        var response = CommandResponse<ActionResultData>.Ok("run-tool", data, 5);
        CommandResponseJsonSerializer.Serialize(response);
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));

        await Assert.That(data.ResultCompleteness!.OmittedCount).IsEqualTo(1000);
        await Assert.That(data.LogOmittedCount).IsEqualTo(2);
        await Assert.That(ReferenceEquals(data.ResultCompleteness, limited)).IsTrue();
        await Assert.That(data.ResultCompleteness.FullJson).IsEqualTo(limited.FullJson);
        await Assert.That(data.ResultCompleteness.RetainedCount).IsEqualTo(limited.RetainedCount);
        await Assert.That(json.RootElement.GetProperty("skippedCount").GetInt32()).IsEqualTo(2);
        await Assert.That(json.RootElement.GetProperty("skipped").GetArrayLength()).IsEqualTo(2);
        await Assert.That(response.Skipped!.Select(item => item.What))
            .IsEquivalentTo(new[] { "log", "returnValue" });
    }

    [Test]
    [Arguments("execute-code")]
    [Arguments("run-tool")]
    public async Task ScriptLog_FailedExecutionKeepsFailureAndOmittedCount(string command)
    {
        var log = new ScriptLog();
        log.Add(string.Join("\n", Enumerable.Range(0, 2001)));
        var data = new ActionResultData { CodeError = "InvalidOperationException: Script failed." };
        log.ApplyTo(data);
        var response = CommandResponse<ActionResultData>.Fail(command, "Script failed.", 5);
        response.Data = data;
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));

        await Assert.That(json.RootElement.GetProperty("success").GetBoolean()).IsFalse();
        await Assert.That(json.RootElement.GetProperty("partial").GetBoolean()).IsFalse();
        await Assert.That(response.Success || response.Partial).IsFalse();
        await Assert.That(response.SkippedCount ?? 0).IsEqualTo(0);
        await Assert.That(response.Skipped?.Any(item => item.What == "log") ?? false).IsFalse();
        await Assert.That(json.RootElement.GetProperty("data").GetProperty("logOmittedCount").GetInt32()).IsEqualTo(2);
        await Assert.That(data.Log!.Count).IsEqualTo(2000);
    }

    [Test]
    [Arguments(0, "done")]
    [Arguments(1, "done")]
    [Arguments(0, "failed")]
    [Arguments(1, "failed")]
    public async Task ScriptLog_ProcessModelsReportsPerModelAndEnvelopeDiagnostics(int omittedCount, string status)
    {
        var code = new ProcessModelCodeResult
        {
            ReturnValue = 1,
            ReturnValueMarker = "marker",
            Log = Enumerable.Repeat("retained", ScriptLog.MaximumLines).ToList(),
            LogOmittedCount = omittedCount
        };
        var response = CommandResponse<ActionResultData>.Ok("process-models", new ActionResultData
        {
            Models = [new ProcessModelResult { Path = "model.rvt", Status = status, Code = code }]
        }, 5);
        CommandResponseJsonSerializer.Serialize(response);
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));
        var serializedCode = json.RootElement.GetProperty("data").GetProperty("models")[0].GetProperty("code");
        await Assert.That(serializedCode.GetProperty("returnValue").GetInt32()).IsEqualTo(1);
        await Assert.That(code.Partial).IsEqualTo(omittedCount > 0 && status == "done");
        var expectedSkipped = omittedCount > 0 && status == "done" ? 1 : 0;
        await Assert.That(code.SkippedCount).IsEqualTo(expectedSkipped);
        await Assert.That(response.Partial).IsEqualTo(expectedSkipped > 0);
        await Assert.That(response.SkippedCount ?? 0).IsEqualTo(expectedSkipped);
        if (omittedCount > 0)
        {
            await Assert.That(serializedCode.GetProperty("logOmittedCount").GetInt32()).IsEqualTo(1);
            if (status == "done")
            {
                await Assert.That(serializedCode.GetProperty("partial").GetBoolean()).IsTrue();
                await Assert.That(serializedCode.GetProperty("skippedCount").GetInt32()).IsEqualTo(1);
                await Assert.That(serializedCode.GetProperty("skipped")[0].GetProperty("what").GetString()).IsEqualTo("log");
                await Assert.That(response.Skipped![0].What).IsEqualTo("models[0].code.log");
                await Assert.That(response.Skipped[0].Reason)
                    .IsEqualTo("Script log truncated: 1 lines omitted or cut in the middle (limit of 2000 lines and 262144 characters).");
            }
            else
            {
                await Assert.That(serializedCode.TryGetProperty("partial", out _)).IsFalse();
                await Assert.That(serializedCode.TryGetProperty("skipped", out _)).IsFalse();
            }
        }
        else
        {
            await Assert.That(serializedCode.TryGetProperty("logOmittedCount", out _)).IsFalse();
        }
    }

    [Test]
    public async Task Serialize_CreatedViewsSheetsAndPlacements_ExposeTopLevelIds()
    {
        var view = new ActionResultData
        {
            ViewId = 42,
            ViewName = "Night section",
            Id = 42,
            Verification = new ActionVerification { After = new ActionFacts { Id = 42 } }
        };
        using var viewJson = Parse(CommandResponse<ActionResultData>.Ok("create-view", view, 1));
        var viewData = viewJson.RootElement.GetProperty("data");
        await Assert.That(viewData.GetProperty("viewId").GetInt64()).IsEqualTo(42);
        await Assert.That(viewData.GetProperty("viewName").GetString()).IsEqualTo("Night section");
        await Assert.That(viewData.TryGetProperty("view", out _)).IsFalse();
        await Assert.That(viewData.GetProperty("verification").GetProperty("after").GetProperty("id").GetInt64()).IsEqualTo(42);

        var sheet = new ActionResultData { SheetId = 51, SheetNumber = "NX-101", SheetName = "Night sheet" };
        using var sheetJson = Parse(CommandResponse<ActionResultData>.Ok("create-sheet", sheet, 1));
        var sheetData = sheetJson.RootElement.GetProperty("data");
        await Assert.That(sheetData.GetProperty("sheetId").GetInt64()).IsEqualTo(51);
        await Assert.That(sheetData.GetProperty("sheetNumber").GetString()).IsEqualTo("NX-101");
        await Assert.That(sheetData.GetProperty("sheetName").GetString()).IsEqualTo("Night sheet");

        var placements = new ActionResultData { ViewportIds = [61, 62], ScheduleInstanceIds = [63] };
        using var placementJson = Parse(CommandResponse<ActionResultData>.Ok("place-views-on-sheet", placements, 1));
        var placementData = placementJson.RootElement.GetProperty("data");
        await Assert.That(placementData.GetProperty("viewportIds").EnumerateArray().Select(id => id.GetInt64())).IsEquivalentTo(new long[] { 61, 62 });
        await Assert.That(placementData.GetProperty("scheduleInstanceIds")[0].GetInt64()).IsEqualTo(63);
    }

    [Test]
    public async Task Serialize_ModelSnapshot_UsesExactSchemaNamesAndNulls()
    {
        var snapshot = new ModelSnapshotData
        {
            CollectedAtUtc = "2026-09-30T12:00:00Z",
            Source = new ModelSnapshotSource { Path = @"C:\Models\Model.rvt", RuntimeYear = 2026 },
            Passport = new ModelSnapshotPassport
            {
                Title = "Model",
                LineageId = "project-information-unique-id",
                RevitServer = null,
                Counts = new()
                {
                    ["elements"] = 0,
                    ["views"] = 0,
                    ["sheets"] = 0,
                    ["families"] = 0,
                    ["familyTypes"] = 0,
                    ["links"] = 0
                }
            },
            Warnings = new ModelSnapshotWarnings
            {
                Total = 201,
                Groups =
                [ModelSnapshotWarningGroup.Create("Warning", 201, Enumerable.Range(1, 201).Select(id => (long)id))]
            },
            Skipped = [new SkippedRead { What = "source file", Reason = "Unavailable" }],
            SkippedCount = 1
        };
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
            CommandResponse<ModelSnapshotData>.Ok("model-snapshot", snapshot, 1)));
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.EnumerateObject().Select(property => property.Name).Order().ToArray())
            .IsEquivalentTo(new[] { "schemaVersion", "collectedAtUtc", "source", "passport", "warnings",
                "families", "parameterFill", "skipped", "skippedCount" });
        await Assert.That(data.GetProperty("schemaVersion").GetInt32()).IsEqualTo(1);
        await Assert.That(data.GetProperty("source").EnumerateObject().Select(property => property.Name).Order().ToArray())
            .IsEquivalentTo(new[] { "path", "kind", "runtimeYear", "savedInYear", "upgradedInMemory" });
        await Assert.That(data.GetProperty("passport").EnumerateObject().Select(property => property.Name).Order().ToArray())
            .IsEquivalentTo(new[] { "title", "isWorkshared", "centralPath", "numberOfSaves", "versionGuid", "lineageId",
                "basicFileInfoUsername", "fileLastWriteUtc", "fileSizeBytes", "revitServer", "counts", "worksets" });
        await Assert.That(data.GetProperty("passport").GetProperty("lineageId").GetString()).IsEqualTo(snapshot.Passport.LineageId);
        await Assert.That(data.GetProperty("warnings").EnumerateObject().Select(property => property.Name).Order().ToArray())
            .IsEquivalentTo(new[] { "total", "groups" });
        await Assert.That(data.GetProperty("families").EnumerateObject().Select(property => property.Name).Order().ToArray())
            .IsEquivalentTo(new[] { "total", "inPlace", "nonEditable", "items", "signals" });
        await Assert.That(data.GetProperty("passport").GetProperty("revitServer").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(data.GetProperty("warnings").GetProperty("groups")[0].GetProperty("elementIds").GetArrayLength()).IsEqualTo(200);
        await Assert.That(data.GetProperty("warnings").GetProperty("groups")[0].GetProperty("elementIdsTruncated").GetBoolean()).IsTrue();
        await Assert.That(data.GetProperty("parameterFill").GetProperty("rows").GetArrayLength()).IsEqualTo(0);
        await Assert.That(data.GetProperty("skipped")[0].GetProperty("what").GetString()).IsEqualTo("source file");
        await Assert.That(data.GetProperty("skippedCount").GetInt32()).IsEqualTo(1);
        await Assert.That(RoundTripCoordinator("model-snapshot", snapshot).Passport.RevitServer).IsNull();
    }

    [Test]
    public async Task ModelSnapshotWarningGroup_CapsDistinctElementIdsAt201stId()
    {
        var firstTwoHundred = Enumerable.Range(1, 200).Reverse().Select(id => (long)id).ToArray();
        var atLimit = ModelSnapshotWarningGroup.Create("Warning", 1, firstTwoHundred.Append(1).Append(200));
        var overLimit = ModelSnapshotWarningGroup.Create("Warning", 1,
            new long[] { 200, 200 }.Concat(firstTwoHundred).Append(1).Append(201).Append(202));

        await Assert.That(atLimit.ElementIds.SequenceEqual(firstTwoHundred)).IsTrue();
        await Assert.That(atLimit.ElementIdsTruncated).IsFalse();
        await Assert.That(overLimit.ElementIds.SequenceEqual(firstTwoHundred)).IsTrue();
        await Assert.That(overLimit.ElementIdsTruncated).IsTrue();
    }

    private static T RoundTripCoordinator<T>(string command, T data)
    {
        var json = CommandResponseJsonSerializer.Serialize(CommandResponse<T>.Ok(command, data, 1));
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var serializer = new System.Runtime.Serialization.Json.DataContractJsonSerializer(
            typeof(CommandResponse<T>), new System.Runtime.Serialization.Json.DataContractJsonSerializerSettings
            { UseSimpleDictionaryFormat = true });
        return ((CommandResponse<T>)serializer.ReadObject(stream)!).Data!;
    }

    [Test]
    public async Task Serialize_BatchSupervisorStart_RoundTripsRunId()
    {
        var result = RoundTripCoordinator("batch-supervisor-start", new BatchStartResult
        {
            RunId = "b6834588269d44b6985a6721f333573d"
        });

        await Assert.That(result.RunId).IsEqualTo("b6834588269d44b6985a6721f333573d");
    }

    [Test]
    public async Task Serialize_BatchRun_RoundTripsStatusCancelAndFetchState()
    {
        var dialog = new BatchDialogRecord
        {
            DialogId = "missing-link",
            Type = "TaskDialogShowingEventArgs",
            Message = "Link unavailable",
            Decision = "unknown",
            ModelPath = @"C:\Models\A.rvt",
            Phase = "snapshot",
            TimeUtc = "2026-09-30T12:00:00Z"
        };
        var run = new BatchRun
        {
            RunId = "run-1",
            Status = BatchRunStatus.Running,
            Years = [2026],
            Models = [new BatchModel
            {
                Path = @"C:\Models\A.rvt", Status = BatchModelStatus.Running,
                Phase = BatchPhase.Snapshot, SavedYear = 2025,
                PhaseTimingsMs = new() { ["open"] = 42 }, Dialogs = [dialog],
                SnapshotFile = "snapshot.json"
            }]
        };

        var status = RoundTripCoordinator("batch-status", run);
        await Assert.That(status.Status).IsEqualTo(BatchRunStatus.Running);
        await Assert.That(status.Models[0].PhaseTimingsMs["open"]).IsEqualTo(42);
        await Assert.That(status.Models[0].Dialogs[0].Message).IsEqualTo("Link unavailable");

        var cancelled = RoundTripCoordinator("batch-cancel", run with
        {
            Status = BatchRunStatus.Cancelled,
            CancelRequested = true
        });
        await Assert.That(cancelled.CancelRequested).IsTrue();
        await Assert.That(cancelled.Status).IsEqualTo(BatchRunStatus.Cancelled);

        var fetched = RoundTripCoordinator("batch-fetch", run with { Status = BatchRunStatus.Completed });
        await Assert.That(fetched.Models[0].SnapshotFile).IsEqualTo("snapshot.json");
        await Assert.That(fetched.Models[0].Dialogs[0].DialogId).IsEqualTo("missing-link");
    }

    [Test]
    public async Task Serialize_BatchPhases_RoundTripConcreteResultsAndDialogs()
    {
        var open = RoundTripCoordinator("batch-open", new BatchPhaseResult<ActionResultData>
        {
            Result = new ActionResultData { Title = "Model A", OpenedAs = "detached" }
        });
        await Assert.That(open.Result!.Title).IsEqualTo("Model A");

        var close = RoundTripCoordinator("batch-close", new BatchPhaseResult<ActionResultData>
        {
            Result = new ActionResultData { Saved = false, Path = @"C:\Models\A.rvt" }
        });
        await Assert.That(close.Result!.Saved).IsFalse();

        var snapshot = RoundTripCoordinator("batch-snapshot", new BatchPhaseResult<ModelSnapshotData>
        {
            Result = new ModelSnapshotData
            {
                CollectedAtUtc = "2026-09-30T12:00:00Z",
                Source = new ModelSnapshotSource { RuntimeYear = 2026 },
                Passport = new ModelSnapshotPassport { Title = "Model A" }
            },
            Dialogs = [new BatchDialogRecord
            {
                DialogId = "warning", Type = "TaskDialogShowingEventArgs", Decision = "allowed",
                ModelPath = @"C:\Models\A.rvt", Phase = "snapshot", TimeUtc = "2026-09-30T12:00:00Z",
                Result = 1001
            }]
        });
        await Assert.That(snapshot.Result!.Source.RuntimeYear).IsEqualTo(2026);
        await Assert.That(snapshot.Result.Passport.Title).IsEqualTo("Model A");
        await Assert.That(snapshot.Dialogs[0].Result).IsEqualTo(1001);
        await Assert.That(snapshot.Dialogs[0].Phase).IsEqualTo("snapshot");
    }

    [Test]
    public async Task Serialize_DocumentChangedError_PreservesCorrelationAndResponder()
    {
        var response = CommandResponse<object>.Fail("document-info", "The active document no longer matches the target document.", 0, "read-50");
        response.Responder = new ResponderInfo { ProcessId = 42, DocumentName = "Architectural" };
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));
        await Assert.That(json.RootElement.GetProperty("success").GetBoolean()).IsFalse();
        await Assert.That(json.RootElement.GetProperty("correlationId").GetString()).IsEqualTo("read-50");
        await Assert.That(json.RootElement.GetProperty("responder").GetProperty("processId").GetInt32()).IsEqualTo(42);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Serialize_RoundTripsCorrelationId(bool partial)
    {
        var response = partial
            ? CommandResponse<string>.PartialResult("ping", "accepted", "Command accepted and running.", 0)
            : CommandResponse<string>.Ok("ping", "pong", 1);
        response.CorrelationId = "job-24";
        var content = CommandResponseJsonSerializer.Serialize(response);
        using var json = JsonDocument.Parse(content);
        await Assert.That(json.RootElement.GetProperty("correlationId").GetString()).IsEqualTo("job-24");
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        var restored = (CommandResponse<string>)new DataContractJsonSerializer(typeof(CommandResponse<string>)).ReadObject(stream)!;
        await Assert.That(restored.CorrelationId).IsEqualTo(response.CorrelationId);
        await Assert.That(restored.Partial).IsEqualTo(partial);
    }

    [Test]
    public async Task CreatePath_CorrelatedJob_ReusesFilenameWhileLegacyUsesSuffix()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"RevitModelMcp-tests-{Guid.NewGuid():N}");
        var timestamp = new DateTime(2026, 9, 16, 12, 34, 56, 789);
        Directory.CreateDirectory(directory);
        try
        {
            var path = CommandResponseJsonFile.CreatePath(directory, timestamp, "ping", "job-24");
            await Assert.That(Path.GetFileName(path)).IsEqualTo("response_20260916_123456_789_ping_job-24.json");
            File.WriteAllText(path, "existing");
            await Assert.That(CommandResponseJsonFile.CreatePath(directory, timestamp, "ping", "job-24")).IsEqualTo(path);
            var other = CommandResponseJsonFile.CreatePath(directory, timestamp, "ping", "other-job");
            await Assert.That(other).IsNotEqualTo(path);
            var legacy = CommandResponseJsonFile.CreatePath(directory, timestamp, "ping");
            await Assert.That(Path.GetFileName(legacy)).IsEqualTo("response_20260916_123456_789_ping.json");
            File.WriteAllText(legacy, "existing");
            var nextLegacy = CommandResponseJsonFile.CreatePath(directory, timestamp, "ping");
            await Assert.That(Path.GetFileName(nextLegacy)).IsEqualTo("response_20260916_123456_789_ping_01.json");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task Write_ReplacesProgressAtomicallyAndCleansTemporaryFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"RevitModelMcp-tests-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "response_ping_job-24.json");
        try
        {
            var progress = CommandResponse<string>.PartialResult("ping", new string('x', 100_000), "Processing.", 1);
            progress.CorrelationId = "job-24";
            CommandResponseJsonFile.Write(path, progress);
            var writer = Task.Run(() =>
            {
                for (var iteration = 0; iteration < 100; iteration++)
                    CommandResponseJsonFile.Write(path, progress);
                var terminal = CommandResponse<string>.Ok("ping", "pong", 2);
                terminal.CorrelationId = "job-24";
                CommandResponseJsonFile.Write(path, terminal);
            });
            while (!writer.IsCompleted)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var json = JsonDocument.Parse(stream);
                    await Assert.That(json.RootElement.GetProperty("correlationId").GetString()).IsEqualTo("job-24");
                }
                catch (IOException)
                {
                    continue;
                }
            }
            await writer;
            using var final = JsonDocument.Parse(File.ReadAllText(path));
            await Assert.That(final.RootElement.GetProperty("partial").GetBoolean()).IsFalse();
            await Assert.That(final.RootElement.GetProperty("data").GetString()).IsEqualTo("pong");
            await Assert.That(Directory.GetFiles(directory, "*.tmp").Length).IsEqualTo(0);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                Directory.Delete(path, true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt < 9)
                    Thread.Sleep(5);
            }
        }
    }

    [Test]
    public async Task CoordinatorHealth_RoundTrip_PreservesNullMetrics()
    {
        var data = RoundTripCoordinator("model-health", new ModelHealthData
        {
            Counts = { ["elements"] = 12, ["rooms"] = null },
            TopWarnings = [new HealthWarning { Text = "Warning", Count = 2 }]
        });
        await Assert.That(data.Counts["elements"]).IsEqualTo(12);
        await Assert.That(data.Counts["rooms"]).IsNull();
        await Assert.That(data.FileSizeBytes).IsNull();
        await Assert.That(data.TopWarnings[0].Count).IsEqualTo(2);
        var diagnostics = new SkippedReadDiagnostics();
        diagnostics.Add("model health counts.rooms", new InvalidOperationException("Unavailable"));
        SkippedReadDiagnostics.Current = diagnostics;
        try
        {
            using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(
                CommandResponse<ModelHealthData>.Ok("model-health", data, 1)));
            await Assert.That(json.RootElement.GetProperty("skipped")[0].GetProperty("what").GetString())
                .IsEqualTo("model health counts.rooms");
        }
        finally
        {
            SkippedReadDiagnostics.Current = null;
        }
    }

    [Test]
    public async Task CoordinatorLinks_RoundTrip_PreservesStatusAndPath()
    {
        var data = RoundTripCoordinator("links-status", new LinksStatusData
        {
            RvtLinks = [new RvtLinkStatus { Name = "A", TypeId = 1, Status = "Unloaded", Path = @"C:\Models\A.rvt" }],
            CadLinks = [new CadLinkStatus { IsLinked = false, Instances = 2 }],
            Images = [new ImageLinkStatus { Status = "Other", Error = "Unavailable" }],
            Summary = new LinkSummary { Rvt = 1, CadImports = 2 }
        });
        await Assert.That(data.RvtLinks[0].Path).IsEqualTo(@"C:\Models\A.rvt");
        await Assert.That(data.CadLinks[0].IsLinked).IsFalse();
        await Assert.That(data.Images[0].Error).IsEqualTo("Unavailable");
        await Assert.That(data.Summary.CadImports).IsEqualTo(2);
    }

    [Test]
    public async Task CoordinatorCoordinates_RoundTrip_PreservesOffsets()
    {
        var data = RoundTripCoordinator("shared-coordinates", new SharedCoordinatesData
        {
            ProjectLocations = ["Site"],
            TrueNorthAngleDeg = 30.1,
            ProjectBasePoint = new CoordinatePoint { EastWestMm = 12.3 },
            SharedSiteFromLinks = [new LinkSharedSite { HasOffset = true, OffsetMm = new CoordinateOffset { X = 100 } }]
        });
        await Assert.That(data.TrueNorthAngleDeg).IsEqualTo(30.1);
        await Assert.That(data.ProjectBasePoint.Clipped).IsNull();
        await Assert.That(data.SharedSiteFromLinks[0].OffsetMm.X).IsEqualTo(100);
        await Assert.That(data.SharedSiteFromLinks[0].SharedSiteName).IsNull();
    }

    [Test]
    public async Task CoordinatorFill_RoundTrip_PreservesCountersAndSamples()
    {
        var data = RoundTripCoordinator("parameter-fill-check", new ParameterFillData
        {
            Scope = new ParameterFillScope { Categories = ["Walls"], Elements = 3 },
            Parameters = [new ParameterFillItem
            {
                Name = "Mark", Elements = 3, Filled = 1, Empty = 1, Missing = 1,
                StorageTypes = { ["String"] = 2 }, Owner = new ParameterOwnerCounts { Instance = 1, Type = 1 },
                EmptySampleIds = [12], MissingSampleIds = [13],
                ByCategory = [new ParameterCategoryFill { Category = "Walls", Elements = 3, Filled = 1, Empty = 1, Missing = 1 }]
            }]
        });
        await Assert.That(data.Parameters[0].StorageTypes["String"]).IsEqualTo(2);
        await Assert.That(data.Parameters[0].Owner.Type).IsEqualTo(1);
        await Assert.That(data.Parameters[0].MissingSampleIds[0]).IsEqualTo(13);
        await Assert.That(data.Parameters[0].ByCategory[0].Empty).IsEqualTo(1);
    }

    [Test]
    public async Task Serialize_PostCommitVerificationError_RoundTripsErrorAndOmitsAfter()
    {
        var error = "Post-commit verification failed: Element is unavailable.";
        var response = CommandResponse<ActionResultData>.Ok("move", new ActionResultData
        {
            Verification = new ActionVerification { Error = error, After = null }
        }, 1);
        var serialized = CommandResponseJsonSerializer.Serialize(response);
        using var json = JsonDocument.Parse(serialized);
        var verification = json.RootElement.GetProperty("data").GetProperty("verification");
        await Assert.That(json.RootElement.GetProperty("success").GetBoolean()).IsTrue();
        await Assert.That(verification.GetProperty("error").GetString()).IsEqualTo(error);
        await Assert.That(verification.TryGetProperty("after", out _)).IsFalse();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(serialized));
        var serializer = new DataContractJsonSerializer(typeof(CommandResponse<ActionResultData>));
        var restored = (CommandResponse<ActionResultData>)serializer.ReadObject(stream)!;
        await Assert.That(restored.Success).IsTrue();
        await Assert.That(restored.Data!.Verification!.Error).IsEqualTo(error);
        await Assert.That(restored.Data.Verification.After).IsNull();
    }

    [Test]
    public async Task Serialize_VerifiedBatch_RoundTripsFactsAndFalseFlags()
    {
        var verification = new ActionVerification
        {
            Before = new ActionFacts { Id = 1, Parameter = "Comments", ParameterId = "ALL_MODEL_INSTANCE_COMMENTS", Value = "", StorageType = "String", Owner = "instance" },
            After = new ActionFacts { Id = 1, Parameter = "Comments", ParameterId = "ALL_MODEL_INSTANCE_COMMENTS", Value = "Reviewed", StorageType = "String", Owner = "instance" },
            Changed = [1]
        };
        var data = new ActionResultData
        {
            DryRun = false,
            Committed = false,
            FailedStep = 1,
            UndoName = "MCP (client): Ran a batch of 2 steps in A",
            RolledBack = true,
            Steps = [
                new BatchStepResult { Index = 0, Command = "set-parameter", Success = true, RolledBack = true,
                    Data = new ActionResultData { DryRun = false, Verification = verification, RolledBack = true } },
                new BatchStepResult { Index = 1, Command = "delete", Success = false, Error = "Element not found." }
            ]
        };
        var response = CommandResponse<ActionResultData>.Ok("batch", data, 1);
        var serialized = CommandResponseJsonSerializer.Serialize(response);
        using var json = JsonDocument.Parse(serialized);
        var payload = json.RootElement.GetProperty("data");
        await Assert.That(payload.GetProperty("dryRun").GetBoolean()).IsFalse();
        await Assert.That(payload.GetProperty("committed").GetBoolean()).IsFalse();
        await Assert.That(payload.GetProperty("steps")[0].GetProperty("index").GetInt32()).IsEqualTo(0);
        await Assert.That(payload.GetProperty("steps")[0].GetProperty("data").GetProperty("verification").GetProperty("before").GetProperty("parameterId").GetString()).IsEqualTo("ALL_MODEL_INSTANCE_COMMENTS");
        await Assert.That(payload.GetProperty("steps")[0].GetProperty("data").GetProperty("verification").GetProperty("after").GetProperty("parameterId").GetString()).IsEqualTo("ALL_MODEL_INSTANCE_COMMENTS");
        await Assert.That(payload.GetProperty("steps")[1].GetProperty("success").GetBoolean()).IsFalse();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(serialized));
        var serializer = new DataContractJsonSerializer(typeof(CommandResponse<ActionResultData>));
        var restored = (CommandResponse<ActionResultData>)serializer.ReadObject(stream)!;
        await Assert.That(restored.Data!.Steps![0].Data!.Verification!.Before!.Value).IsEqualTo("");
        await Assert.That(restored.Data.Steps[0].Data!.Verification!.After!.Owner).IsEqualTo("instance");
        await Assert.That(restored.Data.Steps[0].Data!.Verification!.Changed!).IsEquivalentTo(new long[] { 1 });
        await Assert.That(restored.Data.Steps[1].Error).IsEqualTo("Element not found.");
        data.FailedStep = null;
        using var successJson = Parse(response);
        await Assert.That(successJson.RootElement.GetProperty("data").GetProperty("failedStep").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task Serialize_DocumentInfo_PreservesEnvelopeAndData()
    {
        var response = CommandResponse<DocumentInfoData>.Ok(
            "document-info",
            new DocumentInfoData
            {
                FileName = "Sample Model.rvt",
                RevitVersion = "2024",
                IsWorkshared = true,
                ViewCount = 84,
                Levels = { new DocumentLevelInfo { Name = "Level 1", ElevationMm = 0, RoomCount = 12 } },
                AreaSchemes =
                {
                    new DocumentAreaSchemeInfo { Name = "Gross", IsGrossBuildingArea = true, AreaCount = 5 }
                },
                Worksets = { new DocumentWorksetInfo { Name = "Shared Levels and Grids", Kind = "UserWorkset", IsOpen = true } }
            },
            31);
        response.Responder = new ResponderInfo
        {
            DocumentName = "Sample Model.rvt",
            DocumentPath = @"C:\\Models\\Sample Model.rvt",
            ProcessId = 4242,
            RevitVersion = "2024"
        };

        using var json = Parse(response);

        await AssertSuccess(json.RootElement, "document-info");
        await Assert.That(json.RootElement.GetProperty("data").GetProperty("viewCount").GetInt32()).IsEqualTo(84);
        var responder = json.RootElement.GetProperty("responder");
        await Assert.That(responder.GetProperty("documentName").GetString()).IsEqualTo("Sample Model.rvt");
        await Assert.That(responder.GetProperty("processId").GetInt32()).IsEqualTo(4242);
    }

    [Test]
    public async Task Serialize_ListViews_PreservesPreparedView()
    {
        var response = CommandResponse<ViewListData>.Ok(
            "list-views",
            new ViewListData
            {
                Processed = 1,
                Total = 1,
                Views =
                {
                    new ViewListItem
                    {
                        Id = 11,
                        Name = "Level 1 Plan",
                        Type = "FloorPlan",
                        Level = "Level 1",
                        Scale = 100,
                        Template = "Floor Plan Template"
                    }
                }
            },
            45,
            "Element counts were not calculated.");

        using var json = Parse(response);

        await AssertSuccess(json.RootElement, "list-views");
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("elementPresenceMethod").GetString()).IsEqualTo("not-read");
        await Assert.That(data.GetProperty("processed").GetInt32()).IsEqualTo(1);
        await Assert.That(data.GetProperty("total").GetInt32()).IsEqualTo(1);
        await Assert.That(data.GetProperty("views")[0].TryGetProperty("hasElements", out _)).IsFalse();
    }

    [Test]
    public async Task Ping_CreatesSuccessWithoutDocumentData()
    {
        var response = ReadCommandResponseFactory.Ping(3);

        using var json = Parse(response);
        var root = json.RootElement;

        await AssertSuccess(root, "ping");
        await Assert.That(root.GetProperty("data").GetString()).IsEqualTo("pong");
        await Assert.That(root.GetProperty("elapsedMs").GetInt64()).IsEqualTo(3);
    }

    [Test]
    public async Task Ping_ReportsEffectivePolicyOnlyWhenPresent()
    {
        using var withPolicy = Parse(ReadCommandResponseFactory.Ping(1, new Dictionary<string, string> { ["readOnly"] = "true" }));
        using var withoutPolicy = Parse(ReadCommandResponseFactory.Ping(1, new Dictionary<string, string>()));

        await Assert.That(withPolicy.RootElement.GetProperty("policy").GetProperty("readOnly").GetString()).IsEqualTo("true");
        await Assert.That(withoutPolicy.RootElement.TryGetProperty("policy", out _)).IsFalse();
    }

    [Test]
    public async Task Serialize_ViewSummary_PreservesCategoriesWithoutElements()
    {
        var response = CommandResponse<ViewSummaryData>.Ok(
            "view-summary",
            new ViewSummaryData
            {
                Header = new ViewHeader { Name = "Level 1 Plan", Type = "FloorPlan", Scale = 100, ElementCount = 21 },
                Categories = { new ViewCategorySummary { Category = "Walls", Count = 12, DifferentTypes = 3 } }
            },
            120);

        using var json = Parse(response);

        await AssertSuccess(json.RootElement, "view-summary");
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("categories")[0].GetProperty("count").GetInt32()).IsEqualTo(12);
        await Assert.That(data.TryGetProperty("elements", out _)).IsFalse();
    }

    [Test]
    public async Task Serialize_ViewElements_PreservesPagination()
    {
        var response = CommandResponse<ViewElementsData>.Ok(
            "view-elements",
            new ViewElementsData
            {
                View = "Level 1 Plan",
                Categories = { "Walls" },
                Offset = 10,
                Limit = 1,
                Total = 12,
                HasMore = true,
                Elements = { new ViewElementDump { Id = 11327511, Category = "Walls" } }
            },
            18);

        using var json = Parse(response);

        await AssertSuccess(json.RootElement, "view-elements");
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("total").GetInt32()).IsEqualTo(12);
        await Assert.That(data.GetProperty("hasMore").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task Serialize_ElementDetails_PreservesInstanceAndTypeParameters()
    {
        var response = CommandResponse<ElementDetailsData>.Ok(
            "element-details",
            new ElementDetailsData
            {
                Element = new ViewElementDump { Id = 11327511, Category = "Walls" },
                Parameters =
                {
                    new ElementParameterDetail
                    {
                        Name = "Length",
                        StorageType = "Double",
                        HasValue = true,
                        MetricValue = 2500,
                        MetricUnit = "mm"
                    }
                },
                TypeElement = new ElementTypeDetails
                {
                    Id = 42,
                    Family = "Basic Wall",
                    Name = "Wall Type A",
                    Parameters = { new ElementParameterDetail { Name = "Thickness", StorageType = "Double", HasValue = true } }
                },
                Warnings = { new ElementWarningInfo { Text = "Room is not enclosed.", Severity = "Warning" } },
                Room = new RoomDetails
                {
                    Level = "Level 1",
                    AreaM2 = 12.5,
                    VolumeM3 = 37.5,
                    Boundaries =
                    {
                        new RoomBoundaryLoop
                        {
                            Segments = { new RoomBoundarySegment { ElementId = 7, LengthMm = 2500 } }
                        }
                    }
                }
            },
            8);

        using var json = Parse(response);

        await AssertSuccess(json.RootElement, "element-details");
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("parameters")[0].GetProperty("metricValue").GetDouble()).IsEqualTo(2500);
        await Assert.That(data.GetProperty("typeElement").GetProperty("parameters").GetArrayLength()).IsEqualTo(1);
        await Assert.That(data.GetProperty("warnings").GetArrayLength()).IsEqualTo(1);
        await Assert.That(data.GetProperty("room").GetProperty("areaM2").GetDouble()).IsEqualTo(12.5);
    }

    [Test]
    public async Task Serialize_QueryElements_PreservesDynamicRequestedFields()
    {
        var response = CommandResponse<QueryElementsData>.Ok(
            "query-elements",
            new QueryElementsData
            {
                Offset = 0,
                Limit = 100,
                Total = 1,
                Fields = { "category", "Building Number" },
                Elements =
                {
                    new QueryElementItem
                    {
                        Id = 17,
                        Values =
                        {
                            ["category"] = new QueryFieldValue { HasValue = true, Value = "Rooms" },
                            ["Building Number"] = new QueryFieldValue { HasValue = false, Source = "instance" }
                        }
                    }
                }
            },
            12);

        using var json = Parse(response);
        var values = json.RootElement.GetProperty("data").GetProperty("elements")[0].GetProperty("values");

        await Assert.That(values.GetProperty("category").GetProperty("value").GetString()).IsEqualTo("Rooms");
        await Assert.That(values.GetProperty("Building Number").GetProperty("hasValue").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task Serialize_AggregateWithoutNumericValues_ReportsResolvedField()
    {
        var response = CommandResponse<AggregateElementsData>.Ok(
            "aggregate-elements",
            new AggregateElementsData
            {
                MatchedElements = 1,
                GroupBy = { "level" },
                NumericField = "Area",
                NumericFieldFound = true,
                Groups =
                {
                    new AggregateGroup
                    {
                        Keys = { ["level"] = "Level 1" },
                        Count = 1,
                        NumericCount = 0
                    }
                }
            },
            9);

        using var json = Parse(response);
        var data = json.RootElement.GetProperty("data");

        await Assert.That(data.GetProperty("numericFieldFound").GetBoolean()).IsTrue();
        await Assert.That(data.GetProperty("groups")[0].GetProperty("numericCount").GetInt32()).IsEqualTo(0);
        await Assert.That(data.GetProperty("groups")[0].TryGetProperty("sum", out _)).IsFalse();
    }

    [Test]
    public async Task Serialize_ViewWarnings_PreservesDocumentScopeMatch()
    {
        var response = CommandResponse<ViewWarningsData>.Ok(
            "view-warnings",
            new ViewWarningsData
            {
                View = "Level 1 Plan",
                MatchingNote = "Matching uses elements.",
                Warnings =
                {
                    new ViewWarningInfo
                    {
                        Text = "Highlighted walls overlap.",
                        Severity = "Warning",
                        HasElementsOnView = true,
                        Elements = { new ViewWarningElementInfo { Id = 17, PresentOnView = true } }
                    }
                }
            },
            16);

        using var json = Parse(response);

        await AssertSuccess(json.RootElement, "view-warnings");
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("scope").GetString()).IsEqualTo("view-elements");
        await Assert.That(data.GetProperty("warnings")[0]
            .GetProperty("hasElementsOnView").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task Serialize_ExportView_PreservesFileAndViewMetadata()
    {
        var response = CommandResponse<ViewExportData>.Ok(
            "export-view",
            new ViewExportData
            {
                FileName = "view_20260817_120000_000_42.png",
                Width = 1600,
                Height = 900,
                SizeBytes = 123456,
                ViewName = "Level 1 Plan",
                ViewType = "FloorPlan"
            },
            812);

        using var json = Parse(response);
        var data = json.RootElement.GetProperty("data");

        await AssertSuccess(json.RootElement, "export-view");
        await Assert.That(data.GetProperty("width").GetInt32()).IsEqualTo(1600);
        await Assert.That(data.GetProperty("sizeBytes").GetInt64()).IsEqualTo(123456);
        await Assert.That(data.GetProperty("viewType").GetString()).IsEqualTo("FloorPlan");
    }

    [Test]
    [Arguments("3d")]
    [Arguments("plan")]
    public async Task Serialize_CaptureElements_PreservesFileMissingIdsAndMode(string mode)
    {
        var response = CommandResponse<ElementCaptureData>.Ok(
            "capture-elements",
            new ElementCaptureData
            {
                FileName = "capture_20261004_120000_000.png",
                Width = 1600,
                Height = 900,
                SizeBytes = 123456,
                ElementCount = 2,
                MissingIds = new List<long> { 17, 4294967296 },
                Mode = mode
            },
            812);

        using var json = Parse(response);
        var data = json.RootElement.GetProperty("data");

        await Assert.That(json.RootElement.GetProperty("command").GetString()).IsEqualTo("capture-elements");
        await Assert.That(json.RootElement.GetProperty("success").GetBoolean()).IsTrue();
        await Assert.That(json.RootElement.GetProperty("partial").GetBoolean()).IsTrue();
        await Assert.That(json.RootElement.TryGetProperty("data", out _)).IsTrue();
        await Assert.That(json.RootElement.TryGetProperty("elapsedMs", out _)).IsTrue();
        await Assert.That(json.RootElement.GetProperty("skippedCount").GetInt32()).IsEqualTo(2);
        await Assert.That(json.RootElement.GetProperty("skipped").GetArrayLength()).IsEqualTo(2);
        await Assert.That(data.GetProperty("fileName").GetString()).IsEqualTo("capture_20261004_120000_000.png");
        await Assert.That(data.GetProperty("width").GetInt32()).IsEqualTo(1600);
        await Assert.That(data.GetProperty("height").GetInt32()).IsEqualTo(900);
        await Assert.That(data.GetProperty("sizeBytes").GetInt64()).IsEqualTo(123456);
        await Assert.That(data.GetProperty("elementCount").GetInt32()).IsEqualTo(2);
        await Assert.That(data.GetProperty("missingIds").GetArrayLength()).IsEqualTo(2);
        await Assert.That(data.GetProperty("missingIds")[0].GetInt64()).IsEqualTo(17);
        await Assert.That(data.GetProperty("missingIds")[1].GetInt64()).IsEqualTo(4294967296);
        await Assert.That(data.GetProperty("mode").GetString()).IsEqualTo(mode);
    }

    [Test]
    public async Task Serialize_MissingView_ReturnsReadableFailureWithoutData()
    {
        var response = CommandResponse<ViewSummaryData>.ViewNotFound("view-summary", "Missing View", 2);

        using var json = Parse(response);
        var root = json.RootElement;

        await Assert.That(root.GetProperty("success").GetBoolean()).IsFalse();
        await Assert.That(root.GetProperty("message").GetString()).Contains("was not found");
        await Assert.That(root.TryGetProperty("data", out _)).IsFalse();
    }

    [Test]
    [Arguments("export-view", true)]
    [Arguments("view-summary", false)]
    public async Task MissingViewOfAnExportPointsToUnfinishedJobs(string command, bool expected)
    {
        var response = CommandResponse<ViewExportData>.ViewNotFound(command, "New View", 2);
        await Assert.That(response.Message!.Contains("still running or waiting for confirmation")).IsEqualTo(expected);
    }

    [Test]
    public async Task Serialize_InvalidElementId_ReturnsReadableFailureWithoutData()
    {
        var response = CommandResponse<ElementDetailsData>.ElementNotFound("element-details", 999, 1);

        using var json = Parse(response);
        var root = json.RootElement;

        await Assert.That(root.GetProperty("command").GetString()).IsEqualTo("element-details");
        await Assert.That(root.GetProperty("success").GetBoolean()).IsFalse();
        await Assert.That(root.GetProperty("message").GetString()).Contains("999");
    }

    [Test]
    public async Task Serialize_PartialResult_MarksEnvelopeAndPreservesData()
    {
        var response = CommandResponse<ViewElementsData>.PartialResult(
            "view-elements",
            new ViewElementsData
            {
                View = "Level 1 Plan",
                Processed = 1,
                Elements = { new ViewElementDump { Id = 17 } }
            },
            "Processing interrupted.",
            2500);

        using var json = Parse(response);
        var root = json.RootElement;

        await Assert.That(root.GetProperty("success").GetBoolean()).IsFalse();
        await Assert.That(root.GetProperty("partial").GetBoolean()).IsTrue();
        await Assert.That(root.GetProperty("data").GetProperty("processed").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task Execute_WhenPreProcessingThrows_WritesFailureResponseFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"RevitModelMcp-tests-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "response.json");
        try
        {
            CommandResponseJsonFile.Execute(
                path,
                "failing-command",
                _ => throw new InvalidOperationException("test failure"),
                "job-24");

            await Assert.That(File.Exists(path)).IsTrue();
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var root = json.RootElement;
            await Assert.That(root.GetProperty("success").GetBoolean()).IsFalse();
            await Assert.That(root.GetProperty("partial").GetBoolean()).IsFalse();
            await Assert.That(root.GetProperty("message").GetString()).Contains("test failure");
            await Assert.That(root.GetProperty("correlationId").GetString()).IsEqualTo("job-24");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Serialize_Show_PreservesFalseViewOpenedAndSuppressedDialogs(bool viewOpened)
    {
        var response = CommandResponse<string>.Ok("show", "done", 1);
        response.ActiveView = "Level 5 Plan";
        response.ViewOpened = viewOpened;
        response.DialogsSuppressed = ["Continue?"];
        using var json = Parse(response);
        await Assert.That(json.RootElement.GetProperty("viewOpened").GetBoolean()).IsEqualTo(viewOpened);
        await Assert.That(json.RootElement.GetProperty("activeView").GetString()).IsEqualTo("Level 5 Plan");
        await Assert.That(json.RootElement.GetProperty("dialogsSuppressed")[0].GetString()).IsEqualTo("Continue?");
    }

    [Test]
    public async Task Serialize_ElementDetails_PreservesPointBoundingBoxAndRoomCenter()
    {
        var data = new ElementDetailsData
        {
            Location = new ElementLocationData { Type = "point", XMm = 0, YMm = -123.4, ZMm = 5000 },
            BoundingBox = new ElementBoundingBoxData
            {
                MinMm = [-1000, -500, 5000],
                MaxMm = [1000, 500, 8000],
                CenterMm = [0, 0, 6500]
            },
            RoomCenterMm = [0, -123.4, 5000]
        };
        using var json = Parse(CommandResponse<ElementDetailsData>.Ok("element-details", data, 1));
        var geometry = json.RootElement.GetProperty("data");
        var location = geometry.GetProperty("location");
        await Assert.That(location.GetProperty("type").GetString()).IsEqualTo("point");
        await Assert.That(location.GetProperty("xMm").GetDouble()).IsEqualTo(0);
        await Assert.That(location.GetProperty("yMm").GetDouble()).IsEqualTo(-123.4);
        await Assert.That(location.GetProperty("zMm").GetDouble()).IsEqualTo(5000);
        await Assert.That(location.TryGetProperty("startMm", out _)).IsFalse();
        await Assert.That(location.TryGetProperty("lengthMm", out _)).IsFalse();
        await Assert.That(geometry.GetProperty("roomCenterMm")[1].GetDouble()).IsEqualTo(-123.4);
        var bounds = geometry.GetProperty("boundingBox");
        await Assert.That(bounds.GetProperty("minMm")[0].GetDouble()).IsEqualTo(-1000);
        await Assert.That(bounds.GetProperty("maxMm")[2].GetDouble()).IsEqualTo(8000);
        await Assert.That(bounds.GetProperty("centerMm")[2].GetDouble()).IsEqualTo(6500);
    }

    [Test]
    public async Task Serialize_QueryElements_PreservesCurveGeometryAndOmitsUnavailableFields()
    {
        var data = new QueryElementsData
        {
            Elements =
            [
                new QueryElementItem
                {
                    Id = 17,
                    Location = new ElementLocationData { Type = "curve", StartMm = [0, 10.1, 0], EndMm = [1000.2, 10.1, 0], LengthMm = 1000.2 },
                    BoundingBox = new ElementBoundingBoxData { MinMm = [0, 0, 0], MaxMm = [1000.2, 200, 3000], CenterMm = [500.1, 100, 1500] }
                },
                new QueryElementItem { Id = 18 },
                new QueryElementItem { Id = 19, Location = new ElementLocationData { Type = "point", XMm = 0, YMm = 0, ZMm = 0 }, RoomCenterMm = [0, 0, 0] }
            ]
        };
        using var json = Parse(CommandResponse<QueryElementsData>.Ok("query-elements", data, 1));
        var elements = json.RootElement.GetProperty("data").GetProperty("elements");
        var location = elements[0].GetProperty("location");
        await Assert.That(location.GetProperty("type").GetString()).IsEqualTo("curve");
        await Assert.That(location.GetProperty("startMm")[1].GetDouble()).IsEqualTo(10.1);
        await Assert.That(location.GetProperty("endMm")[0].GetDouble()).IsEqualTo(1000.2);
        await Assert.That(location.GetProperty("lengthMm").GetDouble()).IsEqualTo(1000.2);
        await Assert.That(location.TryGetProperty("xMm", out _)).IsFalse();
        await Assert.That(elements[0].TryGetProperty("roomCenterMm", out _)).IsFalse();
        await Assert.That(elements[0].GetProperty("boundingBox").GetProperty("centerMm")[0].GetDouble()).IsEqualTo(500.1);
        await Assert.That(elements[1].TryGetProperty("location", out _)).IsFalse();
        await Assert.That(elements[1].TryGetProperty("boundingBox", out _)).IsFalse();
        await Assert.That(elements[1].TryGetProperty("roomCenterMm", out _)).IsFalse();
        await Assert.That(elements[2].GetProperty("roomCenterMm")[0].GetDouble()).IsEqualTo(0);

        using var missing = Parse(CommandResponse<ElementDetailsData>.Ok("element-details", new ElementDetailsData(), 1));
        await Assert.That(missing.RootElement.GetProperty("data").TryGetProperty("location", out _)).IsFalse();
        await Assert.That(missing.RootElement.GetProperty("data").TryGetProperty("boundingBox", out _)).IsFalse();
        await Assert.That(missing.RootElement.TryGetProperty("viewOpened", out _)).IsFalse();
    }

    [Test]
    public async Task Serialize_Jobs_PreservesListWithoutCancellation()
    {
        var response = CommandResponse<JobListData>.Ok("jobs", new JobListData
        {
            Jobs =
            [
                new JobSummary
                {
                    JobId = "read-job",
                    ClientName = "reader",
                    Command = "view-elements",
                    State = "running",
                    Position = 0,
                    AgeMs = 250
                }
            ]
        }, 0);

        using var json = Parse(response);
        await AssertSuccess(json.RootElement, "jobs");
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.TryGetProperty("cancellation", out _)).IsFalse();
        var jobs = data.GetProperty("jobs");
        await Assert.That(jobs.GetArrayLength()).IsEqualTo(1);
        var job = jobs[0];
        await Assert.That(job.GetProperty("jobId").GetString()).IsEqualTo("read-job");
        await Assert.That(job.GetProperty("clientName").GetString()).IsEqualTo("reader");
        await Assert.That(job.GetProperty("command").GetString()).IsEqualTo("view-elements");
        await Assert.That(job.GetProperty("state").GetString()).IsEqualTo("running");
        await Assert.That(job.GetProperty("position").GetInt32()).IsEqualTo(0);
        await Assert.That(job.GetProperty("ageMs").GetInt64()).IsEqualTo(250);
    }

    private static JsonDocument Parse<T>(CommandResponse<T> response)
    {
        return JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));
    }

    private static async Task AssertSuccess(JsonElement root, string command)
    {
        await Assert.That(root.GetProperty("command").GetString()).IsEqualTo(command);
        await Assert.That(root.GetProperty("success").GetBoolean()).IsTrue();
        await Assert.That(root.GetProperty("partial").GetBoolean()).IsFalse();
        await Assert.That(root.TryGetProperty("data", out _)).IsTrue();
        await Assert.That(root.TryGetProperty("elapsedMs", out _)).IsTrue();
    }

    [System.Runtime.Serialization.DataContract]
    public sealed class NumericPayload
    {
        [System.Runtime.Serialization.DataMember(Name = "nan")] public double Nan { get; set; }
        [System.Runtime.Serialization.DataMember(Name = "posInf")] public double PosInf { get; set; }
        [System.Runtime.Serialization.DataMember(Name = "negInf")] public double NegInf { get; set; }
        [System.Runtime.Serialization.DataMember(Name = "single")] public float Single { get; set; }
        [System.Runtime.Serialization.DataMember(Name = "nullableNan")] public double? NullableNan { get; set; }
        [System.Runtime.Serialization.DataMember(Name = "nullableFinite")] public double? NullableFinite { get; set; }
        [System.Runtime.Serialization.DataMember(Name = "finite")] public double Finite { get; set; }
        [System.Runtime.Serialization.DataMember(Name = "list")] public List<double> List { get; set; } = [];
        [System.Runtime.Serialization.DataMember(Name = "map")] public Dictionary<string, double> Map { get; set; } = [];
        [System.Runtime.Serialization.DataMember(Name = "text")] public string Text { get; set; } = "";
    }

    [Test]
    public async Task NonFiniteNumbers_SerializeAsNullAndFiniteValuesSurvive()
    {
        var payload = new NumericPayload
        {
            Nan = double.NaN,
            PosInf = double.PositiveInfinity,
            NegInf = double.NegativeInfinity,
            Single = float.NaN,
            NullableNan = double.PositiveInfinity,
            NullableFinite = 2.5,
            Finite = 1.25,
            List = [1, double.NaN, double.NegativeInfinity, 3.5],
            Map = new Dictionary<string, double> { ["a"] = double.PositiveInfinity, ["b"] = 4 },
            Text = "ok"
        };
        var text = CommandResponseJsonSerializer.Serialize(CommandResponse<NumericPayload>.Ok("probe", payload, 1));
        using var json = JsonDocument.Parse(text);
        var data = json.RootElement.GetProperty("data");
        foreach (var name in new[] { "nan", "posInf", "negInf", "single" })
            await Assert.That(data.GetProperty(name).ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(data.GetProperty("nullableNan").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(data.GetProperty("nullableFinite").GetDouble()).IsEqualTo(2.5);
        await Assert.That(data.GetProperty("finite").GetDouble()).IsEqualTo(1.25);
        var list = data.GetProperty("list").EnumerateArray().ToArray();
        await Assert.That(list[0].GetDouble()).IsEqualTo(1d);
        await Assert.That(list[1].ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(list[2].ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(list[3].GetDouble()).IsEqualTo(3.5);
        await Assert.That(data.GetProperty("map").GetProperty("a").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(data.GetProperty("map").GetProperty("b").GetDouble()).IsEqualTo(4d);
        await Assert.That(data.GetProperty("text").GetString()).IsEqualTo("ok");
    }

    [Test]
    [Arguments("NaN")]
    [Arguments("INF")]
    [Arguments("-INF")]
    [Arguments("Infinity")]
    public async Task StringsResemblingNonFiniteNumbers_StayStrings(string value)
    {
        var payload = new NumericPayload { Text = value, Nan = double.NaN, List = [double.NaN] };
        var text = CommandResponseJsonSerializer.Serialize(CommandResponse<NumericPayload>.Ok("probe", payload, 1));
        using var json = JsonDocument.Parse(text);
        var data = json.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("text").ValueKind).IsEqualTo(JsonValueKind.String);
        await Assert.That(data.GetProperty("text").GetString()).IsEqualTo(value);
        await Assert.That(data.GetProperty("nan").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task ExecuteCodeReturnValue_NonFiniteNumbersBecomeNull()
    {
        var response = CommandResponse<ActionResultData>.Ok("execute-code", new ActionResultData
        {
            ReturnValue = new object?[] { double.NaN, double.PositiveInfinity, 1.5, "NaN" }
        }, 1);
        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));
        var items = json.RootElement.GetProperty("data").GetProperty("returnValue").EnumerateArray().ToArray();
        await Assert.That(items[0].ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(items[1].ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(items[2].GetDouble()).IsEqualTo(1.5);
        await Assert.That(items[3].GetString()).IsEqualTo("NaN");
    }
}
