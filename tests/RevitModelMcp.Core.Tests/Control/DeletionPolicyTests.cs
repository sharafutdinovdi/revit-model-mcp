using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class DeletionPolicyTests
{
    [Test]
    public async Task Threshold_IsFiveHundred()
    {
        await Assert.That(DeletionPolicy.RequiresConfirmation(500)).IsFalse();
        await Assert.That(DeletionPolicy.RequiresConfirmation(501)).IsTrue();
        await Assert.That(DeletionPolicy.BatchRefusal(501)).Contains("500");
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(1, false)]
    [Arguments(500, false)]
    [Arguments(501, true)]
    [Arguments(10000, true)]
    public async Task RequiresConfirmation_OnlyAboveThreshold(int count, bool expected)
    {
        await Assert.That(DeletionPolicy.RequiresConfirmation(count)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(3, null, false, false)]
    [Arguments(501, null, false, true)]
    [Arguments(3, "token", false, true)]
    [Arguments(501, "token", false, true)]
    [Arguments(3, "token", true, false)]
    [Arguments(501, "token", true, false)]
    public async Task ChecksConfirmation_ForEverySuppliedTokenExceptInADryRun(int count, string? token, bool dryRun, bool expected)
    {
        await Assert.That(DeletionPolicy.ChecksConfirmation(count, token, dryRun)).IsEqualTo(expected);
    }

    [Test]
    public async Task TokenFromAnotherModel_IsRefusedForASmallDeletion()
    {
        var tokens = new DocumentConfirmationTokens();
        var token = tokens.Issue("delete", "model A", DocumentConfirmationBinding.DeleteArguments([1], 600), "state");

        await Assert.That(DeletionPolicy.ChecksConfirmation(3, token, false)).IsTrue();
        await Assert.That(tokens.Consume(token, "delete", "model B", DocumentConfirmationBinding.DeleteArguments([1], 3), "state"))
            .IsEqualTo(DocumentConfirmationResult.ArgumentsMismatch);
    }

    [Test]
    public async Task BatchRefusal_MentionsCountAndThreshold()
    {
        var message = DeletionPolicy.BatchRefusal(742);
        await Assert.That(message).Contains("742");
        await Assert.That(message).Contains("500");
    }
}
