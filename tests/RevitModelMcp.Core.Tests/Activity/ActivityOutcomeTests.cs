using RevitModelMcp.Core.Activity;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tests.Activity;

public sealed class ActivityOutcomeTests
{
    [Test]
    [Arguments("System.InvalidOperationException", "InvalidOperationException: Level 3 is missing", "Level 3 is missing")]
    [Arguments("Submission.Script+ToolException", "ToolException: Level 3 is missing", "Level 3 is missing")]
    [Arguments("System.InvalidOperationException", "InvalidOperationException: ", "InvalidOperationException: ")]
    [Arguments(null, "Read-only mode is on.", "Read-only mode is on.")]
    public async Task Reason_FailedScript_IsTheErrorMessage(string? exceptionType, string error, string expected)
    {
        var data = new ActionResultData { ExceptionType = exceptionType };
        await Assert.That(ActivityOutcome.Reason(data, error)).IsEqualTo(expected);
    }

    [Test]
    public async Task Reason_CompilationError_NamesTheFirstLine()
    {
        var data = new ActionResultData
        {
            Diagnostics = [new CodeDiagnostic { Line = 4, Id = "CS0103", Message = "The name 'x' does not exist." }]
        };
        await Assert.That(ActivityOutcome.Reason(data, "compilation failed")).IsEqualTo("Line 4: CS0103: The name 'x' does not exist.");
    }

    [Test]
    public async Task PlacementFailures_AreIncompleteAndGiveTheFirstReason()
    {
        var data = new ActionResultData
        {
            Count = 0,
            Failed = new List<PlacementFailure> { new() { Reason = "Family 'A' is not loaded." }, new() { Reason = "Other." } }
        };
        await Assert.That(ActivityOutcome.IsIncomplete(data)).IsTrue();
        await Assert.That(ActivityOutcome.Reason(data, null)).IsEqualTo("Family 'A' is not loaded.");
    }

    [Test]
    [Arguments(0, 16, true, "Parameter not found on 16 elements.")]
    [Arguments(0, 1, true, "Parameter not found on 1 element.")]
    [Arguments(2, 14, false, null)]
    [Arguments(0, 0, false, null)]
    public async Task ParameterUpdate_WithoutTheParameter_IsIncomplete(int changed, int missing, bool incomplete, string? reason)
    {
        var data = Update(changed, missing);
        await Assert.That(ActivityOutcome.IsIncomplete(data)).IsEqualTo(incomplete);
        await Assert.That(ActivityOutcome.Reason(data, null)).IsEqualTo(reason);
        await Assert.That(data.ParameterMissing).IsEqualTo(incomplete);
    }

    [Test]
    public async Task ParameterMissing_IsFalseWhenAnElementHasTheParameter()
    {
        var data = Update(0, 3);
        data.MatchedCount = 4;
        await Assert.That(data.ParameterMissing).IsFalse();
    }

    [Test]
    public async Task Entry_ShowsTheReasonAndKeepsTheCodeInTheDetails()
    {
        var entry = new ActivityEntry
        {
            Command = "execute-code",
            State = "failed",
            Summary = "throw new Exception(); [abc]",
            Reason = "Level 3 is missing"
        };
        await Assert.That(entry.Problem).IsEqualTo("Level 3 is missing");
        await Assert.That(entry.ProblemDetails).IsEqualTo("Level 3 is missing\n\nthrow new Exception(); [abc]");
        entry.State = "done";
        await Assert.That(entry.Problem).IsEmpty();
        await Assert.That(entry.ProblemDetails).IsEmpty();
        entry.Incomplete = true;
        entry.Reason = null;
        await Assert.That(entry.Problem).IsEqualTo(entry.Summary);
    }

    [Test]
    public async Task NewMessages_AreTranslatedWhole()
    {
        var russian = LanguageCatalogue.Load("ru");
        await Assert.That(russian.Message("No element has the parameter 'Mark'. Nothing changed."))
            .IsEqualTo("Ни у одного элемента нет параметра «Mark». Ничего не изменено.");
        await Assert.That(russian.Message("Parameter not found on 16 elements.")).IsEqualTo("Параметр не найден у 16 элементов.");
        await Assert.That(russian.Message(ActionJobParser.FamilyNotLoadedMessage("Desk", ["Desk large (Furniture)"])))
            .IsEqualTo("Семейство «Desk» не загружено. Похожие загруженные семейства: Desk large (Furniture)");
    }

    private static ActionResultData Update(int changed, int missing) => new()
    {
        Count = changed,
        MatchedCount = changed + missing,
        Skipped = new SkippedByReason { Missing = Enumerable.Range(1, missing).Select(id => (long)id).ToList() }
    };
}
