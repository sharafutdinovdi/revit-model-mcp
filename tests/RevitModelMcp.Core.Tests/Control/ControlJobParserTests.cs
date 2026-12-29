using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ControlJobParserTests
{
    [Test]
    public async Task Parse_ListSheets_DefaultsAndAddressing()
    {
        var parsed = ControlJobParser.Parse("""{"command":"list-sheets","targetDocument":" Model ","targetProcessId":42}""");
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.ListSheets);
        await Assert.That(parsed.Offset).IsEqualTo(0);
        await Assert.That(parsed.Limit).IsEqualTo(200);
        await Assert.That(parsed.IncludeUnplacedViews).IsTrue();
        await Assert.That(parsed.TargetDocument).IsEqualTo("Model");
        await Assert.That(parsed.TargetProcessId).IsEqualTo(42);
        var explicitPage = ControlJobParser.Parse("""{"command":"list-sheets","offset":200,"limit":5000,"includeUnplacedViews":false}""");
        await Assert.That(explicitPage.Kind).IsEqualTo(ControlJobKind.ListSheets);
        await Assert.That(explicitPage.Offset).IsEqualTo(200);
        await Assert.That(explicitPage.Limit).IsEqualTo(5000);
        await Assert.That(explicitPage.IncludeUnplacedViews).IsFalse();
    }

    [Test]
    [Arguments("\"offset\":-1")]
    [Arguments("\"limit\":0")]
    [Arguments("\"limit\":5001")]
    [Arguments("\"includeUnplacedViews\":\"invalid\"")]
    public async Task Parse_ListSheets_RejectsInvalidArguments(string fields)
    {
        var parsed = ControlJobParser.Parse("{\"command\":\"list-sheets\"," + fields + "}");
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.Invalid);
    }

    [Test]
    public async Task Parse_ApiLookup_DefaultsAndAddressing()
    {
        var parsed = ControlJobParser.Parse("""{"command":"api-lookup","query":" Document ","targetDocument":" Model ","targetProcessId":42}""");
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.ApiLookup);
        await Assert.That(parsed.ApiLookup).IsEqualTo(new ApiLookupRequest("Document"));
        await Assert.That(parsed.TargetDocument).IsEqualTo("Model");
        await Assert.That(parsed.TargetProcessId).IsEqualTo(42);
        var explicitRequest = ControlJobParser.Parse("""{"command":"api-lookup","query":"Element.Id","kind":"member","limit":100,"includeInherited":true,"includeObsolete":false}""");
        await Assert.That(explicitRequest.ApiLookup).IsEqualTo(new ApiLookupRequest("Element.Id", "member", 100, true, false));
    }

    [Test]
    public async Task Parse_ApiLookup_RejectsInvalidFields()
    {
        foreach (var fields in new[]
        {
            "", "\"query\":\"\"", "\"query\":\" \"", "\"query\":\"" + new string('x', 201) + "\"",
            "\"query\":\"Element\",\"kind\":\"unknown\"", "\"query\":\"Element\",\"limit\":0",
            "\"query\":\"Element\",\"limit\":101", "\"query\":\"Element\",\"includeInherited\":\"invalid\""
        })
        {
            var parsed = ControlJobParser.Parse("{\"command\":\"api-lookup\"" + (fields.Length > 0 ? "," + fields : "") + "}");
            await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.Invalid);
            await Assert.That(parsed.Error).IsNotNull();
        }
        var boundary = ControlJobParser.Parse("{\"command\":\"api-lookup\",\"query\":\"" + new string('x', 200) + "\",\"limit\":1}");
        await Assert.That(boundary.Kind).IsEqualTo(ControlJobKind.ApiLookup);
    }

    [Test]
    public async Task Parse_CaptureElements_DefaultsAndTarget()
    {
        var parsed = ControlJobParser.Parse("""
            {"command":"capture-elements","elementIds":[10,20,10],"targetDocument":" Model ","targetProcessId":123}
            """);
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.CaptureElements);
        await Assert.That(parsed.ElementIds.ToArray()).IsEquivalentTo(new long[] { 10, 20 });
        await Assert.That(parsed.PixelSize).IsEqualTo(1600);
        await Assert.That(parsed.PaddingMm).IsEqualTo(1500);
        await Assert.That(parsed.Mode).IsEqualTo("3d");
        await Assert.That(parsed.CameraCoordinateBase).IsEqualTo("shared");
        await Assert.That(parsed.TargetDocument).IsEqualTo("Model");
        await Assert.That(parsed.TargetProcessId).IsEqualTo(123);
        var plan = ControlJobParser.Parse("""
            {"command":"capture-elements","elementIds":[10],"pixelSize":4000,"paddingMm":0,"mode":"plan","cameraCoordinateBase":"internal"}
            """);
        await Assert.That(plan.Kind).IsEqualTo(ControlJobKind.CaptureElements);
        await Assert.That(plan.Mode).IsEqualTo("plan");
        await Assert.That(plan.PaddingMm).IsEqualTo(0);
        await Assert.That(plan.CameraCoordinateBase).IsEqualTo("internal");
    }

    [Test]
    public async Task Parse_CaptureElements_RejectsInvalidFields()
    {
        foreach (var fields in new[]
        {
            "", "\"elementIds\":[]", "\"elementIds\":[0]", "\"elementIds\":[-1]",
            "\"elementIds\":[1],\"pixelSize\":0", "\"elementIds\":[1],\"pixelSize\":31", "\"elementIds\":[1],\"pixelSize\":4001",
            "\"elementIds\":[1],\"paddingMm\":-1", "\"elementIds\":[1],\"paddingMm\":20001",
            "\"elementIds\":[1],\"mode\":\"section\"",
            "\"elementIds\":[1],\"cameraCoordinateBase\":\"project\"",
            "\"elementIds\":[1],\"mode\":\"\""
        })
        {
            var content = fields.Length == 0 ? "\"command\":\"capture-elements\"" : "\"command\":\"capture-elements\"," + fields;
            var parsed = ControlJobParser.Parse("{" + content + "}");
            await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.Invalid);
            await Assert.That(parsed.Error).IsNotNull();
        }
        var excessive = ControlJobParseResult.FromContract(new ControlJobContract
        {
            Command = "capture-elements",
            ElementIds = Enumerable.Range(1, 501).Select(value => (long)value).ToList()
        });
        await Assert.That(excessive.Kind).IsEqualTo(ControlJobKind.Invalid);
        var boundary = ControlJobParseResult.FromContract(new ControlJobContract
        {
            Command = "capture-elements",
            ElementIds = Enumerable.Range(1, 500).Select(value => (long)value).ToList(),
            PaddingMm = 20000,
            PixelSize = 32
        });
        await Assert.That(boundary.Kind).IsEqualTo(ControlJobKind.CaptureElements);
    }

    [Test]
    public async Task Parse_ModelSnapshot_PreservesOrderedRulesAndDocument()
    {
        var absent = ControlJobParser.Parse("""{"command":"model-snapshot"}""");
        var empty = ControlJobParser.Parse("""{"command":"model-snapshot","parameterRules":[]}""");
        await Assert.That(absent.Kind).IsEqualTo(ControlJobKind.ModelSnapshot);
        await Assert.That(absent.ParameterRules.Count).IsEqualTo(0);
        await Assert.That(empty.ParameterRules.Count).IsEqualTo(0);
        var parsed = ControlJobParser.Parse("""
            {"command":"model-snapshot","targetDocument":" Background ",
             "parameterRules":[{"category":" Walls ","parameter":" Mark "},
                               {"category":" Doors ","parameter":" Comments "}]}
            """);
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.ModelSnapshot);
        await Assert.That(parsed.TargetDocument).IsEqualTo("Background");
        await Assert.That(parsed.ParameterRules.Select(rule => (rule.Category, rule.Parameter)).ToArray())
            .IsEquivalentTo(new[] { ("Walls", "Mark"), ("Doors", "Comments") });
    }

    [Test]
    public async Task Parse_ModelSnapshot_RejectsBlankAndMalformedRules()
    {
        foreach (var rules in new[]
        {
            """[{"category":" ","parameter":"Mark"}]""",
            """[{"category":"Walls","parameter":" "}]""",
            """[{}]""", """[null]""", """["bad"]"""
        })
        {
            var result = ControlJobParser.Parse($$"""{"command":"model-snapshot","parameterRules":{{rules}}}""");
            await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Invalid);
            await Assert.That(result.Error).IsNotNull();
        }
    }

    [Test]
    public async Task Parse_BatchSnapshot_UsesSnapshotRulesAndDistinctCommand()
    {
        var parsed = ControlJobParser.Parse("""
            {"command":"batch-snapshot","path":"C:\\models\\source.rvt","savedInYear":2024,
             "upgradedInMemory":true,"parameterRules":[{"category":" Walls ","parameter":" Mark "}]}
            """);
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.BatchSnapshot);
        await Assert.That(parsed.Command).IsEqualTo("batch-snapshot");
        await Assert.That(parsed.ParameterRules[0].Category).IsEqualTo("Walls");
        await Assert.That(parsed.ParameterRules[0].Parameter).IsEqualTo("Mark");
        await Assert.That(parsed.CoordinatorJob.Path).IsEqualTo(@"C:\models\source.rvt");
        await Assert.That(parsed.CoordinatorJob.SavedInYear).IsEqualTo(2024);
        await Assert.That(parsed.CoordinatorJob.UpgradedInMemory).IsTrue();
        await Assert.That(ControlJobParser.Parse("""{"command":"batch-snapshot","parameterRules":[{}]}""").Kind)
            .IsEqualTo(ControlJobKind.Invalid);
    }
    [Test]
    public async Task Parse_NwcSettingsCheckRejectsUntrustedUncAndDevicePaths()
    {
        foreach (var path in new[] { @"\\srv\share\settings.xml", @"\\?\UNC\srv\share\settings.xml", @"C:\x\..\settings.xml" })
        {
            var job = new ControlJobContract { Command = "nwc-settings-check", SettingsXml = path };
            await Assert.That(ControlJobParseResult.FromContract(job).Kind).IsEqualTo(ControlJobKind.Invalid);
        }
        var allowed = ControlJobParseResult.FromContract(
            new ControlJobContract { Command = "nwc-settings-check", SettingsXml = @"\\SRV\Share\settings.xml" },
            [@"\\srv\share"]);
        await Assert.That(allowed.Kind).IsEqualTo(ControlJobKind.NwcSettingsCheck);
    }

    [Test]
    public async Task PinnedRead_ClaimsJobFileButDocumentMustStillMatchBeforeReading()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"RevitModelMcp-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var jobPath = Path.Combine(directory, "job_test.json");
        const string content = """{"command":"document-info","targetProcessId":42,"targetDocument":"Structural","correlationId":"read-50"}""";
        File.WriteAllText(jobPath, content);
        try
        {
            var job = ControlJobParser.Parse(content);
            await Assert.That(JobTargetMatcher.TryClaim(jobPath, job, "Architectural", "/Models/Architectural.rvt", 42)).IsTrue();
            await Assert.That(File.Exists(jobPath)).IsFalse();
            await Assert.That(JobTargetMatcher.MatchesDocument("Architectural", "/Models/Architectural.rvt", job.TargetDocument!)).IsFalse();
            await Assert.That(job.CorrelationId).IsEqualTo("read-50");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    [Arguments("ping")]
    [Arguments("view-elements")]
    [Arguments("move")]
    [Arguments("unknown-command")]
    public async Task Parse_PreservesCorrelationIdIncludingValidationErrors(string command)
    {
        var result = ControlJobParser.Parse($$"""{"command":"{{command}}","correlationId":"job-24"}""");
        await Assert.That(result.CorrelationId).IsEqualTo("job-24");
        await Assert.That(result.CoordinatorJob.CorrelationId).IsEqualTo("job-24");
    }

    [Test]
    [Arguments("""{"correlationId":"job-24"}""")]
    [Arguments("""{"command":"view-elements","offset":"invalid","correlationId":"job-24"}""")]
    public async Task Parse_InvalidJob_PreservesCorrelationIdForEarlyError(string content)
    {
        var result = ControlJobParser.Parse(content);
        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(result.CorrelationId).IsEqualTo("job-24");
        var response = CommandResponse<object>.Fail(result.Command, result.Error!, 0, result.CorrelationId);
        await Assert.That(response.CorrelationId).IsEqualTo(result.CorrelationId);
    }

    [Test]
    public async Task Parse_LegacyJob_HasNoCorrelationId()
    {
        await Assert.That(ControlJobParser.Parse("""{"command":"ping"}""").CorrelationId).IsNull();
    }

    [Test]
    public async Task Parse_ModelHealth_ReturnsReadCommand()
    {
        var result = ControlJobParser.Parse("""{"command":"model-health"}""");
        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ModelHealth);
        await Assert.That(result.Command).IsEqualTo("model-health");
    }

    [Test]
    public async Task Parse_LinksStatus_ReturnsReadCommand()
    {
        var result = ControlJobParser.Parse("""{"command":"links-status"}""");
        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.LinksStatus);
        await Assert.That(result.Command).IsEqualTo("links-status");
    }

    [Test]
    public async Task Parse_SharedCoordinates_ReturnsReadCommand()
    {
        var result = ControlJobParser.Parse("""{"command":"shared-coordinates"}""");
        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.SharedCoordinates);
        await Assert.That(result.Command).IsEqualTo("shared-coordinates");
    }

    [Test]
    public async Task Parse_ParameterFill_PreservesScopeAndDefaults()
    {
        var result = ControlJobParser.Parse("""
            {"command":"parameter-fill-check","categories":[" Walls "],"parameters":[" Mark "],
             "level":" Level 1 ","workset":" Shell ","view":" Plan "}
            """);
        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ParameterFillCheck);
        await Assert.That(result.CoordinatorJob.Categories![0]).IsEqualTo("Walls");
        await Assert.That(result.CoordinatorJob.Parameters![0]).IsEqualTo("Mark");
        await Assert.That(result.CoordinatorJob.Level).IsEqualTo("Level 1");
        await Assert.That(result.CoordinatorJob.Workset).IsEqualTo("Shell");
        await Assert.That(result.CoordinatorJob.View).IsEqualTo("Plan");
        await Assert.That(result.CoordinatorJob.SampleLimit).IsEqualTo(20);
        await Assert.That(result.CoordinatorJob.IncludeTypes).IsTrue();
    }

    [Test]
    public async Task Parse_ParameterFill_RejectsInvalidBounds()
    {
        foreach (var job in new[]
        {
            new ControlJobContract { Parameters = ["Mark"] },
            new ControlJobContract { Categories = ["Walls"] },
            new ControlJobContract { Categories = [" "], Parameters = ["Mark"] },
            new ControlJobContract { Categories = Enumerable.Range(0, 21).Select(index => index.ToString()).ToList(), Parameters = ["Mark"] },
            new ControlJobContract { Categories = ["Walls"], Parameters = Enumerable.Range(0, 31).Select(index => index.ToString()).ToList() },
            new ControlJobContract { Categories = ["Walls"], Parameters = ["Mark"], SampleLimit = 0 },
            new ControlJobContract { Categories = ["Walls"], Parameters = ["Mark"], SampleLimit = 101 }
        })
        {
            job.Command = "parameter-fill-check";
            await Assert.That(ControlJobParseResult.FromContract(job).Kind).IsEqualTo(ControlJobKind.Invalid);
        }
        var valid = ControlJobParseResult.FromContract(new ControlJobContract
        {
            Command = "parameter-fill-check",
            Categories = ["Walls"],
            Parameters = ["Mark"],
            SampleLimit = 100,
            IncludeTypes = false
        });
        await Assert.That(valid.CoordinatorJob.SampleLimit).IsEqualTo(100);
        await Assert.That(valid.CoordinatorJob.IncludeTypes).IsFalse();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments(" \t\r\n")]
    public async Task Parse_EmptyJob_ReturnsReadableError(string? content)
    {
        var result = ControlJobParser.Parse(content);

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(result.Error).IsEqualTo("The job JSON is empty.");
    }

    [Test]
    [Arguments("{\"command\":\"views-dump\",\"views\":[\"Level 1 Plan\"]}")]
    [Arguments("{\"command\":\"views-dump\",\"views\":[]}")]
    public async Task Parse_ViewsDump_ReturnsUnknownCommand(string content)
    {
        var result = ControlJobParser.Parse(content);

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(result.Command).IsEqualTo("views-dump");
        await Assert.That(result.Error).IsEqualTo("Unknown command: views-dump.");
    }

    [Test]
    public async Task Parse_Jobs_IgnoresLegacyCancellationField()
    {
        var result = ControlJobParser.Parse("""
            {"command":"jobs","cancelJobId":"another-job","jobId":"list-job","clientId":"client"}
            """);

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Jobs);
        await Assert.That(result.Command).IsEqualTo("jobs");
        await Assert.That(result.JobId).IsEqualTo("list-job");
        await Assert.That(result.ClientId).IsEqualTo("client");
        await Assert.That(result.Error).IsNull();
        await Assert.That(typeof(ControlJobParseResult).GetProperty("CancelJobId")).IsNull();
        await Assert.That(typeof(ControlJobContract).GetProperty("CancelJobId")).IsNull();
    }

    [Test]
    public async Task Parse_UnknownCommand_ReturnsReadableError()
    {
        var result = ControlJobParser.Parse("{\"command\":\"explode\",\"views\":[]}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(result.Error).Contains("Unknown command: explode");
    }

    [Test]
    public async Task Parse_DocumentInfo_ReturnsCommand()
    {
        var result = ControlJobParser.Parse("{\"command\":\"document-info\"}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.DocumentInfo);
        await Assert.That(result.Command).IsEqualTo("document-info");
    }

    [Test]
    public async Task Parse_Address_ReturnsNormalizedTargets()
    {
        var result = ControlJobParser.Parse(
            "{\"command\":\"document-info\",\"targetDocument\":\" Sample Model \",\"targetProcessId\":4242}");

        await Assert.That(result.TargetDocument).IsEqualTo("Sample Model");
        await Assert.That(result.TargetProcessId).IsEqualTo(4242);
    }

    [Test]
    [Arguments("Sample Model", "/Models/Other.rvt", "Sample", true)]
    [Arguments("Other", "/Models/Sample Model.rvt", "Model.rvt", true)]
    [Arguments("Sample Model", "/Models/Other.rvt", "sAmPlE", true)]
    [Arguments(null, "/Models/Sample Model.RVT", "mOdEl.rvt", true)]
    [Arguments("Other", "/Sample/Other.rvt", "Sample", false)]
    [Arguments("Other", "/Models/Other.rvt", "Missing", false)]
    [Arguments("Unsaved Model", "", "Unsaved", true)]
    [Arguments(null, null, "Sample", false)]
    public async Task JobTargetMatcher_MatchesDocument_UsesTitleOrFileName(
        string? title, string? path, string reference, bool expected)
    {
        await Assert.That(JobTargetMatcher.MatchesDocument(title, path, reference)).IsEqualTo(expected);
        var job = ControlJobParseResult.FromContract(new ControlJobContract
        {
            Command = "document-info",
            TargetDocument = reference
        });
        await Assert.That(JobTargetMatcher.Matches(job, title, path, 42)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("doc:first", "doc:first", true)]
    [Arguments("doc:first", "doc:second", false)]
    [Arguments("doc:first", null, false)]
    public async Task DocumentSessionIdentity_IsExact(string reference, string? identity, bool expected)
    {
        await Assert.That(JobTargetMatcher.MatchesDocument("Same", "", reference, identity)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Tower", "doc:tower")]
    [Arguments("tower.RVT", "doc:tower")]
    [Arguments("Tower annex", "doc:annex")]
    [Arguments("annex", "doc:annex")]
    [Arguments("DOC:annex", "doc:annex")]
    [Arguments("North block", "doc:north")]
    [Arguments("Central.rvt", "doc:north")]
    [Arguments(@"C:\Models\Tower annex.rvt", "doc:annex")]
    public async Task ResolveDocument_PrefersAnExactMatch(string reference, string expected)
    {
        (string? Title, string? Path, string? DocumentId)[] documents =
        [
            ("Tower annex", @"C:\Models\Tower annex.rvt", "doc:annex"),
            ("Tower", "", "doc:tower"),
            ("North block", @"C:\Models\Central.rvt", "doc:north"),
            ("Central station", "", "doc:station")
        ];

        await Assert.That(JobTargetMatcher.ResolveDocument(documents, reference, document => document).DocumentId)
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments("Tower", "'Tower' is ambiguous (2 open documents match): Tower (doc:first); Tower.rvt (doc:second).")]
    [Arguments("annex", "'annex' is ambiguous (2 open documents match): Tower annex (doc:annex); Old annex (doc:old).")]
    [Arguments("Missing", "'Missing' is not open.")]
    [Arguments("doc:tow", "'doc:tow' is not open.")]
    public async Task ResolveDocument_RefusesUnclearReferences(string reference, string expected)
    {
        (string? Title, string? Path, string? DocumentId)[] documents =
        [
            ("Tower", @"C:\One\Tower.rvt", "doc:first"),
            ("Tower.rvt", @"C:\Two\Tower.rvt", "doc:second"),
            ("Tower annex", "", "doc:annex"),
            ("Old annex", "", "doc:old")
        ];

        var error = Assert.Throws<InvalidOperationException>(() =>
            JobTargetMatcher.ResolveDocument(documents, reference, document => document));
        await Assert.That(error!.Message).Contains(expected);
    }

    [Test]
    public async Task FullDocumentPath_DistinguishesSameNameDocuments()
    {
        await Assert.That(JobTargetMatcher.MatchesDocument("Same", @"C:\One\Same.rvt", @"C:\One\Same.rvt")).IsTrue();
        await Assert.That(JobTargetMatcher.MatchesDocument("Same", @"C:\Two\Same.rvt", @"C:\One\Same.rvt")).IsFalse();
    }

    [Test]
    [Arguments("document-info")]
    [Arguments("view-elements")]
    [Arguments("move")]
    [Arguments("jobs")]
    public async Task SessionDocumentTarget_PassesDispatchGuardForBackgroundDocument(string command)
    {
        var job = ControlJobParser.Parse(
            $$"""{"command":"{{command}}","targetDocument":"doc:background","targetProcessId":42}""");
        (string? Title, string? Path, string? DocumentId)[] documents =
        [
            ("Same", "", "doc:active"),
            ("Same", "", "doc:background")
        ];

        await Assert.That(JobTargetMatcher.CanDispatch(job, 42, documents)).IsTrue();
        await Assert.That(JobTargetMatcher.CanDispatch(job, 43, documents)).IsFalse();
        await Assert.That(JobTargetMatcher.CanDispatch(job, 42, documents.Take(1))).IsFalse();
    }

    [Test]
    public async Task UnpinnedSessionDocumentRead_PassesBothPickupAndDispatchMatchers()
    {
        var job = ControlJobParser.Parse(
            """{"command":"document-info","targetDocument":"doc:background"}""");
        await Assert.That(JobTargetMatcher.Matches(job, "Same", "", 42, "doc:background")).IsTrue();
        await Assert.That(JobTargetMatcher.Matches(job, "Same", "", 42, "doc:active")).IsFalse();
        await Assert.That(JobTargetMatcher.CanDispatch(job, 42,
            new[] { ((string?)"Same", (string?)"", (string?)"doc:background") })).IsTrue();
    }

    [Test]
    public async Task UnaddressedJob_DispatchesWithoutAnOpenDocument()
    {
        var job = ControlJobParser.Parse("""{"command":"jobs","targetProcessId":42}""");
        await Assert.That(JobTargetMatcher.CanDispatch(job, 42, [])).IsTrue();
        await Assert.That(JobTargetMatcher.CanDispatch(job, 43, [])).IsFalse();
    }

    [Test]
    [Arguments(42, true)]
    [Arguments(43, false)]
    public async Task JobTargetMatcher_PinnedProcess_IgnoresActiveDocument(int processId, bool expected)
    {
        var job = ControlJobParseResult.FromContract(new ControlJobContract
        {
            Command = "document-info",
            TargetDocument = "Structural",
            TargetProcessId = 42
        });

        await Assert.That(JobTargetMatcher.Matches(job, "Architectural", "/Models/Architectural.rvt", processId))
            .IsEqualTo(expected);
        await Assert.That(JobTargetMatcher.Matches(job, "Structural", "/Models/Structural.rvt", processId))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments("Structural Model", true)]
    [Arguments("Architectural Model", false)]
    public async Task JobTargetMatcher_UnpinnedProcess_RoutesByActiveDocument(string title, bool expected)
    {
        var job = ControlJobParseResult.FromContract(new ControlJobContract
        {
            Command = "document-info",
            TargetDocument = "Structural"
        });

        await Assert.That(JobTargetMatcher.Matches(job, title, "/Models/Other.rvt", 42)).IsEqualTo(expected);
    }

    [Test]
    public async Task JobTargetMatcher_RejectsForeignDocumentAndAcceptsUnaddressedJob()
    {
        var foreign = ControlJobParser.Parse(
            "{\"command\":\"document-info\",\"targetDocument\":\"Sample Model\"}");
        var unaddressed = ControlJobParser.Parse("{\"command\":\"document-info\"}");

        await Assert.That(JobTargetMatcher.Matches(foreign, "Test Model", @"C:\\Models\\Test Model.rvt", 42)).IsFalse();
        await Assert.That(JobTargetMatcher.Matches(unaddressed, "Test Model", @"C:\\Models\\Test Model.rvt", 42)).IsTrue();
    }

    [Test]
    public async Task JobTargetMatcher_ForeignDocument_DoesNotClaimJobFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"RevitModelMcp-{Guid.NewGuid():N}");
        var jobPath = Path.Combine(directory, "job_test.json");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(jobPath, "{\"command\":\"document-info\",\"targetDocument\":\"Sample Model\"}");
            var job = ControlJobParser.Parse(File.ReadAllText(jobPath));

            var claimed = JobTargetMatcher.TryClaim(
                jobPath, job, "Test Model", @"C:\\Models\\Test Model.rvt", 42);

            await Assert.That(claimed).IsFalse();
            await Assert.That(File.Exists(jobPath)).IsTrue();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task Parse_Ping_ReturnsDocumentIndependentCommand()
    {
        var result = ControlJobParser.Parse("{\"command\":\"ping\"}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Ping);
        await Assert.That(result.Command).IsEqualTo("ping");
    }

    [Test]
    public async Task Parse_ListViews_ReturnsOptionalFilters()
    {
        const string json = """
                            {
                              "command": "list-views",
                              "viewType": " FloorPlan ",
                              "nameContains": " Plan "
                            }
                            """;

        var result = ControlJobParser.Parse(json);

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ListViews);
        await Assert.That(result.ViewType).IsEqualTo("FloorPlan");
        await Assert.That(result.NameContains).IsEqualTo("Plan");
    }

    [Test]
    public async Task Parse_ViewSummary_ReturnsViewName()
    {
        var result = ControlJobParser.Parse("{\"command\":\"view-summary\",\"view\":\"Level 1 Plan\"}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ViewSummary);
        await Assert.That(result.View).IsEqualTo("Level 1 Plan");
    }

    [Test]
    public async Task Parse_ViewElements_ReturnsCategoriesAndPage()
    {
        const string json = """
                            {
                              "command": "view-elements",
                              "view": "Level 1 Plan",
                              "categories": ["Walls", " Doors ", "walls"],
                              "offset": 25,
                              "limit": 10
                            }
                            """;

        var result = ControlJobParser.Parse(json);

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ViewElements);
        await Assert.That(result.View).IsEqualTo("Level 1 Plan");
        await Assert.That(result.Categories).IsEquivalentTo(new[] { "Walls", "Doors" });
        await Assert.That(result.Offset).IsEqualTo(25);
        await Assert.That(result.Limit).IsEqualTo(10);
    }

    [Test]
    public async Task Parse_ViewElements_ClampsLimitAboveMaximum()
    {
        var maximum = ControlJobParser.Parse("""{"command":"view-elements","view":"Plan","limit":5000}""");
        var excessive = ControlJobParser.Parse("""{"command":"view-elements","view":"Plan","limit":5001}""");

        await Assert.That(maximum.Kind).IsEqualTo(ControlJobKind.ViewElements);
        await Assert.That(maximum.Limit).IsEqualTo(5000);
        await Assert.That(excessive.Kind).IsEqualTo(ControlJobKind.ViewElements);
        await Assert.That(excessive.Limit).IsEqualTo(5000);
    }

    [Test]
    public async Task Parse_ElementDetails_ReturnsId()
    {
        var result = ControlJobParser.Parse("{\"command\":\"element-details\",\"id\":11327511}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ElementDetails);
        await Assert.That(result.ElementId).IsEqualTo(11327511L);
    }

    [Test]
    public async Task Parse_ViewWarnings_ReturnsViewName()
    {
        var result = ControlJobParser.Parse("{\"command\":\"view-warnings\",\"view\":\"Level 1 Plan\"}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ViewWarnings);
        await Assert.That(result.View).IsEqualTo("Level 1 Plan");
    }

    [Test]
    public async Task Parse_ExportView_ReturnsDefaults()
    {
        var result = ControlJobParser.Parse("{\"command\":\"export-view\",\"view\":\"Level 1 Plan\"}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ExportView);
        await Assert.That(result.View).IsEqualTo("Level 1 Plan");
        await Assert.That(result.PixelSize).IsEqualTo(1600);
        await Assert.That(result.ZoomToFit).IsTrue();
    }

    [Test]
    public async Task Parse_ExportView_ReturnsExplicitParameters()
    {
        var result = ControlJobParser.Parse(
            "{\"command\":\"export-view\",\"view\":\" 11327511 \",\"pixelSize\":4000,\"zoomToFit\":false}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.ExportView);
        await Assert.That(result.View).IsEqualTo("11327511");
        await Assert.That(result.PixelSize).IsEqualTo(4000);
        await Assert.That(result.ZoomToFit).IsFalse();
    }

    [Test]
    public async Task Parse_ExportViewWithInvalidParameters_ReturnsReadableError()
    {
        var missingView = ControlJobParser.Parse("{\"command\":\"export-view\",\"pixelSize\":1600}");
        var oversized = ControlJobParser.Parse(
            "{\"command\":\"export-view\",\"view\":\"Level 1 Plan\",\"pixelSize\":4001}");

        await Assert.That(missingView.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(missingView.Error).Contains("requires the view field");
        await Assert.That(oversized.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(oversized.Error).Contains("between 32 and 4000");
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(31, false)]
    [Arguments(32, true)]
    [Arguments(4000, true)]
    public async Task Parse_ExportViewPixelSizeMinimumIs32(int pixelSize, bool valid)
    {
        var parsed = ControlJobParser.Parse(
            "{\"command\":\"export-view\",\"view\":\"Level 1 Plan\",\"pixelSize\":" + pixelSize + "}");

        await Assert.That(parsed.Kind == ControlJobKind.Invalid).IsEqualTo(!valid);
        if (!valid) await Assert.That(parsed.Error).Contains("between 32 and 4000");
    }

    [Test]
    public async Task ViewReferenceMatcher_UnknownView_ReturnsNull()
    {
        var views = new[]
        {
            new TestView(42, "Level 1 Plan"),
            new TestView(84, "Level 2 Plan"),
            new TestView(100, "84")
        };

        var missing = ViewReferenceMatcher.Find(views, "Missing View", view => view.Id, view => view.Name);
        var byId = ViewReferenceMatcher.Find(views, "42", view => view.Id, view => view.Name);
        var numericName = ViewReferenceMatcher.Find(views, "84", view => view.Id, view => view.Name);

        await Assert.That(missing).IsNull();
        await Assert.That(byId?.Name).IsEqualTo("Level 1 Plan");
        await Assert.That(numericName?.Id).IsEqualTo(100);
    }

    [Test]
    public async Task ViewReferenceMatcher_DuplicateName_AsksForIdAsText()
    {
        var views = new[] { new TestView(1, "Plan"), new TestView(2, "Plan") };

        var error = Assert.Throws<InvalidOperationException>(() => ViewReferenceMatcher.Find(views, "Plan", view => view.Id, view => view.Name));

        await Assert.That(error.Message).Contains("Pass the id as text instead, for example \"1\".");
        await Assert.That(error.Message).Contains("id=1, name=Plan");
        await Assert.That(error.Message).Contains("id=2, name=Plan");
        var example = ViewReferenceMatcher.Find(views, "1", view => view.Id, view => view.Name);
        await Assert.That(example?.Id).IsEqualTo(1);
        var selected = ViewReferenceMatcher.Find(views, "2", view => view.Id, view => view.Name);
        await Assert.That(selected?.Id).IsEqualTo(2);
    }

    [Test]
    public async Task ViewReferenceMatcher_MatchesSheetNumberCaseInsensitively()
    {
        var views = new[]
        {
            new TestView(42, "Floor Plan"),
            new TestView(84, "North Sheet", "NX-201", "DrawingSheet")
        };

        var sheet = ViewReferenceMatcher.Find(views, "nx-201", view => view.Id, view => view.Name,
            view => view.SheetNumber, view => view.Type);

        await Assert.That(sheet?.Id).IsEqualTo(84);
    }

    [Test]
    public async Task ViewReferenceMatcher_IdPrecedesNumericSheetNumber()
    {
        var views = new[]
        {
            new TestView(42, "Floor Plan"),
            new TestView(84, "North Sheet", "42", "DrawingSheet")
        };

        var view = ViewReferenceMatcher.Find(views, "42", item => item.Id, item => item.Name,
            item => item.SheetNumber, item => item.Type);

        await Assert.That(view?.Id).IsEqualTo(42);
    }

    [Test]
    public async Task ViewReferenceMatcher_NameAndSheetNumberCollisionIsAmbiguous()
    {
        var views = new[]
        {
            new TestView(42, "NX-201", Type: "FloorPlan"),
            new TestView(84, "North Sheet", "NX-201", "DrawingSheet")
        };

        var error = Assert.Throws<InvalidOperationException>(() => ViewReferenceMatcher.Find(views, "NX-201",
            view => view.Id, view => view.Name, view => view.SheetNumber, view => view.Type));

        await Assert.That(error?.Message).Contains("id=42, name=NX-201, type=FloorPlan");
        await Assert.That(error?.Message).Contains("id=84, name=North Sheet, type=DrawingSheet");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ViewReferenceMatcher_DuplicateSheetNumbers_ListCandidates(bool includeCollections)
    {
        var views = new[]
        {
            new TestView(42, "North Sheet", "A-101", "DrawingSheet", "Architecture"),
            new TestView(84, "South Sheet", "A-101", "DrawingSheet", "Structure")
        };

        var error = Assert.Throws<InvalidOperationException>(() => ViewReferenceMatcher.Find(views, "a-101",
            view => view.Id, view => view.Name, view => view.SheetNumber, view => view.Type,
            includeCollections ? view => view.Collection : null));

        await Assert.That(error!.Message).Contains("id=42, name=North Sheet, type=DrawingSheet, number=A-101");
        await Assert.That(error.Message).Contains("id=84, name=South Sheet, type=DrawingSheet, number=A-101");
        if (includeCollections)
        {
            await Assert.That(error.Message).Contains("collection=Architecture");
            await Assert.That(error.Message).Contains("collection=Structure");
        }
        var selected = ViewReferenceMatcher.Find(views, "84", view => view.Id, view => view.Name,
            view => view.SheetNumber, view => view.Type);
        await Assert.That(selected?.Id).IsEqualTo(84);
    }

    [Test]
    public async Task ViewNotFound_ReturnsListViewsHint()
    {
        var response = CommandResponse<object>.ViewNotFound("export-view", "Missing View", 12);

        await Assert.That(response.Success).IsFalse();
        await Assert.That(response.Message).Contains("View 'Missing View' was not found");
        await Assert.That(response.Message).Contains("list-views");
    }

    [Test]
    public async Task Parse_ViewElementsWithInvalidPage_ReturnsReadableError()
    {
        var result = ControlJobParser.Parse(
            "{\"command\":\"view-elements\",\"view\":\"Level 1 Plan\",\"offset\":-1,\"limit\":0}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(result.Error).Contains("offset");
    }

    [Test]
    public async Task Parse_ElementDetailsWithInvalidId_ReturnsReadableError()
    {
        var result = ControlJobParser.Parse("{\"command\":\"element-details\",\"id\":0}");

        await Assert.That(result.Kind).IsEqualTo(ControlJobKind.Invalid);
        await Assert.That(result.Error).Contains("positive id");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task JobWatcher_FileAppears_RequestsExternalEvent(bool rename)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"RevitModelMcp-{Guid.NewGuid():N}");
        var jobPath = Path.Combine(directory, "job_test.json");
        var temporaryPath = Path.Combine(directory, "mcp.tmp");
        using var requested = new ManualResetEventSlim();
        try
        {
            using (var watcher = new JobFileWatcher(
                       directory,
                       requested.Set,
                       _ => { },
                       TimeSpan.FromSeconds(10)))
            {
                watcher.Start();
                if (rename)
                {
                    File.WriteAllText(temporaryPath, "{\"command\":\"ping\"}");
                    File.Move(temporaryPath, jobPath);
                }
                else
                {
                    File.WriteAllText(jobPath, "{\"command\":\"ping\"}");
                }

                await Assert.That(requested.Wait(TimeSpan.FromSeconds(5))).IsTrue();
            }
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
    [Arguments("job_test.json", 1)]
    [Arguments("job_test.tmp", 0)]
    [Arguments("notes.json", 0)]
    public async Task JobWatcher_Start_RequestsOnlyExistingJobFiles(string fileName, int expectedRequests)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"RevitModelMcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var requests = 0;
        try
        {
            File.WriteAllText(Path.Combine(directory, fileName), "{\"command\":\"ping\"}");
            using var watcher = new JobFileWatcher(directory, () => requests++, _ => { }, TimeSpan.FromSeconds(10));
            watcher.Start();
            watcher.Start();

            await Assert.That(requests).IsEqualTo(expectedRequests);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task ExternalEventQueue_RequestDuringExecution_RaisesAgain()
    {
        var raises = 0;
        var executions = 0;
        var queue = new ExternalEventRequestQueue(() => raises++);
        queue.Request();

        queue.Execute(
            () =>
            {
                executions++;
                queue.Request();
            },
            _ => { });
        queue.Execute(() => executions++, _ => { });

        await Assert.That(raises).IsEqualTo(2);
        await Assert.That(executions).IsEqualTo(2);
    }

    [Test]
    public async Task ExternalEventQueue_HandlerFails_WritesErrorResponse()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"RevitModelMcp-{Guid.NewGuid():N}");
        var responsePath = Path.Combine(directory, "response_error.json");
        Directory.CreateDirectory(directory);
        try
        {
            var queue = new ExternalEventRequestQueue(() => { });
            queue.Request();

            queue.Execute(
                () => throw new InvalidOperationException("boom"),
                exception => File.WriteAllText(responsePath, exception.Message));

            await Assert.That(File.Exists(responsePath)).IsTrue();
            await Assert.That(File.ReadAllText(responsePath)).IsEqualTo("boom");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task ExternalEventQueue_RejectedRaiseRetriesWithoutFallbackTimer()
    {
        var attempts = 0;
        var raisedAgain = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delays = new List<TimeSpan>();
        var queue = new ExternalEventRequestQueue(
            () =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt == 2) raisedAgain.TrySetResult(true);
                return attempt > 1;
            },
            delay: interval =>
            {
                lock (delays) delays.Add(interval);
                return delayCompletion.Task;
            });
        queue.Request();
        await Assert.That(Volatile.Read(ref attempts)).IsEqualTo(1);
        TimeSpan[] beforeCompletion;
        lock (delays) beforeCompletion = delays.ToArray();
        await Assert.That(beforeCompletion.Length).IsEqualTo(1);
        await Assert.That(beforeCompletion[0]).IsEqualTo(TimeSpan.FromMilliseconds(100));
        delayCompletion.SetResult(true);
        await raisedAgain.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(Volatile.Read(ref attempts)).IsEqualTo(2);
        TimeSpan[] requested;
        lock (delays) requested = delays.ToArray();
        await Assert.That(requested.Length).IsEqualTo(1);
        await Assert.That(requested[0]).IsEqualTo(TimeSpan.FromMilliseconds(100));
    }

    [Test]
    public async Task CancelRequestReadsClientIdentityWithoutCommand()
    {
        var parsed = ControlJobParser.Parse("{\"clientId\":\"client-1\"}");
        await Assert.That(parsed.ClientId).IsEqualTo("client-1");
    }

    [Test]
    public async Task ExternalEventQueue_IdleRecoveryDrainsUndeliveredAcceptedWakeupOnce()
    {
        var raises = 0;
        var executions = 0;
        var queue = new ExternalEventRequestQueue(() => raises++);
        queue.Request();
        queue.Request();
        await Assert.That(raises).IsEqualTo(1);
        await Assert.That(queue.HasPendingRequest).IsTrue();

        // Revit Idling services the request after a modal command returns without its native callback.
        if (queue.HasPendingRequest) queue.Execute(() => executions++, _ => { });
        await Assert.That(queue.HasPendingRequest).IsFalse();

        // The delayed native callback must not replay the completed request.
        queue.Execute(() => executions++, _ => { });
        await Assert.That(executions).IsEqualTo(1);
        queue.Request();
        if (queue.HasPendingRequest) queue.Execute(() => executions++, _ => { });
        await Assert.That(executions).IsEqualTo(2);
        await Assert.That(raises).IsEqualTo(2);
    }

    [Test]
    public async Task ExternalEventQueue_FailedRaiseRemainsRecoverableOnIdle()
    {
        var queue = new ExternalEventRequestQueue(() => throw new InvalidOperationException("Wake-up failed."));
        await Assert.That(() => queue.Request()).Throws<InvalidOperationException>();
        await Assert.That(queue.HasPendingRequest).IsTrue();
        var executions = 0;
        queue.Execute(() => executions++, _ => { });
        await Assert.That(executions).IsEqualTo(1);
        await Assert.That(queue.HasPendingRequest).IsFalse();
    }

    [Test]
    public async Task ExternalEventQueue_IdleRecoveryDoesNotReenterRunningHandler()
    {
        var queue = new ExternalEventRequestQueue(() => { });
        var executions = 0;
        queue.Request();
        queue.Execute(() =>
        {
            executions++;
            queue.Request();
            if (queue.HasPendingRequest) queue.Execute(() => executions++, _ => { });
        }, _ => { });
        await Assert.That(executions).IsEqualTo(1);
        await Assert.That(queue.HasPendingRequest).IsTrue();
        queue.Execute(() => executions++, _ => { });
        await Assert.That(executions).IsEqualTo(2);
        await Assert.That(queue.HasPendingRequest).IsFalse();
    }

    [Test]
    public async Task ExternalEventQueue_ErrorReportingFailureReleasesExecutionGate()
    {
        var queue = new ExternalEventRequestQueue(() => { });
        queue.Request();
        await Assert.That(() => queue.Execute(() =>
        {
            queue.Request();
            throw new InvalidOperationException("Handler failed.");
        }, _ => throw new InvalidOperationException("Reporting failed."))).Throws<InvalidOperationException>();
        await Assert.That(queue.HasPendingRequest).IsTrue();
        var executions = 0;
        queue.Execute(() => executions++, _ => { });
        await Assert.That(executions).IsEqualTo(1);
        await Assert.That(queue.HasPendingRequest).IsFalse();
    }

    private sealed record TestView(long Id, string Name, string? SheetNumber = null, string Type = "FloorPlan",
        string? Collection = null);
}
