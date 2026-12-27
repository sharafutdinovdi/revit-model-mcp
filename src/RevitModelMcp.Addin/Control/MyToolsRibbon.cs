using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using JetBrains.Annotations;
using Nice3point.Revit.Extensions;
using RevitModelMcp.Activity;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.Control;

/// <summary>
/// Shows the user's own saved tools. Revit can add ribbon items but cannot remove, move or convert them,
/// so buttons are created when a place first needs them and are then bound to other tools or hidden.
/// </summary>
internal static class MyToolsRibbon
{
    private sealed record Appearance(string Label, string Description, string Details);
    private sealed record IconSource(string ToolName, string SmallPng, string LargePng, ToolPresentation Presentation, bool Dark)
    {
        internal bool ShowsSameTool(IconSource other) => ToolName == other.ToolName && SmallPng == other.SmallPng && LargePng == other.LargePng;
        public bool Equals(IconSource? other) => other is not null && ShowsSameTool(other) && Dark == other.Dark;
        public override int GetHashCode() => ToolName.GetHashCode();
    }

    private sealed class SlotState(PushButton button)
    {
        internal PushButton Button { get; } = button;
        internal string? Tool { get; set; }
        internal Appearance? Appearance { get; set; }
        internal IconSource? Icon { get; set; }
        internal IconSource? WantedIcon { get; set; }
        internal bool Queued { get; set; }
    }

    /// <summary>One group of buttons. A menu has a drop-down button, small buttons have a panel of their own.</summary>
    private sealed record BlockState(RibbonBlock Block, PulldownButton? Menu, RibbonPanel? Panel);

    private const int IconsPerIdling = 8;
    private const int ButtonsPerStack = 3;
    /// <summary>English, because the activity log stores it. Show it with <see cref="Loc.Message"/>.</summary>
    internal static string RestartMessage => Loc.Source("Restart Revit to apply the new layout.");
    private static readonly SlotState?[] Slots = new SlotState?[RibbonPlan.Capacity];
    private static readonly List<BlockState> Blocks = [];
    private static readonly List<PulldownButton> Menus = [];
    private static readonly Queue<SlotState> Icons = new();
    private static RibbonPanel? _favorites;
    private static RibbonPanel? _groups;
    private static bool? _menuIconDark;
    private static bool _ready;
    private static bool _stale;
    private static string? _layoutNotice;

    /// <summary>Panels on the Model MCP tab that belong to the user's own tools. Revit allows 100 panels on a tab.</summary>
    internal static int PanelCount => (_favorites is null ? 0 : 2) + Blocks.Count(state => state.Panel is not null);

    /// <summary>While My tools is open, Refresh waits for the window to share the snapshot it reads after each action.</summary>
    internal static bool Held { get; set; }

    /// <summary>True while a group shows its tools in the old shape because Revit has no free buttons for the new one.</summary>
    internal static bool NeedsRestart { get; private set; }

    internal static void Initialize(UIControlledApplication application, string tabName, PulldownButton menu)
    {
        menu.AddPushButton<MyToolsCommand>(Loc.T("Manage my tools")).SetAvailabilityController<ZeroDocumentAvailability>();
        menu.AddPushButton<ToolsetSettingsCommand>(Loc.T("What AI can use")).SetAvailabilityController<ZeroDocumentAvailability>();
        _ready = true;
        Refresh(name => application.CreateRibbonPanel(tabName, name));
        PaneTheme.Changed += Refresh;
    }

    internal static void Dispose()
    {
        PaneTheme.Changed -= Refresh;
        _ready = false;
        Array.Clear(Slots, 0, Slots.Length);
        Blocks.Clear();
        Menus.Clear();
        Icons.Clear();
        _favorites = null;
        _groups = null;
        _menuIconDark = null;
        _layoutNotice = null;
        NeedsRestart = false;
    }

    internal static void Refresh() => Refresh(null);

    private static void Refresh(Func<string, RibbonPanel>? createPanel)
    {
        PackRibbon.RequestRefresh();
        if (!_ready) return;
        if (Held)
        {
            _stale = true;
            return;
        }
        try
        {
            // When another process holds the store, the request above updates these buttons on a later Idling.
            if (ToolStoreSnapshot.TryRead(MyTools.Store) is { } snapshot) Apply(snapshot, createPanel);
        }
        catch (Exception exception) { Hide(exception); }
    }

    internal static void ApplyHeld(ToolStoreSnapshot snapshot, Func<string, RibbonPanel> createPanel)
    {
        if (_stale) Apply(snapshot, createPanel);
    }

    /// <summary>Resolves the saved layout and the switched-on tools that do not belong to a pack.</summary>
    internal static RibbonPlan Plan(ToolStoreSnapshot snapshot)
    {
        HashSet<string> managed;
        try { managed = PackRibbon.ManagedNames(snapshot.Packs); }
        catch (Exception exception)
        {
            managed = [];
            PluginLog.Warn("Pack catalogue could not be read for the My tools ribbon: " + exception.Message);
        }
        return RibbonPlan.Create(snapshot.Layout.Layout, RibbonPlan.Visible(
            snapshot.Tools.Select(tool => tool.Name).Where(name => !managed.Contains(name)), name => snapshot[name].Presentation));
    }

    /// <param name="snapshot">The store content to show.</param>
    /// <param name="createPanel">Adds a panel to the Model MCP tab. Without it, a change that needs a panel waits for the next Idling.</param>
    internal static void Apply(ToolStoreSnapshot snapshot, Func<string, RibbonPanel>? createPanel)
    {
        if (!_ready) return;
        try
        {
            var plan = Plan(snapshot);
            var (blocks, needsRestart) = RibbonBlockPlan.Assign(Blocks.Select(state => state.Block).ToArray(), plan.Groups);
            if (createPanel is null && (_favorites is null && plan.Count > 0 ||
                blocks.Any(block => block is { Kind: RibbonPlaceKind.SmallButtons } && Blocks.All(state => state.Block != block)))) return;
            _stale = false;
            var used = new HashSet<int>();
            if (plan.Count > 0 && _favorites is null)
            {
                // The panel name stays "My tools": Revit stores shortcuts by it.
                _favorites = createPanel!("My tools");
                _favorites.Title = plan.Favorites.DisplayLabel;
                _groups = createPanel("My tools groups");
                _groups.Title = Loc.T("All tools");
            }
            for (var index = 0; index < plan.Favorites.Tools.Count; index++)
            {
                Slots[index] ??= new SlotState((PushButton)_favorites!.AddItem(ButtonData(index)));
                Bind(index, snapshot[plan.Favorites.Tools[index]], used);
            }
            var shown = new HashSet<RibbonBlock>();
            var hasMenu = false;
            for (var index = 0; index < plan.Groups.Count; index++)
            {
                var group = plan.Groups[index];
                if (blocks[index] is not { } block) continue;
                var state = Blocks.Find(candidate => candidate.Block == block) ?? AddBlock(block, createPanel);
                shown.Add(state.Block);
                hasMenu |= state.Menu is not null;
                AddButtons(state, group.Tools.Count);
                for (var position = 0; position < group.Tools.Count; position++)
                    Bind(FirstSlot(state.Block) + position, snapshot[group.Tools[position]], used);
                if (state.Menu is { } menu)
                {
                    var text = group.DisplayLabel;
                    if (menu.ItemText != text) menu.ItemText = text;
                }
                else
                {
                    var title = group.DisplayLabel.Replace('<', '‹').Replace('>', '›');
                    if (state.Panel!.Title != title) state.Panel.Title = title;
                }
            }
            for (var index = 0; index < Slots.Length; index++)
                if (Slots[index] is { } slot && !used.Contains(index)) Unbind(slot);
            foreach (var state in Blocks)
            {
                if (state.Menu is { } menu) Show(menu, shown.Contains(state.Block));
                else Show(state.Panel!, shown.Contains(state.Block));
            }
            for (var index = Blocks.Count(state => state.Menu is not null); index < Menus.Count; index++) Show(Menus[index], false);
            if (hasMenu) SetMenuIcons();
            if (_favorites is not null) Show(_favorites, plan.Favorites.Tools.Count > 0);
            if (_groups is not null) Show(_groups, hasMenu);

            if (needsRestart && !NeedsRestart) ActivityRecorder.RecordSystemNotice(RestartMessage);
            NeedsRestart = needsRestart;
            if (snapshot.Layout.Notice is { } notice && notice != _layoutNotice) ActivityRecorder.RecordSystemNotice(notice, failed: true);
            _layoutNotice = snapshot.Layout.Notice;
        }
        catch (Exception exception) { Hide(exception); }
    }

    private static int FirstSlot(RibbonBlock block) => RibbonPlan.FavoritesCapacity + block.Index * RibbonPlan.GroupCapacity;

    private static BlockState AddBlock(RibbonBlock block, Func<string, RibbonPanel>? createPanel)
    {
        BlockState state;
        if (block.Kind == RibbonPlaceKind.Menu)
        {
            var index = Blocks.Count(candidate => candidate.Menu is not null);
            // Revit adds small drop-downs only as a full stack, so the next two groups are created hidden.
            if (index == Menus.Count)
                foreach (var item in _groups!.AddStackedItems(MenuData(index), MenuData(index + 1), MenuData(index + 2)))
                {
                    Menus.Add((PulldownButton)item);
                    Show(item, false);
                    _menuIconDark = null;
                }
            state = new BlockState(block, Menus[index], null);
        }
        else state = new BlockState(block, null, createPanel!($"My tools group {block.Index + 1}"));
        Blocks.Add(state);
        return state;

        static PulldownButtonData MenuData(int index) => new($"MyToolsMenu{index + 1:D2}", Loc.F("Group {0}", index + 1)) { ToolTip = Loc.T("Run a saved tool from this group.") };
    }

    private static void AddButtons(BlockState state, int count)
    {
        var first = FirstSlot(state.Block);
        if (state.Menu is { } menu)
        {
            for (var index = first; index < first + count; index++)
                Slots[index] ??= new SlotState(menu.AddPushButton(ButtonData(index)));
            return;
        }
        for (var index = first; index < first + count; index += ButtonsPerStack)
        {
            if (Slots[index] is not null) continue;
            var items = state.Panel!.AddStackedItems(ButtonData(index), ButtonData(index + 1), ButtonData(index + 2));
            for (var item = 0; item < ButtonsPerStack; item++) Slots[index + item] = new SlotState((PushButton)items[item]);
        }
    }

    private static PushButtonData ButtonData(int slot)
    {
        var command = typeof(MyToolSlotCommand);
        var className = $"{command.Namespace}.MyToolSlot{slot + 1:D2}";
        return new PushButtonData(className, Loc.F("Saved tool {0}", slot + 1), command.Assembly.Location, className)
        {
            AvailabilityClassName = typeof(SavedToolAvailability).FullName
        };
    }

    private static void Bind(int index, SavedTool saved, HashSet<int> used)
    {
        var slot = Slots[index]!;
        var (tool, presentation) = saved;
        try
        {
            var appearance = new Appearance(presentation.Label, tool.Description,
                Details(tool.Mode, tool.Revision[..12], string.Join(", ", tool.TestedRevitYears)));
            if (slot.Appearance != appearance)
            {
                slot.Button.ItemText = appearance.Label;
                slot.Button.ToolTip = appearance.Description;
                slot.Button.LongDescription = appearance.Details;
                slot.Appearance = appearance;
            }
            slot.Tool = tool.Name;
            used.Add(index);
        }
        catch (Exception exception)
        {
            // One damaged tool must not hide the others. The button is not bound, so it cannot run a tool it does not name.
            slot.Appearance = null;
            PluginLog.Warn($"My tools ribbon button for {tool.Name} is unavailable: {exception.Message}");
            return;
        }
        var icon = new IconSource(tool.Name, presentation.SmallPng, presentation.LargePng, presentation, KitTheme.IsDark);
        slot.WantedIcon = icon;
        if (slot.Icon != icon)
        {
            // An icon of another tool is replaced at once. A new menu button or a theme change can wait until Revit is idle.
            if (index < RibbonPlan.FavoritesCapacity || slot.Icon is { } current && !current.ShowsSameTool(icon)) SetIcon(slot);
            else if (!slot.Queued)
            {
                slot.Queued = true;
                Icons.Enqueue(slot);
            }
        }
        Show(slot.Button, true);
    }

    private static string Details(string mode, string revision, string years) => mode switch
    {
        "read" => Loc.F("read; revision {0}; tested Revit years: {1}. Saved C# has full Revit API and user rights.", revision, years),
        "action" => Loc.F("action; revision {0}; tested Revit years: {1}. Saved C# has full Revit API and user rights.", revision, years),
        _ => Loc.F("{0}; revision {1}; tested Revit years: {2}. Saved C# has full Revit API and user rights.", mode, revision, years)
    };

    private static void Unbind(SlotState slot)
    {
        slot.Tool = null;
        Show(slot.Button, false);
    }

    /// <summary>Sets the next few waiting icons.</summary>
    /// <returns>True while more icons wait, so Revit should raise Idling again without delay.</returns>
    internal static bool LoadWaitingIcons()
    {
        for (var count = 0; count < IconsPerIdling && Icons.Count > 0; count++)
        {
            var slot = Icons.Dequeue();
            slot.Queued = false;
            if (slot.Tool is not null) SetIcon(slot);
        }
        return Icons.Count > 0;
    }

    private static void SetIcon(SlotState slot)
    {
        if (slot.WantedIcon is not { } icon || slot.Icon == icon) return;
        slot.Icon = null;
        try
        {
            slot.Button.Image = ToolIcons.Load(icon.Presentation, 16, icon.Dark, icon.ToolName);
            slot.Button.LargeImage = ToolIcons.Load(icon.Presentation, 32, icon.Dark, icon.ToolName);
            slot.Icon = icon;
        }
        catch (Exception exception) { PluginLog.Warn($"The ribbon icon for {icon.ToolName} could not be shown: {exception.Message}"); }
    }

    private static void SetMenuIcons()
    {
        if (_menuIconDark == KitTheme.IsDark) return;
        var dark = KitTheme.IsDark;
        var small = BimIconKit.RenderRibbonBitmap("batch-layers", BimAccent.Slate, 16, dark);
        var large = BimIconKit.RenderRibbonBitmap("batch-layers", BimAccent.Slate, 32, dark);
        foreach (var menu in Menus)
        {
            menu.Image = small;
            menu.LargeImage = large;
        }
        _menuIconDark = dark;
    }

    private static void Show(RibbonItem item, bool show)
    {
        if (item.Visible != show) item.Visible = show;
    }

    private static void Show(RibbonPanel panel, bool show)
    {
        if (panel.Visible != show) panel.Visible = show;
    }

    internal static void Hide(Exception exception)
    {
        foreach (var slot in Slots)
            if (slot is not null) Unbind(slot);
        foreach (var menu in Menus) Show(menu, false);
        foreach (var state in Blocks)
            if (state.Panel is { } panel) Show(panel, false);
        if (_favorites is not null) Show(_favorites, false);
        if (_groups is not null) Show(_groups, false);
        PluginLog.Warn("My tools ribbon could not be refreshed. Open My tools to review the store. " + exception.Message);
    }

    internal static void Run(UIApplication application, int slot)
    {
        if (Slots[slot]?.Tool is { } name)
        {
            try
            {
                if (new PackStore(MyTools.Store).Owner(name) is null)
                {
                    RibbonToolRunner.Run(application, name);
                    return;
                }
            }
            catch (Exception) { }
        }
        Refresh();
        AppDialog.Show(Loc.T("Saved tool button unavailable"), Loc.T("Review the current tool in My tools."));
    }
}

[UsedImplicitly]
public sealed class SavedToolAvailability : IExternalCommandAvailability
{
    public bool IsCommandAvailable(UIApplication applicationData, CategorySet selectedCategories) => applicationData.ActiveUIDocument is not null;
}

internal static class ToolIcons
{
    // Every ribbon button of the user's tools and of the packs in both sizes, plus the default glyphs.
    private static readonly BoundedCache<(string Key, int Size, bool IsDark), ImageSource> Cache =
        new((RibbonPlan.Capacity + PackRibbonPlan.CommandCapacity) * 2 + 128);

    internal static ImageSource Load(ToolPresentation presentation, int size, bool? isDark = null, string? toolName = null)
    {
        var png = size == 16 ? presentation.SmallPng : presentation.LargePng;
        if (!string.IsNullOrEmpty(png))
        {
            var pngKey = (png, size, false);
            if (Cache.TryGet(pngKey, out var cachedPng)) return cachedPng;
            try
            {
                var decoded = Decode(png, size);
                Cache.Set(pngKey, decoded);
                return decoded;
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException or FormatException)
            {
                // Presentation files are not approved code. A damaged icon uses the default fallback.
            }
        }
        var (glyph, accent) = DefaultGlyph(toolName);
        var dark = isDark ?? KitTheme.IsDark;
        var glyphKey = ($"glyph:{glyph}:{accent}", size, dark);
        if (Cache.TryGet(glyphKey, out var cachedGlyph)) return cachedGlyph;
        var rendered = BimIconKit.RenderRibbonBitmap(glyph, accent, size, dark);
        if (rendered.CanFreeze) rendered.Freeze();
        Cache.Set(glyphKey, rendered);
        return rendered;
    }

    private static (string Glyph, BimAccent Accent) DefaultGlyph(string? name)
    {
        if (name is null) return ("code-script", BimAccent.Slate);
        if (Has("export")) return (Has("door") || Has("schedule") || Has("excel") ? "excel-export" : "folder-out", BimAccent.Cyan);
        if (Has("import")) return ("excel-import", BimAccent.Cyan);
        if (Has("door")) return ("door-sync", BimAccent.Blue);
        if (Has("room")) return ("room-check", BimAccent.Emerald);
        if (Has("window")) return ("window-elem", BimAccent.Blue);
        if (Has("wall")) return ("wall-elem", BimAccent.Blue);
        if (Has("duct") || Has("pipe") || Has("electric") || Has("mep") || Has("conduit") || Has("tray")) return ("mep-duct", BimAccent.Cyan);
        if (Has("clash") || Has("interfere") || Has("collision")) return ("clash-check", BimAccent.Amber);
        if (Has("link") || Has("coordinat")) return ("link-coord", BimAccent.Cyan);
        if (Has("warning")) return ("warning-audit", BimAccent.Amber);
        if (Has("family")) return ("family-audit", BimAccent.Emerald);
        if (Has("sheet")) return ("sheet-pack", BimAccent.Blue);
        if (Has("schedule")) return ("schedule-table", BimAccent.Blue);
        if (Has("visib") || Has("hidden") || Has("hide") || Has("eye") || Has("reveal")) return ("eye-visibility", BimAccent.Blue);
        if (Has("view") || Has("filter")) return ("view-filter", BimAccent.Blue);
        if (Has("clean") || Has("purge") || Has("unused")) return ("cleanup-broom", BimAccent.Emerald);
        if (Has("audit") || Has("check") || Has("health") || Has("hygiene")) return ("qa-shield", BimAccent.Emerald);
        if (Has("report")) return ("report-doc", BimAccent.Cyan);
        return ("code-script", BimAccent.Slate);

        bool Has(string keyword) => name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal static ImageSource Decode(string png, int size)
    {
        using var stream = new MemoryStream(ToolShare.StoredPng(png, size));
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder.Frames.Count != 1) throw new ArgumentException(Loc.Source("Choose a single-frame PNG image."));
        var image = new WriteableBitmap(decoder.Frames[0]);
        image.Freeze();
        return image;
    }

    internal static ToolPresentation Import(string path, ToolPresentation presentation)
    {
        if (new FileInfo(path).Length > 256 * 1024) throw new ArgumentException(Loc.Source("Choose a PNG no larger than 256 KB."));
        using var stream = File.OpenRead(path);
        BitmapDecoder decoder;
        try { decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None); }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        {
            throw new ArgumentException(Loc.Source("The file cannot be decoded as a PNG."));
        }
        if (decoder is not PngBitmapDecoder || decoder.Frames.Count != 1) throw new ArgumentException(Loc.Source("Choose a single-frame PNG image."));
        var frame = decoder.Frames[0];
        if (frame.PixelWidth is < 1 or > 1024 || frame.PixelHeight is < 1 or > 1024)
            throw new ArgumentException(Loc.Source("PNG dimensions must be between 1 and 1024 pixels."));
        string Resize(int size)
        {
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                var scale = Math.Min((double)size / frame.PixelWidth, (double)size / frame.PixelHeight);
                var width = frame.PixelWidth * scale;
                var height = frame.PixelHeight * scale;
                drawing.DrawImage(frame, new System.Windows.Rect((size - width) / 2, (size - height) / 2, width, height));
            }
            var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = new MemoryStream();
            encoder.Save(output);
            return Convert.ToBase64String(output.ToArray());
        }
        return presentation with
        {
            SmallPng = Resize(16),
            LargePng = Resize(32)
        };
    }
}
