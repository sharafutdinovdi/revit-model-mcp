using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class RibbonPlanTests
{
    private static string[] Names(int count, string prefix = "tool") => Enumerable.Range(0, count).Select(index => $"{prefix}_{index:D3}").ToArray();

    private static RibbonGroupLayout Menu(string label, IReadOnlyList<string> tools, bool takesNewTools = false) =>
        new(label, RibbonPlaceKind.Menu, tools, takesNewTools);

    /// <summary>Groups with one visible tool each, or none where the kind is marked empty.</summary>
    private static IReadOnlyList<RibbonPlace> Groups(params (RibbonPlaceKind Kind, bool Empty)[] groups)
    {
        var layout = new RibbonLayout([], groups.Select((group, index) =>
            new RibbonGroupLayout("Group " + index, group.Kind, group.Empty ? [] : [$"tool_{index:D3}"])).ToArray());
        return RibbonPlan.Create(layout, layout.Groups.SelectMany(group => group.Tools)).Groups;
    }

    private static IReadOnlyList<RibbonPlace> Groups(params RibbonPlaceKind[] kinds) => Groups(kinds.Select(kind => (kind, false)).ToArray());

    private static string Show(IEnumerable<RibbonBlock?> blocks) => string.Join(" ", blocks.Select(block => block is { } built ? $"{built.Kind}{built.Index}" : "none"));

    private static string Shape(RibbonPlan plan) => string.Join(" | ", plan.Places.Select(place => $"{place.Label}:{place.Tools.Count}"));

    [Test]
    public async Task VisibleToolsKeepTheOrderOfTheOldRibbon()
    {
        ToolPresentation Presentation(string name) => ToolPresentationStore.Defaults(name, null) with
        {
            Order = name == "tool_029" ? -1 : 0,
            Hidden = name == "tool_000"
        };
        var visible = RibbonPlan.Visible(Enumerable.Reverse(Names(30)).Append("tool_005"), Presentation);
        await Assert.That(string.Join(",", visible)).IsEqualTo(string.Join(",", new[] { "tool_029" }.Concat(Names(29).Skip(1))));
    }

    [Test]
    [Arguments(0, "Favorites:0")]
    [Arguments(8, "Favorites:8")]
    [Arguments(24, "Favorites:8 | More:15 | More 2:1")]
    [Arguments(120, "Favorites:8 | More:15 | More 2:15 | More 3:15 | More 4:15 | More 5:15 | More 6:15 | More 7:15 | More 8:7")]
    public async Task WithoutALayoutEveryVisibleToolStaysReachable(int count, string expected)
    {
        var names = Names(count);
        var plan = RibbonPlan.Create(null, names);
        await Assert.That(Shape(plan)).IsEqualTo(expected);
        await Assert.That(plan.Places.SelectMany(place => place.Tools).SequenceEqual(names)).IsTrue();
        await Assert.That(plan.ListOnly.Count).IsEqualTo(0);
        await Assert.That(plan.OverflowNotice).IsNull();
        await Assert.That(plan.CounterText).IsEqualTo($"{count} of your tools on the ribbon (up to 188)");
    }

    [Test]
    public async Task TheRibbonHolds188ToolsAndReportsTheRest()
    {
        var plan = RibbonPlan.Create(null, Names(190));
        await Assert.That(plan.Count).IsEqualTo(188);
        await Assert.That(plan.Groups.Count).IsEqualTo(12);
        await Assert.That(plan.ListOnly.SequenceEqual(["tool_188", "tool_189"])).IsTrue();
        await Assert.That(plan.OverflowNotice).StartsWith("2 tools are switched on but have no place on the ribbon.");
        await Assert.That(plan.HasRoomFor("tool_188")).IsFalse();
        await Assert.That(plan.HasRoomFor("tool_000")).IsTrue();
        await Assert.That(RibbonPlan.Create(null, Names(187)).HasRoomFor("another")).IsTrue();
    }

    [Test]
    public async Task UserDefinedPlacesHold120And188Tools()
    {
        foreach (var count in new[] { 120, 188 })
        {
            var names = Names(count);
            var groups = Enumerable.Range(0, (count - 8 + 14) / 15).Select(index => new RibbonGroupLayout("Group " + index,
                index % 2 == 0 ? RibbonPlaceKind.Menu : RibbonPlaceKind.SmallButtons, names.Skip(8 + index * 15).Take(15).ToArray())).ToArray();
            var plan = RibbonPlan.Create(new RibbonLayout(names.Take(8).ToArray(), groups), Enumerable.Reverse(names));
            await Assert.That(plan.Places.SelectMany(place => place.Tools).SequenceEqual(names)).IsTrue();
            await Assert.That(plan.Groups.Select(group => group.Kind).SequenceEqual(groups.Select(group => group.Kind))).IsTrue();
            await Assert.That(plan.Groups.Any(group => group.Automatic)).IsFalse();
        }
    }

    [Test]
    public async Task UnknownRepeatedAndHiddenNamesDoNotTakeAPlace()
    {
        var layout = new RibbonLayout(["gone", "tool_002", "tool_002"], [Menu("Doors", ["tool_002", "hidden_tool", "tool_001", "gone"]), Menu("Walls", ["tool_001", "tool_000"])]);
        var plan = RibbonPlan.Create(layout, Names(3));
        await Assert.That(plan.Favorites.Tools.SequenceEqual(["tool_002"])).IsTrue();
        await Assert.That(plan.Groups[0].Tools.SequenceEqual(["tool_001"])).IsTrue();
        await Assert.That(plan.Groups[1].Tools.SequenceEqual(["tool_000"])).IsTrue();
        await Assert.That(plan.PlaceOf("hidden_tool")).IsNull();
        await Assert.That(plan.AssignedPlaceOf("hidden_tool")!.Label).IsEqualTo("Doors");
    }

    [Test]
    public async Task ANewToolGoesToTheMarkedGroupAndThenToMore()
    {
        var names = Names(17);
        var layout = new RibbonLayout([names[0]], [Menu("Doors", [names[1]]), Menu("New", [names[2]], takesNewTools: true)]);
        var plan = RibbonPlan.Create(layout, names);
        await Assert.That(Shape(plan)).IsEqualTo("Favorites:1 | Doors:1 | New:15");
        plan = RibbonPlan.Create(layout, [.. names, "late_tool"]);
        await Assert.That(plan.PlaceOf("late_tool")!.Label).IsEqualTo("More");
        await Assert.That(plan.PlaceOf("late_tool")!.Automatic).IsTrue();
    }

    [Test]
    public async Task WithALayoutANewToolDoesNotJoinFavorites()
    {
        var plan = RibbonPlan.Create(new RibbonLayout(["tool_000"], []), Names(2));
        await Assert.That(Shape(plan)).IsEqualTo("Favorites:1 | More:1");
    }

    [Test]
    public async Task AutomaticGroupsSkipLabelsTheUserTookAndStopAtTwelveGroups()
    {
        var names = Names(40);
        var plan = RibbonPlan.Create(new RibbonLayout([], [Menu("more", []), Menu("More 3", [])]), names);
        await Assert.That(Shape(plan)).IsEqualTo("Favorites:0 | more:0 | More 3:0 | More 2:15 | More 4:15 | More 5:10");

        var full = Enumerable.Range(0, 12).Select(index => Menu("Group " + index, [])).ToArray();
        plan = RibbonPlan.Create(new RibbonLayout([], full), names);
        await Assert.That(plan.Count).IsEqualTo(0);
        await Assert.That(plan.ListOnly.Count).IsEqualTo(40);
        await Assert.That(plan.HasRoomFor("tool_000")).IsFalse();
    }

    [Test]
    public async Task ToolsThatDoNotFitTheirPlaceMoveToMore()
    {
        var names = Names(25);
        var plan = RibbonPlan.Create(new RibbonLayout(names.Take(9).ToArray(), [Menu("Doors", names.Skip(9).ToArray())]), names);
        await Assert.That(Shape(plan)).IsEqualTo("Favorites:8 | Doors:15 | More:2");
        await Assert.That(plan.PlaceOf("tool_008")!.Label).IsEqualTo("More");
        await Assert.That(plan.AssignedPlaceOf("tool_008")!.Label).IsEqualTo("Favorites");
    }

    [Test]
    public async Task BlocksOfOneKindAreReusedInTheOrderTheyWereBuilt()
    {
        const RibbonPlaceKind menu = RibbonPlaceKind.Menu;
        const RibbonPlaceKind small = RibbonPlaceKind.SmallButtons;
        var (first, restart) = RibbonBlockPlan.Assign([], Groups(menu, small, menu));
        await Assert.That(Show(first)).IsEqualTo("Menu0 SmallButtons1 Menu2");
        await Assert.That(restart).IsFalse();

        // The small group moved first and the last menu was deleted: nothing new has to be built.
        var built = first.Select(block => block!.Value).ToArray();
        var (moved, _) = RibbonBlockPlan.Assign(built, Groups(small, menu));
        await Assert.That(Show(moved)).IsEqualTo("SmallButtons1 Menu0");

        var (changed, changeRestart) = RibbonBlockPlan.Assign(built, Groups(small, small, menu));
        await Assert.That(Show(changed)).IsEqualTo("SmallButtons1 SmallButtons3 Menu0");
        await Assert.That(changeRestart).IsFalse();
    }

    [Test]
    public async Task ANewKindNeedsARestartOnlyWhenNoBlockIsFree()
    {
        var built = Enumerable.Range(0, 12).Select(index => new RibbonBlock(index, RibbonPlaceKind.Menu)).ToArray();
        var wanted = Enumerable.Repeat(RibbonPlaceKind.Menu, 11).Append(RibbonPlaceKind.SmallButtons).ToArray();
        var groups = Groups(wanted);
        var (blocks, restart) = RibbonBlockPlan.Assign(built, groups);
        await Assert.That(restart).IsTrue();
        await Assert.That(blocks.Select(block => block!.Value.Index).Distinct().Count()).IsEqualTo(12);
        await Assert.That(blocks.All(block => built.Contains(block!.Value))).IsTrue();
        (_, restart) = RibbonBlockPlan.Assign(built.Take(11).ToArray(), groups);
        await Assert.That(restart).IsFalse();
    }

    [Test]
    public async Task AnEmptyGroupDoesNotTakeTheLastFreeBlock()
    {
        var built = Enumerable.Range(0, 11).Select(index => new RibbonBlock(index, RibbonPlaceKind.Menu)).ToArray();
        var groups = Groups(Enumerable.Repeat((RibbonPlaceKind.Menu, false), 10).Append((RibbonPlaceKind.SmallButtons, false)).Prepend((RibbonPlaceKind.SmallButtons, true)).ToArray());
        var (blocks, restart) = RibbonBlockPlan.Assign(built, groups);
        await Assert.That(restart).IsFalse();
        await Assert.That(blocks[0]).IsNull();
        await Assert.That(blocks[11]).IsEqualTo(new RibbonBlock(11, RibbonPlaceKind.SmallButtons));
    }

    [Test]
    public async Task ImportNoticeCountsTheTools()
    {
        await Assert.That(RibbonPlan.ImportOverflowNotice(1)).IsEqualTo("1 imported tool is in the list only because the ribbon has no free place.");
        await Assert.That(RibbonPlan.ImportOverflowNotice(3)).IsEqualTo("3 imported tools are in the list only because the ribbon has no free place.");
    }
}
