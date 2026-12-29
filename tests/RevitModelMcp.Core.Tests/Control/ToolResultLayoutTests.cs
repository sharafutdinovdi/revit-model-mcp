using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ToolResultLayoutTests
{
    [Test]
    public async Task ObjectBecomesPropertiesAndToneCalloutsWithoutRawJson()
    {
        var value = new Dictionary<string, object?>
        {
            ["summary"] = "View cannot be filtered.",
            ["elementId"] = 12345L,
            ["viewName"] = "Level 1",
            ["isTemplate"] = false,
            ["causes"] = new List<object?> { "Template locks the filter", "Filter is not applied" },
            ["clues"] = new List<object?> { "Check template V/G overrides" }
        };

        var document = ToolResultLayout.Parse(value, null, null);

        await Assert.That(document.LeadSummary).IsEqualTo("View cannot be filtered.");
        await Assert.That(document.Properties.Any(p => p.Label == "Element ID" && p.Value == "12345")).IsTrue();
        await Assert.That(document.Properties.Any(p => p.Label == "View" && p.Value == "Level 1")).IsTrue();
        await Assert.That(document.Properties.Any(p => p.Label == "Is template" && p.Value == "No")).IsTrue();
        await Assert.That(document.Callouts.Single(c => c.Heading == "Causes").Tone).IsEqualTo("error");
        await Assert.That(document.Callouts.Single(c => c.Heading == "Causes").Items.Count).IsEqualTo(2);
        await Assert.That(document.Callouts.Single(c => c.Heading == "Clues").Tone).IsEqualTo("info");
        await Assert.That(document.BodyText).IsNull();
        await Assert.That(document.ElementIds.SequenceEqual(new long[] { 12345 })).IsTrue();
        await Assert.That(document.Badges.Any(b => b.Text == "2 causes" && b.Tone == "error")).IsTrue();
    }

    [Test]
    public async Task PipeReportBecomesBadgesTableAndElementIds()
    {
        var text = "Views audit\nID | Category | Name | ViewType\n101 | Views | Level 1 | Plan\n102 | Views | Level 2 | Plan\n102 | Views | Dup | Plan\n\n"
            + "Confirmed blockers\n- Template is locked\n\nReview\n- Check filters";

        var document = ToolResultLayout.Parse(text, null, new[] { "line one" });

        await Assert.That(document.LeadSummary).IsEqualTo("Views audit");
        await Assert.That(document.Table).IsNotNull();
        await Assert.That(document.Table!.Columns.SequenceEqual(new[] { "ID", "Category", "Name", "ViewType" })).IsTrue();
        await Assert.That(document.Table.Rows.Length).IsEqualTo(3);
        await Assert.That(document.ElementIds.SequenceEqual(new long[] { 101, 102 })).IsTrue();
        await Assert.That(document.Badges.Any(b => b.Text == "1 confirmed blocker" && b.Tone == "error")).IsTrue();
        await Assert.That(document.Callouts.Single(c => c.Heading == "Review").Tone).IsEqualTo("info");
        await Assert.That(document.BodyText).IsNull();
        await Assert.That(document.DetailsLog!.Contains("line one")).IsTrue();
    }

    [Test]
    public async Task HeaderlessPipeRowsGetInferredColumnsAndHeaderRowIsDetectedByContent()
    {
        var headerless = ToolResultLayout.Parse("501 | Wall | Basic\n502 | Door | Single", null, null);
        var paired = ToolResultLayout.Parse("Pair | Counts\nA x B | 12\nA x C | 7", null, null);

        await Assert.That(headerless.Table!.Columns[0]).IsEqualTo("ID");
        await Assert.That(headerless.Table.Rows.Length).IsEqualTo(2);
        await Assert.That(paired.Table!.Columns.SequenceEqual(new[] { "Pair", "Counts" })).IsTrue();
        await Assert.That(paired.Table.Rows.Length).IsEqualTo(2);
    }

    [Test]
    public async Task LeadCountsBecomeBadges()
    {
        var document = ToolResultLayout.Parse(null, "19 unused templates, 0 CAD imports, 2 warnings", null);

        await Assert.That(document.Badges.Select(b => b.Text).SequenceEqual(new[] { "2 warnings", "19 unused templates", "0 CAD imports" })).IsTrue();
        await Assert.That(document.Badges[0].Tone).IsEqualTo("warning");
    }

    [Test]
    [Arguments("count", 2L, "2 rows")]
    [Arguments("roomCount", 2L, "2 room")]
    [Arguments("count", 5L, "2 rows|5 items")]
    [Arguments("warningCount", 2L, "2 rows|2 warning")]
    public async Task RowCountIsShownOnce(string key, long count, string expected)
    {
        var value = new Dictionary<string, object?>
        {
            [key] = count,
            ["columns"] = new List<object?> { "Name" },
            ["rows"] = new List<object?> { new List<object?> { "Plan A" }, new List<object?> { "Plan B" } }
        };

        var document = ToolResultLayout.Parse(value, null, null);

        await Assert.That(string.Join("|", document.Badges.Select(badge => badge.Text).OrderBy(text => text, StringComparer.Ordinal))).IsEqualTo(expected);
    }

    [Test]
    public async Task PlainStringKeepsLeadAndKeepsProseAsBody()
    {
        var single = ToolResultLayout.Parse("All rooms are named.", null, null);
        var multi = ToolResultLayout.Parse("Checked 42 rooms.\nAll names are unique.", "Names checked", null);

        await Assert.That(single.LeadSummary).IsEqualTo("All rooms are named.");
        await Assert.That(single.Table).IsNull();
        await Assert.That(multi.LeadSummary).IsEqualTo("Names checked");
        await Assert.That(multi.BodyText).IsEqualTo("Checked 42 rooms.\nAll names are unique.");
    }

    [Test]
    public async Task ArrayOfObjectsAndColumnsRowsBecomeTables()
    {
        var items = new List<object?>
        {
            new Dictionary<string, object?> { ["name"] = "Plan A", ["elementId"] = 7L },
            new Dictionary<string, object?> { ["name"] = "Plan B", ["elementId"] = 9L }
        };
        var receipt = new Dictionary<string, object?>
        {
            ["summary"] = "Two rows",
            ["columns"] = new List<object?> { "Element ID", "Status" },
            ["rows"] = new List<object?> { new List<object?> { 11L, "ok" }, new List<object?> { 12L, "skipped" } }
        };

        var list = ToolResultLayout.Parse(items, null, null);
        var table = ToolResultLayout.Parse(receipt, null, null);

        await Assert.That(list.Table!.Columns.SequenceEqual(new[] { "Name", "Element ID" })).IsTrue();
        await Assert.That(list.Table.Rows[1][0]).IsEqualTo("Plan B");
        await Assert.That(list.ElementIds.SequenceEqual(new long[] { 7, 9 })).IsTrue();
        await Assert.That(table.LeadSummary).IsEqualTo("Two rows");
        await Assert.That(table.Table!.Rows[0].SequenceEqual(new[] { "11", "ok" })).IsTrue();
        await Assert.That(table.ElementIds.SequenceEqual(new long[] { 11, 12 })).IsTrue();
    }

    [Test]
    public async Task NeutralAuditStaysCalmAndShortLeadingLineBecomesCaption()
    {
        var text = "Pre-issue model cleanup:\n- Sample_Model\n- Unused view templates: 19 found, 0 protected\n\n"
            + "All categories | page 1 of 7\n"
            + "2077719 | Unused view templates | Architectural - Camera View - Interior | ThreeD\n"
            + "2077720 | Unused view templates | Architectural - Plan | Plan\n"
            + "2077721 | Unused view templates | Architectural - Section | Section";

        var document = ToolResultLayout.Parse(text, null, null);

        var section = document.Callouts.Single();
        await Assert.That(section.Tone).IsEqualTo("neutral");
        await Assert.That(document.Badges.Any(b => b.Tone is "error" or "warning")).IsFalse();
        await Assert.That(document.Table!.HasExplicitHeaders).IsFalse();
        await Assert.That(document.Table.Caption).IsEqualTo("All categories | page 1 of 7");
        await Assert.That(document.Table.Columns.Length).IsEqualTo(4);
        await Assert.That(document.Table.Columns.Any(c => c.StartsWith("Column"))).IsFalse();
        await Assert.That(document.Table.Rows.Length).IsEqualTo(3);
    }

    [Test]
    public async Task BlockersStayErrorAndAdditionalChecksStayInfo()
    {
        var text = "Confirmed blockers\n- Template is locked\n\nAdditional checks\n- Check filters";

        var document = ToolResultLayout.Parse(text, null, null);

        await Assert.That(document.Callouts.Single(c => c.Heading == "Confirmed blockers").Tone).IsEqualTo("error");
        await Assert.That(document.Callouts.Single(c => c.Heading == "Additional checks").Tone).IsEqualTo("info");
    }
}
