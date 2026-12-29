using System.IO;
using Autodesk.Revit.UI;
using Nice3point.Revit.Extensions;
using RevitModelMcp.Activity;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.Catalogue;

internal static class PackRibbon
{
    private sealed class PanelState(RibbonPanel panel)
    {
        internal RibbonPanel Panel { get; } = panel;
        internal SplitButton? More { get; set; }
        internal Dictionary<PackRibbonMember, ButtonState> Buttons { get; } = new();
        internal bool IsCompact { get; set; }
    }

    private sealed record ButtonState(PushButton Button, int Slot, bool InMenu);
    private sealed record Member(PackRibbonMember Identity, PackReviewMember Review, ToolPresentation Presentation, ToolDefinition Definition, int Position);
    private sealed record Appearance(string Label, string Description, string SmallPng, string LargePng, bool Dark);
    private static readonly Dictionary<string, PanelState> Panels = new(StringComparer.Ordinal);
    private static readonly Dictionary<int, PackRibbonBinding> Bindings = new();
    private static readonly Dictionary<int, Appearance> Appearances = new();
    private static PackRibbonPlan _plan = new();
    private static readonly StoreRefreshGate Gate = new();
    private static readonly BackgroundStoreRead<ToolStoreSnapshot?> Reader = new(Gate, () => ToolStoreSnapshot.TryRead(MyTools.Store));
    private static FileSystemWatcher? _watcher;
    private static bool _needsRestart;
    private static bool _themeHooked;

    /// <summary>Requests a read after a change in this process, so a read that started before it is not shown.</summary>
    internal static void RequestRefresh()
    {
        Reader.Outdate();
        Gate.Request();
    }

    internal static HashSet<string> ManagedNames(IEnumerable<PackCatalogEntry> catalogue) =>
        new(catalogue.SelectMany(pack => pack.Members).Where(member => member.Disposition == "managed").Select(member => member.FinalName), StringComparer.Ordinal);

    private static void WatchStore()
    {
        if (Gate.Watching || !Directory.Exists(ToolStore.DefaultDirectory)) return;
        _watcher?.Dispose();
        _watcher = null;
        var watcher = new FileSystemWatcher(ToolStore.DefaultDirectory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
        };
        watcher.Changed += (_, change) => Gate.PathChanged(change.Name);
        watcher.Created += (_, change) => Gate.PathChanged(change.Name);
        watcher.Deleted += (_, change) => Gate.PathChanged(change.Name);
        watcher.Renamed += (_, change) => Gate.PathRenamed(change.OldName, change.Name);
        watcher.Error += (_, _) => Gate.WatcherLost();
        Gate.WatcherStarted();
        try { watcher.EnableRaisingEvents = true; _watcher = watcher; }
        catch (IOException)
        {
            watcher.Dispose();
            Gate.WatcherLost();
        }
    }

    internal static void Dispose()
    {
        if (_themeHooked) PaneTheme.Changed -= RequestRefresh;
        _themeHooked = false;
        _watcher?.Dispose();
        _watcher = null;
        Gate.WatcherLost();
        Bindings.Clear();
        Appearances.Clear();
        Panels.Clear();
        _plan = new PackRibbonPlan();
        _needsRestart = false;
        RequestRefresh();
    }

    /// <summary>True when the pack's panel was built in the other layout and the chosen one applies after a Revit restart.</summary>
    internal static bool LayoutPending(string packId, bool compact) =>
        Panels.TryGetValue(packId, out var state) && state.Buttons.Count > 0 && state.IsCompact != compact;

    /// <summary>Updates the pack panels and the My tools panel at once, for an action that reports the result.</summary>
    internal static string? RefreshAll(UIApplication application)
    {
        // The background read holds the store lock.
        Reader.Finish();
        Gate.Request();
        if (!Gate.TryBegin(DateTime.UtcNow)) return BusyMessage;
        return Show(application, () =>
        {
            WatchStore();
            return ToolStoreSnapshot.TryRead(MyTools.Store);
        });
    }

    /// <summary>Shows a finished background read, or starts one when the store changed. Never waits for the store.</summary>
    internal static void Reconcile(UIApplication application)
    {
        try
        {
            // Watch before reading so a change made during the read is not lost.
            if (Reader.Poll(DateTime.UtcNow, WatchStore) is { } finished) Show(application, () => finished.GetAwaiter().GetResult());
        }
        catch (Exception exception) { Fail(exception); }
    }

    /// <summary>Applies one snapshot to both ribbons. While the store is busy the buttons stay as they are.</summary>
    private static string? Show(UIApplication application, Func<ToolStoreSnapshot?> read)
    {
        try
        {
            ToolStoreSnapshot? snapshot;
            try { snapshot = read(); }
            catch (Exception exception)
            {
                MyToolsRibbon.Hide(exception);
                throw;
            }
            if (snapshot is null)
            {
                Gate.StoreBusy(DateTime.UtcNow);
                return BusyMessage;
            }
            MyToolsRibbon.Apply(snapshot, name => application.CreateRibbonPanel(RibbonText.TabName, name));
            if (!Gate.Watching)
            {
                // The first read creates the store folder. Read again to cover the time before the watcher started.
                WatchStore();
                if (Gate.Watching) Gate.Request();
            }
            var catalogue = snapshot.Packs;
            if (!_themeHooked) { PaneTheme.Changed += RequestRefresh; _themeHooked = true; }
            var visible = new HashSet<string>(StringComparer.Ordinal);
            var openSlots = new HashSet<int>();
            var restart = false;
            foreach (var pack in catalogue.OrderBy(pack => pack.InstalledAt).ThenBy(pack => pack.Exchange.Pack.Id, StringComparer.Ordinal))
            {
                var manifest = pack.Exchange.Pack;
                var members = new List<Member>();
                for (var index = 0; index < pack.Members.Length; index++)
                {
                    var review = pack.Members[index];
                    if (!PackRibbonPlan.IsManaged(review) || !snapshot.TryGet(review.FinalName, out var saved)) continue;
                    var (definition, presentation) = saved!;
                    if (PackRibbonPlan.IsVisible(review, presentation.Hidden))
                        members.Add(new Member(new PackRibbonMember(manifest.Id, review.OriginalName), review, presentation, definition, index));
                }
                if (members.Count == 0) continue;
                members.Sort(static (left, right) =>
                {
                    var order = left.Presentation.Order.CompareTo(right.Presentation.Order);
                    return order != 0 ? order : left.Position.CompareTo(right.Position);
                });
                if (!Panels.TryGetValue(manifest.Id, out var state))
                {
                    if (!PackRibbonPlan.FitsPermanently(Panels.Count + MyToolsRibbon.PanelCount, addsPack: true)) { restart = true; continue; }
                    state = new PanelState(application.CreateRibbonPanel(RibbonText.TabName, "Model MCP pack " + manifest.Id));
                    Panels.Add(manifest.Id, state);
                }
                var title = manifest.Name.Replace('<', '‹').Replace('>', '›');
                if (state.Panel.Title != title) state.Panel.Title = title;
                if (AddMissingButtons(state, members)) restart = true;
                PushButton? firstMenuButton = null;
                var activeMenuButton = state.More?.CurrentButton;
                var currentRemains = false;
                var panelHasButtons = false;
                foreach (var member in members)
                {
                    if (!state.Buttons.TryGetValue(member.Identity, out var button)) continue;
                    var binding = new PackRibbonBinding(member.Identity, member.Review.FinalName,
                        member.Definition.ExecutionApprovalBinding(member.Presentation.TransactionMode), member.Presentation.TransactionMode);
                    Bindings[button.Slot] = binding;
                    openSlots.Add(button.Slot);
                    Show(button.Button, true);
                    panelHasButtons = true;
                    if (button.InMenu)
                    {
                        firstMenuButton ??= button.Button;
                        currentRemains |= activeMenuButton?.Name == button.Button.Name;
                    }
                    var appearance = new Appearance(member.Presentation.Label, member.Definition.Description,
                        member.Presentation.SmallPng, member.Presentation.LargePng, KitTheme.IsDark);
                    if (Appearances.TryGetValue(button.Slot, out var previous) && previous == appearance) continue;
                    button.Button.ItemText = appearance.Label;
                    button.Button.ToolTip = appearance.Label;
                    button.Button.LongDescription = appearance.Description;
                    button.Button.Image = ToolIcons.Load(member.Presentation, 16, appearance.Dark, member.Review.OriginalName);
                    button.Button.LargeImage = ToolIcons.Load(member.Presentation, 32, appearance.Dark, member.Review.OriginalName);
                    Appearances[button.Slot] = appearance;
                }
                if (state.More is not null)
                {
                    Show(state.More, firstMenuButton is not null);
                    if (firstMenuButton is not null && activeMenuButton is not null && !currentRemains)
                        state.More.CurrentButton = firstMenuButton;
                }
                if (panelHasButtons) visible.Add(manifest.Id);
            }
            foreach (var (id, state) in Panels)
            {
                var show = visible.Contains(id);
                if (state.Panel.Visible != show) state.Panel.Visible = show;
                if (state.Panel.Enabled != show) state.Panel.Enabled = show;
                if (!show && state.More is not null) Show(state.More, false);
                foreach (var button in state.Buttons.Values)
                {
                    if (openSlots.Contains(button.Slot)) continue;
                    Bindings.Remove(button.Slot);
                    Show(button.Button, false);
                }
            }
            if (restart && !_needsRestart) ActivityRecorder.RecordSystemNotice(RestartMessage);
            _needsRestart = restart;
            return restart ? RestartMessage : null;
        }
        catch (Exception exception) { return Fail(exception); }
    }

    private static string Fail(Exception exception)
    {
        Gate.ReadFailed();
        Bindings.Clear();
        foreach (var state in Panels.Values)
        {
            try { state.Panel.Enabled = false; state.Panel.Visible = false; }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { }
        }
        if (!_needsRestart) PluginLog.Warn("The pack buttons could not be updated. Restart Revit.", exception);
        if (!_needsRestart) ActivityRecorder.RecordSystemNotice(RestartMessage, failed: true);
        _needsRestart = true;
        return RestartMessage;
    }

    private static string BusyMessage => Loc.Source("Another Revit is using the tool store. The ribbon updates when it is free.");
    private static string RestartMessage => Loc.Source("Restart Revit to show all pack buttons.");

    private static bool AddMissingButtons(PanelState state, List<Member> members)
    {
        var wantCompact = members.Any(member => member.Presentation.CompactRibbon);
        // Revit cannot convert existing buttons between large and stacked, so a panel keeps the mode it was created in.
        var compact = state.Buttons.Count == 0 ? wantCompact : state.IsCompact;
        if (state.Buttons.Count == 0) state.IsCompact = compact;
        var placement = PackRibbonPlan.Position(members.Count, compact);
        var needsRestart = false;
        var stacked = new List<(Member Member, int Slot)>();
        foreach (var member in members)
        {
            if (state.Buttons.ContainsKey(member.Identity)) continue;
            var slot = _plan.Reserve(member.Identity);
            if (slot is null) { needsRestart = true; continue; }
            if (placement == PackRibbonPlan.Placement.Compact) { stacked.Add((member, slot.Value)); continue; }
            var useMenu = placement != PackRibbonPlan.Placement.Large || state.Buttons.Count >= 3 || state.More is not null;
            if (useMenu && state.More is null)
            {
                state.More = state.Panel.AddSplitButton("More tools");
                state.More.ItemText = Loc.T("More tools");
                state.More.IsSynchronizedWithCurrentItem = true;
            }
            var button = useMenu ? state.More!.AddPushButton(ButtonData(slot.Value, member)) : (PushButton)state.Panel.AddItem(ButtonData(slot.Value, member));
            state.Buttons.Add(member.Identity, new ButtonState(button, slot.Value, useMenu));
        }
        for (var index = 0; index < stacked.Count;)
        {
            var left = stacked.Count - index;
            var take = left == 1 ? 1 : left == 4 ? 2 : Math.Min(3, left);
            var group = stacked.GetRange(index, take);
            index += take;
            if (take == 1)
            {
                var (member, slot) = group[0];
                state.Buttons.Add(member.Identity, new ButtonState((PushButton)state.Panel.AddItem(ButtonData(slot, member)), slot, false));
                continue;
            }
            var items = take == 2
                ? state.Panel.AddStackedItems(ButtonData(group[0].Slot, group[0].Member), ButtonData(group[1].Slot, group[1].Member))
                : state.Panel.AddStackedItems(ButtonData(group[0].Slot, group[0].Member), ButtonData(group[1].Slot, group[1].Member), ButtonData(group[2].Slot, group[2].Member));
            for (var item = 0; item < take; item++)
                state.Buttons.Add(group[item].Member.Identity, new ButtonState((PushButton)items[item], group[item].Slot, false));
        }
        return needsRestart;
    }

    private static PushButtonData ButtonData(int slot, Member member)
    {
        var command = typeof(PackRibbonCommand);
        return new PushButtonData($"PackTool{slot:D3}", member.Presentation.Label, command.Assembly.Location, $"{command.Namespace}.PackToolCommand{slot:D3}")
        {
            AvailabilityClassName = typeof(SavedToolAvailability).FullName
        };
    }

    private static void Show(RibbonItem item, bool show)
    {
        if (item.Visible != show) item.Visible = show;
        if (item.Enabled != show) item.Enabled = show;
    }

    internal static void Run(UIApplication application, int slot)
    {
        if (Bindings.TryGetValue(slot, out var binding))
        {
            RibbonToolRunner.Run(application, binding.Name, expectedBinding: binding.Revision, expectedTransaction: binding.Transaction,
                remainsVisibleAndBound: () => IsCurrent(binding));
            return;
        }
        RequestRefresh();
        AppDialog.Show(Loc.T("Pack button unavailable"), Loc.T("This pack tool changed or is no longer on the ribbon. Review it in My tools."));
    }

    internal static bool IsCurrent(PackRibbonBinding binding, bool requireVisible = true)
    {
        try
        {
            var current = new PackStore(MyTools.Store).ResolveMember(binding.Member.PackId, binding.Member.OriginalName);
            if (current is null || requireVisible && current.Presentation.Hidden) return false;
            var transaction = current.Presentation.TransactionMode;
            return PackRibbonPlan.CanRun(binding, new PackRibbonMember(current.Pack.Id, current.Binding.OriginalName),
                current.Binding.FinalName, current.Definition.ExecutionApprovalBinding(transaction), transaction);
        }
        catch (Exception) { return false; }
    }
}
