using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class RibbonDraftTests
{
    private static string[] Names(int count) => Enumerable.Range(0, count).Select(index => $"tool_{index:D3}").ToArray();

    private static RibbonDraft Draft(RibbonLayout? layout, string[] visible, params string[] hidden) => new(RibbonPlan.Create(layout, visible), layout, hidden);

    private static RibbonLayout Layout(params string[] doors) => new(["fav_tool"], [new RibbonGroupLayout("Doors", RibbonPlaceKind.Menu, doors)]);

    [Test]
    public async Task FirstEditKeepsTheRibbonTheUserSees()
    {
        var names = Names(30);
        var layout = Draft(null, names).ToLayout();
        await Assert.That(layout.Favorites.SequenceEqual(names.Take(8))).IsTrue();
        await Assert.That(layout.Groups.Select(group => group.Label).SequenceEqual(["More", "More 2"])).IsTrue();
        await Assert.That(RibbonPlan.Create(layout, names).Places.SelectMany(place => place.Tools).SequenceEqual(names)).IsTrue();
        await Assert.That(RibbonPlan.Create(layout, [.. names, "new_tool"]).PlaceOf("new_tool")!.Label).IsEqualTo("More 2");
    }

    [Test]
    public async Task HiddenToolsKeepTheirPlaceAndDeletedToolsLoseIt()
    {
        var draft = Draft(Layout("deleted_tool", "off_tool", "door_tool"), ["fav_tool", "door_tool"], "off_tool");
        await Assert.That(draft.Shown(1).SequenceEqual(["door_tool"])).IsTrue();
        await Assert.That(draft.ToLayout().Groups[0].Tools.SequenceEqual(["off_tool", "door_tool"])).IsTrue();
        await Assert.That(draft.HiddenChanges().Count).IsEqualTo(0);
    }

    [Test]
    public async Task AddingAndRemovingToolsChangesTheirSwitches()
    {
        var draft = Draft(Layout("door_tool"), ["fav_tool", "door_tool"], "off_tool");
        draft.Add(["off_tool", "fav_tool"], 1);
        draft.Remove(["door_tool"]);
        await Assert.That(draft.Shown(0).Count).IsEqualTo(0);
        await Assert.That(draft.ToLayout().Groups[0].Tools.SequenceEqual(["off_tool", "fav_tool"])).IsTrue();
        var changes = draft.HiddenChanges();
        await Assert.That(changes.Count).IsEqualTo(2);
        await Assert.That(changes["off_tool"]).IsFalse();
        await Assert.That(changes["door_tool"]).IsTrue();
        draft.Add(["door_tool"], 0);
        await Assert.That(draft.HiddenChanges().ContainsKey("door_tool")).IsFalse();
    }

    [Test]
    public async Task AFullPlaceRefusesTheWholeSelection()
    {
        var names = Names(20);
        var draft = Draft(new RibbonLayout(names.Take(7).ToArray(), [new RibbonGroupLayout("Doors", RibbonPlaceKind.Menu, names.Skip(7).ToArray())]), names, "off_tool");
        var error = Assert.Throws<InvalidOperationException>(() => draft.MoveTo([names[7], names[8]], 0));
        await Assert.That(error.Message).IsEqualTo("Favorites has room for 1 more tool.");
        await Assert.That(draft.Count(0)).IsEqualTo(7);
        draft.MoveTo([names[7]], 0);
        error = Assert.Throws<InvalidOperationException>(() => draft.Add(["off_tool"], 0));
        await Assert.That(error.Message).IsEqualTo("Favorites is full (8 / 8).");
        await Assert.That(draft.IsHidden("off_tool")).IsTrue();
        draft.MoveTo(["off_tool"], 0);
        await Assert.That(draft.Count(0)).IsEqualTo(8);
        await Assert.That(draft.HiddenChanges().Count).IsEqualTo(0);
    }

    [Test]
    public async Task DeletingAGroupMovesItsToolsOrTakesThemOffTheRibbon()
    {
        var draft = Draft(Layout("door_tool"), ["fav_tool", "door_tool"]);
        draft.DeleteGroup(1, 0);
        await Assert.That(draft.Shown(0).SequenceEqual(["fav_tool", "door_tool"])).IsTrue();
        await Assert.That(draft.ToLayout().Groups.Count).IsEqualTo(0);

        draft = Draft(Layout("door_tool"), ["fav_tool", "door_tool"]);
        draft.DeleteGroup(1, null);
        await Assert.That(draft.HiddenChanges()["door_tool"]).IsTrue();
        await Assert.That(draft.PlaceOf("door_tool")).IsEqualTo(-1);
        Assert.Throws<ArgumentOutOfRangeException>(() => draft.DeleteGroup(0, null));
    }

    [Test]
    public async Task GroupsAreNamedOrderedAndLimited()
    {
        var draft = Draft(null, []);
        await Assert.That(draft.AddGroup(" Doors ", RibbonPlaceKind.Menu)).IsEqualTo(1);
        draft.AddGroup("Walls", RibbonPlaceKind.SmallButtons);
        await Assert.That(draft.LabelRefusal("doors")).IsEqualTo("Doors already exists. Choose another name.");
        await Assert.That(draft.LabelRefusal("doors", 1)).IsNull();
        await Assert.That(draft.LabelRefusal("favorites")).IsNotNull();
        await Assert.That(draft.LabelRefusal("  ")).IsNotNull();
        Assert.Throws<ArgumentException>(() => draft.Rename(2, "DOORS"));
        draft.Rename(1, "Openings");
        await Assert.That(draft.MoveGroup(1, -1)).IsFalse();
        await Assert.That(draft.MoveGroup(1, 1)).IsTrue();
        draft.SetTakesNewTools(1, true);
        draft.SetTakesNewTools(2, true);
        draft.SetKind(2, RibbonPlaceKind.SmallButtons);
        var groups = draft.ToLayout().Groups;
        await Assert.That(groups.Select(group => group.Label).SequenceEqual(["Walls", "Openings"])).IsTrue();
        await Assert.That(groups.Select(group => group.TakesNewTools).SequenceEqual([false, true])).IsTrue();
        await Assert.That(groups[1].Kind).IsEqualTo(RibbonPlaceKind.SmallButtons);
        for (var index = 2; index < 12; index++) draft.AddGroup("Group " + index, RibbonPlaceKind.Menu);
        var error = Assert.Throws<InvalidOperationException>(() => draft.AddGroup("One more", RibbonPlaceKind.Menu));
        await Assert.That(error.Message).IsEqualTo(RibbonPlan.GroupLimitText);
    }

    [Test]
    public async Task MovingAToolPassesOverHiddenTools()
    {
        var draft = Draft(Layout("a_tool", "off_tool", "b_tool"), ["fav_tool", "a_tool", "b_tool"], "off_tool");
        await Assert.That(draft.Move("a_tool", -1)).IsFalse();
        await Assert.That(draft.Move("b_tool", -1)).IsTrue();
        await Assert.That(draft.Shown(1).SequenceEqual(["b_tool", "a_tool"])).IsTrue();
        await Assert.That(draft.Move("a_tool", 1)).IsFalse();
    }
}
