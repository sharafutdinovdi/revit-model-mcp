using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class WorksharingRollbackGuardTests
{
    [Test]
    [Arguments(false, false, false, WorksharingRollbackAction.None)]
    [Arguments(false, false, true, WorksharingRollbackAction.None)]
    [Arguments(true, true, false, WorksharingRollbackAction.None)]
    [Arguments(true, true, true, WorksharingRollbackAction.None)]
    [Arguments(true, false, false, WorksharingRollbackAction.RelinquishCheckedOut)]
    [Arguments(true, false, true, WorksharingRollbackAction.WarnBorrowed)]
    public async Task DecideCoversEveryBranch(bool workshared, bool detached, bool prior, WorksharingRollbackAction expected)
        => await Assert.That(WorksharingRollbackGuard.Decide(workshared, detached, prior)).IsEqualTo(expected);

    [Test]
    [Arguments(false, false, WorksharingRollbackAction.RelinquishCheckedOut)]
    [Arguments(true, false, WorksharingRollbackAction.WarnBorrowed)]
    [Arguments(false, true, WorksharingRollbackAction.WarnBorrowed)]
    [Arguments(true, true, WorksharingRollbackAction.WarnBorrowed)]
    public async Task CommittedEditsAreNeverRelinquished(bool committed, bool prior, WorksharingRollbackAction expected)
        => await Assert.That(WorksharingRollbackGuard.DecideAfterRollback(true, false, prior, committed)).IsEqualTo(expected);

    [Test]
    public async Task CombineWarningsKeepsSingleAndJoinsDistinct()
    {
        var one = WorksharingRollbackGuard.BorrowedElementsWarning(true);
        var two = WorksharingRollbackGuard.BorrowedElementsWarning(false, "X");
        await Assert.That(WorksharingRollbackGuard.CombineWarnings(new string?[] { null, one, "", one })).IsEqualTo(one);
        await Assert.That(WorksharingRollbackGuard.CombineWarnings(new string?[] { one, two })).IsEqualTo(one + " " + two);
        await Assert.That(WorksharingRollbackGuard.CombineWarnings(new string?[] { null })).IsNull();
    }

    [Test]
    public async Task WarningsExplainBothCausesWithoutDashesOrDetails()
    {
        var prior = WorksharingRollbackGuard.BorrowedElementsWarning(true);
        var failed = WorksharingRollbackGuard.BorrowedElementsWarning(false, "CentralFileCommunicationException");
        await Assert.That(prior).Contains("prior local changes");
        await Assert.That(failed).Contains("automatic relinquish failed");
        await Assert.That(failed).DoesNotContain("Exception");
        await Assert.That(prior + failed).DoesNotContain("\u2014").And.DoesNotContain("\u2013");
    }

    [Test]
    public async Task SerializationOmitsWarningUnlessPresent()
    {
        var plain = CommandResponseJsonSerializer.Serialize(CommandResponse<ActionResultData>.Ok("move", new ActionResultData { RolledBack = true }, 0));
        var warned = CommandResponseJsonSerializer.Serialize(CommandResponse<ActionResultData>.Ok("move", new ActionResultData
        {
            RolledBack = true,
            Warning = WorksharingRollbackGuard.BorrowedElementsWarning(true)
        }, 0));
        await Assert.That(plain).DoesNotContain("\"warning\"");
        await Assert.That(warned).Contains("\"warning\"");
    }
}
