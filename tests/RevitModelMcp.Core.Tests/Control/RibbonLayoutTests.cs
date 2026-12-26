using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class RibbonLayoutTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "model-mcp-ribbon-" + Guid.NewGuid().ToString("N"));
        internal ToolStore Tools => new(Path.Combine(_root, "tools-v2"));
        internal RibbonLayoutStore Layouts => new(Tools);
        internal string File => Path.Combine(Tools.DirectoryPath, RibbonLayoutStore.FileName);

        internal void Write(string text)
        {
            Directory.CreateDirectory(Tools.DirectoryPath);
            System.IO.File.WriteAllText(File, text);
        }

        internal void SaveTool(string name) => Tools.Save(new ToolDefinition
        {
            Name = name,
            Description = "Description",
            Parameters = "{\"type\":\"object\"}",
            Mode = "read",
            Code = "return 1;",
            Revision = ToolDefinition.Hash("return 1;"),
            Created = "2026-01-02T03:04:05Z"
        });

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private static RibbonLayout Layout(params RibbonGroupLayout[] groups) => new(["fav_tool"], groups);
    private static RibbonGroupLayout Group(string label, params string[] tools) => new(label, RibbonPlaceKind.Menu, tools);

    [Test]
    public async Task SavedLayoutIsReadBackWithTheStoreSnapshot()
    {
        using var fixture = new Fixture();
        await Assert.That(fixture.Layouts.Load().Status).IsEqualTo(RibbonLayoutStatus.None);
        var layout = Layout(Group("Двери & <doors>", "door_tool"), new RibbonGroupLayout("Walls", RibbonPlaceKind.SmallButtons, ["wall_a", "wall_b"], true));
        fixture.Layouts.Save(layout, fixture.Layouts.Load().Stamp);
        var stored = ToolStoreSnapshot.Read(fixture.Tools).Layout;
        await Assert.That(stored.Status).IsEqualTo(RibbonLayoutStatus.Loaded);
        await Assert.That(stored.Notice).IsNull();
        await Assert.That(stored.Layout!.Favorites.SequenceEqual(["fav_tool"])).IsTrue();
        foreach (var (actual, expected) in stored.Layout.Groups.Zip(layout.Groups))
        {
            await Assert.That(actual with { Tools = expected.Tools }).IsEqualTo(expected);
            await Assert.That(actual.Tools.SequenceEqual(expected.Tools)).IsTrue();
        }
        await Assert.That(stored.Layout.Groups.Count).IsEqualTo(2);
        await Assert.That(fixture.Tools.List().Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("")]
    [Arguments("not json")]
    [Arguments("[]")]
    [Arguments("{\"Favorites\":[],\"Groups\":[]}")]
    [Arguments("{\"Version\":0,\"Favorites\":[],\"Groups\":[]}")]
    [Arguments("{\"Version\":1}")]
    [Arguments("{\"Version\":1,\"Favorites\":[],\"Groups\":[null]}")]
    [Arguments("{\"Version\":1,\"Favorites\":[],\"Groups\":[{\"Label\":\"\",\"Kind\":\"menu\",\"Tools\":[]}]}")]
    [Arguments("{\"Version\":1,\"Favorites\":[],\"Groups\":[{\"Label\":\"Doors\",\"Kind\":\"wheel\",\"Tools\":[]}]}")]
    public async Task DamagedLayoutUsesTheDefaultOrderAndIsKeptWhenReplaced(string content)
    {
        using var fixture = new Fixture();
        fixture.Write(content);
        var stored = fixture.Layouts.Load();
        await Assert.That(stored.Status).IsEqualTo(RibbonLayoutStatus.Damaged);
        await Assert.That(stored.Layout).IsNull();
        await Assert.That(stored.Notice).IsNotNull();
        await Assert.That(File.ReadAllText(fixture.File)).IsEqualTo(content);
        fixture.Layouts.Save(Layout(), stored.Stamp);
        await Assert.That(fixture.Layouts.Load().Status).IsEqualTo(RibbonLayoutStatus.Loaded);
        await Assert.That(File.ReadAllText(Path.Combine(fixture.Tools.DirectoryPath, RibbonLayoutStore.DamagedFileName))).IsEqualTo(content);
    }

    [Test]
    public async Task AnOversizedLayoutIsDamaged()
    {
        using var fixture = new Fixture();
        fixture.Write("{\"Version\":1,\"Favorites\":[],\"Groups\":[]}" + new string(' ', RibbonLayoutStore.MaxBytes));
        await Assert.That(fixture.Layouts.Load().Status).IsEqualTo(RibbonLayoutStatus.Damaged);
    }

    [Test]
    public async Task ALayoutFromANewerVersionIsNeverOverwritten()
    {
        using var fixture = new Fixture();
        const string content = "{\"Version\":2,\"Rows\":{\"anything\":[1,2]}}";
        fixture.Write(content);
        var stored = fixture.Layouts.Load();
        await Assert.That(stored.Status).IsEqualTo(RibbonLayoutStatus.Newer);
        await Assert.That(stored.Notice).Contains("newer version");
        Assert.Throws<InvalidOperationException>(() => fixture.Layouts.Save(Layout(), stored.Stamp));
        await Assert.That(File.ReadAllText(fixture.File)).IsEqualTo(content);
    }

    [Test]
    public async Task ALargeLayoutFromANewerVersionIsNeverOverwritten()
    {
        using var fixture = new Fixture();
        var content = "{\"Rows\":\"" + new string('x', RibbonLayoutStore.MaxBytes * 2) + "\",\"Version\":2}";
        fixture.Write(content);
        var stored = fixture.Layouts.Load();
        await Assert.That(stored.Status).IsEqualTo(RibbonLayoutStatus.Newer);
        Assert.Throws<InvalidOperationException>(() => fixture.Layouts.Save(Layout(), stored.Stamp));
        await Assert.That(File.ReadAllText(fixture.File)).IsEqualTo(content);
    }

    [Test]
    public async Task RepeatedAndUnknownToolNamesDoNotDamageALayout()
    {
        using var fixture = new Fixture();
        fixture.Write("{\"Version\":1,\"Favorites\":[\"a_tool\",\"a_tool\",\"Not a name\"],\"Groups\":[{\"Label\":\"Doors\",\"Kind\":\"menu\",\"Tools\":[\"a_tool\",null]}]}");
        var stored = fixture.Layouts.Load();
        await Assert.That(stored.Status).IsEqualTo(RibbonLayoutStatus.Loaded);
        var plan = RibbonPlan.Create(stored.Layout, ["a_tool"]);
        await Assert.That(plan.Count).IsEqualTo(1);
        fixture.Layouts.Save(new RibbonDraft(plan, stored.Layout, []).ToLayout(), stored.Stamp);
    }

    [Test]
    public async Task AChangeByAnotherProcessIsNotOverwritten()
    {
        using var fixture = new Fixture();
        fixture.SaveTool("door_tool");
        var read = fixture.Layouts.Load();
        fixture.Layouts.Save(Layout(Group("Theirs")), read.Stamp);
        var changed = Assert.Throws<RibbonLayoutChangedException>(() =>
            fixture.Layouts.Save(Layout(Group("Mine")), read.Stamp, new Dictionary<string, bool> { ["door_tool"] = true }));
        await Assert.That(fixture.Layouts.Load().Layout!.Groups.Single().Label).IsEqualTo("Theirs");
        await Assert.That(fixture.Tools.GetWithPresentation("door_tool").Presentation.Hidden).IsFalse();
        fixture.Layouts.Save(Layout(Group("Mine")), changed.Stamp);
        await Assert.That(fixture.Layouts.Load().Layout!.Groups.Single().Label).IsEqualTo("Mine");
    }

    [Test]
    public async Task SaveChangesSwitchesAndSkipsDeletedTools()
    {
        using var fixture = new Fixture();
        fixture.SaveTool("door_tool");
        var presentations = new ToolPresentationStore(fixture.Tools.PresentationDirectory);
        presentations.Save("door_tool", ToolPresentationStore.Defaults("door_tool", "Doors") with { Order = 4 });
        fixture.Layouts.Save(Layout(Group("Doors", "door_tool", "deleted_tool")), fixture.Layouts.Load().Stamp,
            new Dictionary<string, bool> { ["door_tool"] = true, ["deleted_tool"] = false });
        await Assert.That(presentations.Get("door_tool", null)).IsEqualTo(ToolPresentationStore.Defaults("door_tool", "Doors") with { Order = 4, Hidden = true });
        await Assert.That(File.Exists(Path.Combine(fixture.Tools.PresentationDirectory, "deleted_tool.json"))).IsFalse();
        await Assert.That(fixture.Layouts.Load().Status).IsEqualTo(RibbonLayoutStatus.Loaded);
    }

    [Test]
    public async Task ARefusedGateWritesNothing()
    {
        using var fixture = new Fixture();
        Assert.Throws<InvalidOperationException>(() => fixture.Layouts.Save(Layout(), "none", gate: () => throw new InvalidOperationException("locked")));
        await Assert.That(fixture.Layouts.Load().Status).IsEqualTo(RibbonLayoutStatus.None);
    }

    [Test]
    public async Task SaveRefusesALayoutThatBreaksALimit()
    {
        using var fixture = new Fixture();
        var refused = new[]
        {
            Layout(Enumerable.Range(0, 13).Select(index => Group("Group " + index)).ToArray()),
            Layout(Group("Doors"), Group("DOORS")),
            Layout(Group("Favorites")),
            Layout(Group("Doors", "fav_tool")),
            Layout(Group("Doors", "Not a name")),
            Layout(Group("  ")),
            Layout(Group("Two\nlines")),
            Layout(Group("Hidden\u202Emark")),
            Layout(Group(new string('x', 41)))
        };
        foreach (var layout in refused) Assert.Throws<ArgumentException>(() => fixture.Layouts.Save(layout, "none"));
        fixture.Layouts.Save(Layout(Enumerable.Range(0, 12).Select(index => Group("Group " + index)).Append(Group(new string('x', 40))).Skip(1).ToArray()), "none");
        await Assert.That(fixture.Layouts.Load().Layout!.Groups.Count).IsEqualTo(12);
    }

    [Test]
    public async Task ALayoutFor188ToolsWithLongNamesFitsTheFileLimit()
    {
        using var fixture = new Fixture();
        var names = Enumerable.Range(0, 188).Select(index => $"tool_{index:D3}_" + new string('x', 39)).ToArray();
        var groups = Enumerable.Range(0, 12).Select(index => Group($"{index:D2}" + new string('ж', 38), names.Skip(8 + index * 15).Take(15).ToArray())).ToArray();
        fixture.Layouts.Save(new RibbonLayout(names.Take(8).ToArray(), groups), "none");
        await Assert.That(RibbonPlan.Create(fixture.Layouts.Load().Layout, names).Count).IsEqualTo(188);
    }
}
