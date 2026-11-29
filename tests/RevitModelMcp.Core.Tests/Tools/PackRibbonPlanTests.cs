using System.IO;
using System.Runtime.Serialization.Json;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Tests.Tools;

public sealed class PackRibbonPlanTests
{
    [Test]
    public async Task ExistingButtonsKeepTheirCommandIdentityAcrossVisibilityAndReinstall()
    {
        var plan = new PackRibbonPlan();
        var original = new PackRibbonMember("studio.rooms", "check_names");
        var otherPack = new PackRibbonMember("studio.links", original.OriginalName);
        var otherMember = new PackRibbonMember(original.PackId, "export_rooms");

        await Assert.That(plan.Reserve(original)).IsEqualTo(0);
        await Assert.That(plan.Reserve(otherPack)).IsEqualTo(1);
        await Assert.That(plan.Reserve(otherMember)).IsEqualTo(2);
        await Assert.That(plan.Reserve(original)).IsEqualTo(0);
    }

    [Test]
    public async Task RuntimeCommandExhaustionNeedsRestartWithoutRecyclingStaleSlots()
    {
        var plan = new PackRibbonPlan();
        var first = new PackRibbonMember("studio.rooms", "room_0");
        var next = new PackRibbonMember("studio.rooms", "new_member");
        for (var index = 0; index < PackRibbonPlan.CommandCapacity; index++)
            plan.Reserve(new PackRibbonMember(first.PackId, $"room_{index}"));

        await Assert.That(plan.Reserve(next)).IsNull();
        await Assert.That(plan.Reserve(first)).IsEqualTo(0);
        await Assert.That(new PackRibbonPlan().Reserve(next)).IsEqualTo(0);
        await Assert.That(PackRibbonPlan.FitsPermanently(99, addsPack: true)).IsFalse();
        await Assert.That(PackRibbonPlan.FitsPermanently(99, addsPack: false)).IsTrue();
        await Assert.That(PackRibbonPlan.FitsPermanently(98, addsPack: true)).IsTrue();
    }

    [Test]
    public async Task HiddenMissingAndDetachedMembersDoNotAppearInPackPanels()
    {
        var member = new PackReviewMember("find_rooms", "studio_rooms_find_rooms", false, "managed");

        await Assert.That(PackRibbonPlan.IsVisible(member, hidden: false)).IsTrue();
        await Assert.That(PackRibbonPlan.IsVisible(member, hidden: true)).IsFalse();
        await Assert.That(PackRibbonPlan.IsVisible(member with { LocallyModified = true, Disposition = "modified" }, hidden: false)).IsFalse();
        await Assert.That(PackRibbonPlan.IsVisible(member with { Disposition = "missing" }, hidden: false)).IsFalse();
    }

    [Test]
    public async Task ChangedBindingsAndReassignedFinalNamesRefuseStaleCommands()
    {
        var member = new PackRibbonMember("studio.rooms", "find_rooms");
        var button = new PackRibbonBinding(member, "studio_rooms_find_rooms", "approved-binding", "auto");

        await Assert.That(PackRibbonPlan.CanRun(button, member, button.Name, button.Revision, "auto")).IsTrue();
        await Assert.That(PackRibbonPlan.CanRun(button, member with { OriginalName = "report_rooms" }, button.Name, button.Revision, "auto")).IsFalse();
        await Assert.That(PackRibbonPlan.CanRun(button, member, "find_rooms", button.Revision, "auto")).IsFalse();
        await Assert.That(PackRibbonPlan.CanRun(button, member, button.Name, "changed-binding", "auto")).IsFalse();
        await Assert.That(PackRibbonPlan.CanRun(button, member, button.Name, button.Revision, "group")).IsFalse();
    }

    [Test]
    public async Task NativeLayoutUsesLargeButtonsUpToThreeToolsThenOverflow()
    {
        await Assert.That(PackRibbonPlan.Position(1)).IsEqualTo(PackRibbonPlan.Placement.Large);
        await Assert.That(PackRibbonPlan.Position(2)).IsEqualTo(PackRibbonPlan.Placement.Large);
        await Assert.That(PackRibbonPlan.Position(3)).IsEqualTo(PackRibbonPlan.Placement.Large);
        await Assert.That(PackRibbonPlan.Position(4)).IsEqualTo(PackRibbonPlan.Placement.Overflow);
    }

    [Test]
    public async Task CompactLayoutStacksUpToSixToolsThenOverflows()
    {
        await Assert.That(PackRibbonPlan.Position(1, compact: true)).IsEqualTo(PackRibbonPlan.Placement.Compact);
        await Assert.That(PackRibbonPlan.Position(6, compact: true)).IsEqualTo(PackRibbonPlan.Placement.Compact);
        await Assert.That(PackRibbonPlan.Position(7, compact: true)).IsEqualTo(PackRibbonPlan.Placement.Overflow);
        await Assert.That(PackRibbonPlan.Position(3, compact: false)).IsEqualTo(PackRibbonPlan.Placement.Large);
    }

    [Test]
    public async Task CompactRibbonSurvivesSerializationAndDefaultsToLarge()
    {
        var serializer = new DataContractJsonSerializer(typeof(ToolPresentation));
        using var stream = new MemoryStream();
        serializer.WriteObject(stream, new ToolPresentation { CompactRibbon = true });
        stream.Position = 0;
        await Assert.That(((ToolPresentation)serializer.ReadObject(stream)!).CompactRibbon).IsTrue();

        using var legacy = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"Label\":\"x\"}"));
        await Assert.That(((ToolPresentation)serializer.ReadObject(legacy)!).CompactRibbon).IsFalse();
    }
}
