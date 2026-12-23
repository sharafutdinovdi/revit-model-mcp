using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ShowViewPolicyTests
{
    [Test]
    public async Task DefaultThreeDimensionalViewPrecedesOtherOpenViewsAsync()
    {
        ShowViewCandidate[] candidates =
        [
            new(1, null, false, true, false, false, true, true),
            new(2, null, false, true, false, false, false, false, true, false, true)
        ];
        await Assert.That(ShowViewPolicy.Choose(candidates, [10])!.Id).IsEqualTo(2L);
    }

    [Test]
    public async Task OutsideCropFallsBackToThreeDimensionalViewAsync()
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 10, true, false, false, false, true, true, false, true),
            new(2, null, false, true, false, false, false, true)
        ];
        await Assert.That(ShowViewPolicy.Choose(candidates, [10])!.Id).IsEqualTo(2L);
    }

    [Test]
    public async Task UncroppedPlanPrecedesOpenCroppedPlanAsync()
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 10, true, false, false, false, true, true, true, true),
            new(2, 10, true, false, false, false, false, false)
        ];
        await Assert.That(ShowViewPolicy.Choose(candidates, [10])!.Id).IsEqualTo(2L);
    }

    [Test]
    public async Task NonFloorPlansCannotPreventThreeDimensionalFallbackAsync()
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 10, false, false, false, false, true, true),
            new(2, null, false, true, false, false, false, false)
        ];
        await Assert.That(ShowViewPolicy.Choose(candidates, [10])!.Id).IsEqualTo(2L);
    }

    [Test]
    public async Task RankingRetainsThreeDimensionalFallbackAfterPlansAsync()
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 10, true, false, false, false, false, true),
            new(2, 10, true, false, false, false, false, false),
            new(3, null, false, true, false, false, true, true)
        ];
        await Assert.That(ShowViewPolicy.Rank(candidates, [10]).Select(view => view.Id).SequenceEqual([1L, 2L, 3L])).IsTrue();
    }

    [Test]
    public async Task ChoosesMatchingLevelInsteadOfUnrelatedOpenPlanAsync()
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 99, true, false, false, false, true, true),
            new(2, 10, true, false, false, false, false, false),
            new(3, null, false, true, false, false, false, true)
        ];
        await Assert.That(ShowViewPolicy.Choose(candidates, [10])!.Id).IsEqualTo(2L);
    }

    [Test]
    public async Task PrefersAlreadyOpenMatchingPlanAsync()
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 10, true, false, false, false, false, false),
            new(2, 10, true, false, false, false, false, true)
        ];
        await Assert.That(ShowViewPolicy.Choose(candidates, [10, 10])!.Id).IsEqualTo(2L);
    }

    [Test]
    public async Task ActivatesOpenPlanEvenWhenAnotherViewIsActiveAsync()
    {
        var candidate = new ShowViewCandidate(2, 10, true, false, false, false, false, true);
        var result = ShowViewPolicy.Choose([candidate], [10]);
        await Assert.That(result!.IsActive).IsFalse();
        await Assert.That(result.Id).IsEqualTo(2L);
    }

    [Test]
    [Arguments(20)]
    [Arguments(-1)]
    public async Task MixedOrMissingLevelsRequireOrthographicThreeDimensionalViewAsync(long secondLevel)
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 10, true, false, false, false, true, true),
            new(2, null, false, true, false, true, false, true),
            new(3, null, false, true, true, false, false, true),
            new(4, null, false, true, false, false, false, false)
        ];
        await Assert.That(ShowViewPolicy.Choose(candidates, [10, secondLevel])!.Id).IsEqualTo(4L);
    }

    [Test]
    [Arguments(10L)]
    [Arguments(-1L)]
    public async Task AreasUseOnlyAreaPlansAndPreferTheActiveOneAsync(long elementLevel)
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 10, true, false, false, false, false, true),
            new(2, null, false, true, false, false, false, true, true, false, true),
            new(3, 10, false, false, false, false, false, true, IsAreaPlan: true),
            new(4, 10, false, false, false, false, true, true, IsAreaPlan: true),
            new(5, 10, false, false, false, false, false, true, false, true, IsAreaPlan: true)
        ];
        var ranked = ShowViewPolicy.Rank(candidates, [elementLevel], requiresAreaPlan: true).Select(view => view.Id);
        await Assert.That(ranked.SequenceEqual([4L, 3L])).IsTrue();
    }

    [Test]
    [Arguments(1L, 10L, 1L, 10L, true)]
    [Arguments(2L, 10L, 1L, 10L, false)]
    [Arguments(1L, 20L, 1L, 10L, false)]
    [Arguments(1L, 10L, -1L, 10L, true)]
    [Arguments(1L, 20L, -1L, 10L, false)]
    [Arguments(2L, 10L, 1L, -1L, false)]
    [Arguments(1L, -1L, 1L, 10L, true)]
    [Arguments(2L, 20L, -1L, -1L, true)]
    public async Task AreaPlanIsExcludedOnlyByAKnownMismatchAsync(long planScheme, long planLevel, long scheme, long level,
        bool expected) =>
        await Assert.That(ShowViewPolicy.AreaPlanMatches(planScheme, planLevel, [(scheme, level)])).IsEqualTo(expected);

    [Test]
    public async Task AreaPlanMustMatchEveryRequestedAreaAsync() =>
        await Assert.That(ShowViewPolicy.AreaPlanMatches(1, 10, [(1, 10), (1, 20)])).IsFalse();

    [Test]
    public async Task OtherElementsNeverUseAnActiveAreaPlanAsync()
    {
        ShowViewCandidate[] candidates =
        [
            new(1, 10, false, false, false, false, true, true, IsAreaPlan: true),
            new(2, null, false, true, false, false, false, false)
        ];
        await Assert.That(ShowViewPolicy.Rank(candidates, [10]).Single().Id).IsEqualTo(2L);
    }

    [Test]
    public async Task AreaAdviceDoesNotSuggestAThreeDimensionalViewAsync()
    {
        await Assert.That(ShowViewPolicy.NoViewMessage(true)).Contains("area plan");
        await Assert.That(ShowViewPolicy.NoViewMessage(true)).DoesNotContain("3d");
        await Assert.That(ShowViewPolicy.NoViewMessage(false)).Contains("kind='3d'");
    }

    [Test]
    public async Task NoSuitableViewReturnsNullAsync() =>
        await Assert.That(ShowViewPolicy.Choose([new(1, 99, true, false, false, false, false, true)], [10]) is null).IsTrue();
}
