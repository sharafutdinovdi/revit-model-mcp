using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using JetBrains.Annotations;
using Nice3point.Revit.Extensions;
using Nice3point.Revit.Toolkit.External;
using RevitModelMcp.Activity;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.Control;

internal static class MyToolsRibbon
{
    private static readonly List<PushButton> Buttons = [];
    private static RibbonPanel? _panel;
    private static PulldownButton? _moreButton;
    private static IReadOnlyList<string> _names = [];
    private static bool _stale;

    /// <summary>While My tools is open, Refresh waits for the window to share the snapshot it reads after each action.</summary>
    internal static bool Held { get; set; }

    internal static void Initialize(UIControlledApplication application, string tabName, PulldownButton menu)
    {
        // The first 8 slots are large buttons on their own panel so a pinned tool is visible at once. Slots 9-24 sit in the More pulldown on the same panel.
        _panel = application.CreatePanel("My tools", tabName);
        _panel.Visible = false;
        Buttons.Add(_panel.AddPushButton<MyToolSlot01>("Saved tool 1"));
        Buttons.Add(_panel.AddPushButton<MyToolSlot02>("Saved tool 2"));
        Buttons.Add(_panel.AddPushButton<MyToolSlot03>("Saved tool 3"));
        Buttons.Add(_panel.AddPushButton<MyToolSlot04>("Saved tool 4"));
        Buttons.Add(_panel.AddPushButton<MyToolSlot05>("Saved tool 5"));
        Buttons.Add(_panel.AddPushButton<MyToolSlot06>("Saved tool 6"));
        Buttons.Add(_panel.AddPushButton<MyToolSlot07>("Saved tool 7"));
        Buttons.Add(_panel.AddPushButton<MyToolSlot08>("Saved tool 8"));
        foreach (var button in Buttons) button.Visible = false;
        _moreButton = _panel.AddPullDownButton(ToolRibbonSlots.MoreButtonText(0));
        _moreButton.Visible = false;
        _moreButton.ToolTip = "Run the saved tools that do not fit on the panel.";
        _moreButton.LongDescription = "The panel shows the first 8 tools. This menu holds the next 16. Change the order in My tools > Manage my tools.";
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot09>("Saved tool 9"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot10>("Saved tool 10"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot11>("Saved tool 11"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot12>("Saved tool 12"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot13>("Saved tool 13"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot14>("Saved tool 14"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot15>("Saved tool 15"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot16>("Saved tool 16"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot17>("Saved tool 17"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot18>("Saved tool 18"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot19>("Saved tool 19"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot20>("Saved tool 20"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot21>("Saved tool 21"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot22>("Saved tool 22"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot23>("Saved tool 23"));
        Buttons.Add(_moreButton.AddPushButton<MyToolSlot24>("Saved tool 24"));
        foreach (var button in Buttons)
            button.SetAvailabilityController<SavedToolAvailability>();
        menu.AddPushButton<MyToolsCommand>("Manage my tools").SetAvailabilityController<ZeroDocumentAvailability>();
        menu.AddPushButton<ToolsetSettingsCommand>("Settings").SetAvailabilityController<ZeroDocumentAvailability>();
        Refresh();
        PaneTheme.Changed += Refresh;
    }

    internal static void Dispose()
    {
        PaneTheme.Changed -= Refresh;
        Buttons.Clear();
        _panel = null;
        _moreButton = null;
        _names = [];
    }

    internal static void Refresh()
    {
        PackRibbon.RequestRefresh();
        if (Buttons.Count == 0) return;
        if (Held)
        {
            _stale = true;
            return;
        }
        try
        {
            // When another process holds the store, the request above updates these buttons on a later Idling.
            if (ToolStoreSnapshot.TryRead(MyTools.Store) is { } snapshot) Apply(snapshot);
        }
        catch (Exception exception) { Hide(exception); }
    }

    internal static void ApplyHeld(ToolStoreSnapshot snapshot)
    {
        if (_stale) Apply(snapshot);
    }

    internal static void Apply(ToolStoreSnapshot snapshot)
    {
        _stale = false;
        if (Buttons.Count == 0) return;
        try
        {
            HashSet<string> managed;
            try { managed = PackRibbon.ManagedNames(snapshot.Packs); }
            catch (Exception exception)
            {
                managed = [];
                PluginLog.Warn("Pack catalogue could not be read for the My tools ribbon: " + exception.Message);
            }
            var names = ToolRibbonSlots.Assign(snapshot.Tools.Select(tool => tool.Name).Where(name => !managed.Contains(name)),
                name => snapshot[name].Presentation);
            for (var index = 0; index < Buttons.Count; index++)
            {
                var button = Buttons[index];
                if (index >= names.Count)
                {
                    button.Visible = false;
                    continue;
                }
                var (tool, presentation) = snapshot[names[index]];
                try
                {
                    button.ItemText = presentation.Label;
                    button.ToolTip = tool.Description;
                    button.LongDescription = $"{tool.Mode}; revision {tool.Revision[..12]}; tested Revit years: {string.Join(", ", tool.TestedRevitYears)}. Saved C# has full Revit API and user rights.";
                    button.Image = ToolIcons.Load(presentation, 16, toolName: tool.Name);
                    button.LargeImage = ToolIcons.Load(presentation, 32, toolName: tool.Name);
                    button.Visible = true;
                }
                catch (Exception exception)
                {
                    // One damaged tool must not hide the others; it still gets a visible, labelled button.
                    button.Visible = true;
                    PluginLog.Warn($"My tools ribbon button for {tool.Name} is partly unavailable: {exception.Message}");
                }
            }
            _names = names;
            var summary = ToolRibbonSlots.Summarize(names);
            if (_moreButton is not null)
            {
                _moreButton.ItemText = ToolRibbonSlots.MoreButtonText(summary.MoreCount);
                _moreButton.Image = BimIconKit.RenderRibbonBitmap("batch-layers", BimAccent.Slate, 16, KitTheme.IsDark);
                _moreButton.LargeImage = BimIconKit.RenderRibbonBitmap("batch-layers", BimAccent.Slate, 32, KitTheme.IsDark);
                _moreButton.Visible = summary.MoreCount > 0;
            }
            if (_panel is not null) _panel.Visible = names.Count > 0;
        }
        catch (Exception exception) { Hide(exception); }
    }

    internal static void Hide(Exception exception)
    {
        _names = [];
        foreach (var button in Buttons) button.Visible = false;
        if (_moreButton is not null) _moreButton.Visible = false;
        if (_panel is not null) _panel.Visible = false;
        PluginLog.Warn("My tools ribbon could not be refreshed. Open My tools to review the store. " + exception.Message);
    }

    internal static void Run(UIApplication application, int slot)
    {
        if ((uint)slot >= _names.Count) return;
        var name = _names[slot];
        try
        {
            if (new PackStore(MyTools.Store).Owner(name) is null)
            {
                RibbonToolRunner.Run(application, name);
                return;
            }
        }
        catch (Exception) { }
        Refresh();
        AppDialog.Show("Saved tool button unavailable", "Review the current tool in My tools.");
    }
}

[UsedImplicitly]
public sealed class SavedToolAvailability : IExternalCommandAvailability
{
    public bool IsCommandAvailable(UIApplication applicationData, CategorySet selectedCategories) => applicationData.ActiveUIDocument is not null;
}

internal static class ToolIcons
{
    private static readonly BoundedCache<(string Key, int Size, bool IsDark), ImageSource> Cache = new(256);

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
        if (decoder.Frames.Count != 1) throw new ArgumentException("Choose a single-frame PNG image.");
        var image = new WriteableBitmap(decoder.Frames[0]);
        image.Freeze();
        return image;
    }

    internal static ToolPresentation Import(string path, ToolPresentation presentation)
    {
        if (new FileInfo(path).Length > 256 * 1024) throw new ArgumentException("Choose a PNG no larger than 256 KB.");
        using var stream = File.OpenRead(path);
        BitmapDecoder decoder;
        try { decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None); }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        {
            throw new ArgumentException("The file cannot be decoded as a PNG.");
        }
        if (decoder is not PngBitmapDecoder || decoder.Frames.Count != 1) throw new ArgumentException("Choose a single-frame PNG image.");
        var frame = decoder.Frames[0];
        if (frame.PixelWidth is < 1 or > 1024 || frame.PixelHeight is < 1 or > 1024)
            throw new ArgumentException("PNG dimensions must be between 1 and 1024 pixels.");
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

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot01 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 0);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot02 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 1);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot03 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 2);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot04 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 3);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot05 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 4);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot06 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 5);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot07 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 6);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot08 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 7);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot09 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 8);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot10 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 9);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot11 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 10);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot12 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 11);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot13 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 12);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot14 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 13);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot15 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 14);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot16 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 15);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot17 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 16);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot18 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 17);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot19 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 18);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot20 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 19);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot21 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 20);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot22 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 21);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot23 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 22);
}

[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class MyToolSlot24 : ExternalCommand
{
    public override void Execute() => MyToolsRibbon.Run(Application, 23);
}
