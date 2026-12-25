using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class DeletionSummaryTests
{
    [Test]
    public async Task ExtraRemoved_ReturnsOnlyUnreportedVanishedIds()
    {
        var extra = DeletionSummary.ExtraRemoved([1, 2, 3, 4, 5, 6], [1, 6], [2, 3]);
        await Assert.That(extra).IsEquivalentTo(new List<long> { 4, 5 });
    }

    [Test]
    public async Task ExtraRemoved_NothingExtra_IsEmpty()
    {
        await Assert.That(DeletionSummary.ExtraRemoved([1, 2], [1], [2])).IsEmpty();
    }

    [Test]
    public async Task ExtraRemoved_IgnoresElementsCreatedAfterTheSnapshot()
    {
        await Assert.That(DeletionSummary.ExtraRemoved([1], [1, 9], [])).IsEmpty();
    }

    [Test]
    public async Task PreviewText_SaysAtLeastAndMentionsCounts()
    {
        var text = DeletionSummary.PreviewText(600, 560, 40, "Model");
        await Assert.That(text).Contains("at least 600");
        await Assert.That(text).Contains("560 requested");
        await Assert.That(text).Contains("Revit may remove more");
    }

    private static Dictionary<long, string> Cats(params (long Id, string Name)[] items) =>
        items.ToDictionary(i => i.Id, i => i.Name);

    [Test]
    public async Task BuildImpactPreview_SplitsRequestedAndCascadedByCategory()
    {
        var impact = DeletionSummary.BuildImpactPreview([1], [1, 2, 3, 4, 5],
            Cats((1, "Walls"), (2, "Doors"), (3, "Doors"), (4, "Windows"), (5, "Wall Tags")));
        await Assert.That(impact.RequestedCount).IsEqualTo(1);
        await Assert.That(impact.TotalDeletedCount).IsEqualTo(5);
        await Assert.That(impact.CascadedCount).IsEqualTo(4);
        await Assert.That(impact.SampleCascadedIds).IsEquivalentTo(new List<long> { 2, 3, 4, 5 });
        var doors = impact.Categories.Single(c => c.Category == "Doors");
        await Assert.That(doors.Count).IsEqualTo(2);
        await Assert.That(doors.CascadedCount).IsEqualTo(2);
        await Assert.That(doors.RequestedCount).IsEqualTo(0);
        await Assert.That(impact.Categories.Single(c => c.Category == "Walls").RequestedCount).IsEqualTo(1);
        await Assert.That(impact.Truncated).IsFalse();
        await Assert.That(impact.WorksharedRollbackWarning).IsNull();
    }

    [Test]
    public async Task BuildImpactPreview_MissingCategoryIsUncategorized()
    {
        var impact = DeletionSummary.BuildImpactPreview([1], [1, 2, 3], Cats((1, "Walls"), (2, "  ")));
        await Assert.That(impact.Categories.Single(c => c.Category == "Uncategorized").Count).IsEqualTo(2);
    }

    [Test]
    public async Task BuildImpactPreview_OrdersByCountThenName()
    {
        var impact = DeletionSummary.BuildImpactPreview([1], [1, 2, 3, 4, 5],
            Cats((1, "Walls"), (2, "Beta"), (3, "Alpha"), (4, "Doors"), (5, "Doors")));
        await Assert.That(impact.Categories.Select(c => c.Category).ToList())
            .IsEquivalentTo(new List<string> { "Doors", "Alpha", "Beta", "Walls" });
        await Assert.That(impact.Categories[0].Category).IsEqualTo("Doors");
        await Assert.That(impact.Categories[1].Category).IsEqualTo("Alpha");
        await Assert.That(impact.Categories[3].Category).IsEqualTo("Walls");
    }

    [Test]
    public async Task BuildImpactPreview_CapsCategoriesAndSamples()
    {
        var ids = Enumerable.Range(1, 10).Select(i => (long)i).ToList();
        var cats = ids.ToDictionary(i => i, i => i <= 6 ? "A" : $"Cat{i}");
        var impact = DeletionSummary.BuildImpactPreview([1], ids, cats, maxCategories: 2, maxSampleIds: 3, maxSampleIdsPerCategory: 4);
        await Assert.That(impact.Categories.Count).IsEqualTo(2);
        await Assert.That(impact.OmittedCategoryCount).IsEqualTo(3);
        await Assert.That(impact.Categories[0].SampleIds.Count).IsEqualTo(4);
        await Assert.That(impact.Categories[0].Truncated).IsTrue();
        await Assert.That(impact.SampleCascadedIds.Count).IsEqualTo(3);
        await Assert.That(impact.Truncated).IsTrue();
    }

    [Test]
    public async Task BuildImpactPreview_Workshared_AddsWarning()
    {
        var impact = DeletionSummary.BuildImpactPreview([1], [1], Cats((1, "Walls")), isWorkshared: true);
        await Assert.That(impact.WorksharedRollbackWarning).IsEqualTo(DeletionSummary.WorksharedRollbackWarningText);
    }

    [Test]
    public async Task PreviewText_WithImpact_ListsCascadedCategoriesAndWorksharedCaveat()
    {
        var impact = DeletionSummary.BuildImpactPreview([1], [1, 2, 3, 4], Cats((1, "Walls"), (2, "Doors"), (3, "Doors"), (4, "Wall Tags")), true);
        var text = DeletionSummary.PreviewText(impact, "Model");
        await Assert.That(text).Contains("at least 4 elements (1 requested, 3 cascaded) from Model");
        await Assert.That(text).Contains("Cascaded by category: Doors (2), Wall Tags (1).");
        await Assert.That(text).Contains("workshared model");
        await Assert.That(text).Contains("Revit may remove more");
    }

    [Test]
    public async Task DeleteImpact_SerializesWithContractNames()
    {
        var impact = DeletionSummary.BuildImpactPreview([1], [1, 2], Cats((1, "Walls"), (2, "Doors")), true);
        var json = CommandResponseJsonSerializer.Serialize(
            CommandResponse<ActionResultData>.Ok("delete", new ActionResultData { DeleteImpact = impact }, 1));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var node = doc.RootElement.GetProperty("data").GetProperty("deleteImpact");
        await Assert.That(node.GetProperty("requestedCount").GetInt32()).IsEqualTo(1);
        await Assert.That(node.GetProperty("totalDeletedCount").GetInt32()).IsEqualTo(2);
        await Assert.That(node.GetProperty("cascadedCount").GetInt32()).IsEqualTo(1);
        await Assert.That(node.GetProperty("categories").GetArrayLength()).IsEqualTo(2);
        await Assert.That(node.GetProperty("sampleCascadedIds")[0].GetInt64()).IsEqualTo(2);
        await Assert.That(node.GetProperty("worksharedRollbackWarning").GetString()).IsNotNull();
    }

    [Test]
    public async Task DeleteImpact_WithoutCascade_SerializesZeroAndFalse()
    {
        var impact = DeletionSummary.BuildImpactPreview([1], [1], Cats((1, "Walls")));
        var json = CommandResponseJsonSerializer.Serialize(
            CommandResponse<ActionResultData>.Ok("delete", new ActionResultData { DeleteImpact = impact }, 1));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var node = doc.RootElement.GetProperty("data").GetProperty("deleteImpact");
        await Assert.That(node.GetProperty("cascadedCount").GetInt32()).IsEqualTo(0);
        await Assert.That(node.GetProperty("omittedCategoryCount").GetInt32()).IsEqualTo(0);
        await Assert.That(node.GetProperty("truncated").GetBoolean()).IsFalse();
        await Assert.That(node.GetProperty("sampleCascadedIds").GetArrayLength()).IsEqualTo(0);
        await Assert.That(node.TryGetProperty("worksharedRollbackWarning", out _)).IsFalse();
        var category = node.GetProperty("categories")[0];
        await Assert.That(category.GetProperty("cascadedCount").GetInt32()).IsEqualTo(0);
        await Assert.That(category.GetProperty("truncated").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task DeleteImpact_CascadedOnlyCategory_SerializesZeroRequested()
    {
        var impact = DeletionSummary.BuildImpactPreview([1], [1, 2], Cats((1, "Walls"), (2, "Doors")));
        var json = CommandResponseJsonSerializer.Serialize(
            CommandResponse<ActionResultData>.Ok("delete", new ActionResultData { DeleteImpact = impact }, 1));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var doors = doc.RootElement.GetProperty("data").GetProperty("deleteImpact").GetProperty("categories").EnumerateArray()
            .Single(category => category.GetProperty("category").GetString() == "Doors");
        await Assert.That(doors.GetProperty("requestedCount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task PreviewText_ThirtyCascadedCategories_CountsBeyondThePayloadCap()
    {
        var ids = Enumerable.Range(1, 31).Select(i => (long)i).ToList();
        var cats = ids.ToDictionary(i => i, i => i == 1 ? "Walls" : $"Category {i:00}");
        var impact = DeletionSummary.BuildImpactPreview([1], ids, cats);
        await Assert.That(impact.Categories.Count).IsEqualTo(20);
        await Assert.That(DeletionSummary.PreviewText(impact, "Model")).Contains("(+25 more categories)");
    }

    [Test]
    [Arguments(1, "1 element at commit")]
    [Arguments(66, "66 elements at commit")]
    public async Task ExtraWarning_UsesPlural(int extra, string expected) =>
        await Assert.That(DeletionSummary.ExtraWarning(extra)).Contains(expected);
}
