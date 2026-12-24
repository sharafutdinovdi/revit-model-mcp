using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;

namespace RevitModelMcp.Ui.Kit;

internal enum BimAccent
{
    Blue,
    Cyan,
    Emerald,
    Amber,
    Slate
}

internal static class BimIconKit
{
    private static readonly Dictionary<string, (string Outline, string Detail)> Glyphs = new(StringComparer.Ordinal)
    {
        ["door-sync"] = ("M3 20 H12 M5 20 V4 H14 V10 M8 19 V7 L12 8 V18", "M15 12 A4 4 0 1 1 14 18 M14 12 V15 H17"),
        ["excel-export"] = ("M13 21 H5 V3 H14 L19 8 V11 M14 3 V8 H19 M8 11 H13 V17 H8 Z M8 14 H13", "M15 16 H22 M19 13 L22 16 L19 19"),
        ["excel-import"] = ("M13 21 H5 V3 H14 L19 8 V11 M14 3 V8 H19 M8 11 H13 V17 H8 Z M8 14 H13", "M22 16 H15 M18 13 L15 16 L18 19"),
        ["room-check"] = ("M10 20 H4 V4 H20 V9 M20 16 V20 H14 M10 20 V16 A4 4 0 0 1 14 20", "M12 12 L15 15 L21 10"),
        ["link-coord"] = ("M9 8 L12 5 A4 4 0 0 1 18 11 L16 13 M8 12 L5 15 A4 4 0 0 0 11 20 L14 17", "M9 15 L14 10 M18 18 H22 M20 16 V20"),
        ["sheet-pack"] = ("M7 3 H16 L20 7 V18 H7 Z M16 3 V7 H20 M4 7 V21 H17", "M10 10 H17 M10 14 H13 M15 13 H17 V15 H15 Z"),
        ["family-audit"] = ("M3 7 L10 3 L17 7 V13 L10 17 L3 13 Z M3 7 L10 11 L17 7 M10 11 V17", "M20 16 A2.5 2.5 0 1 0 15 16 A2.5 2.5 0 1 0 20 16 Z M19.3 17.8 L22 21"),
        ["clash-check"] = ("M3 3 H15 V15 H3 Z M9 9 H21 V21 H9 Z", "M10.5 10.5 L13.5 13.5 M13.5 10.5 L10.5 13.5"),
        ["param-tag"] = ("M4 5 H12 L21 14 L14 21 L4 11 Z M7 9 A1 1 0 1 0 9 9 A1 1 0 0 0 7 9 Z", "M11 13 L15 17 M13 11 L17 15"),
        ["cleanup-broom"] = ("M5 3 H15 L19 7 V21 H5 Z M15 3 V7 H19", "M8.5 14 L11 16.5 L15.5 11.5"),
        ["batch-layers"] = ("M3 12 L12 17 L21 12 M3 16 L12 21 L21 16", "M3 8 L12 3 L21 8 L12 13 Z"),
        ["mep-duct"] = ("M3 6 H13 Q19 6 19 12 V17 H13 V12 H3 Z M3 5 V13 M12 17 H20 V20 H12 Z", "M7 6 V12 M13 17 H19"),
        ["qa-shield"] = ("M12 3 L20 7 V12 Q20 18 12 21 Q4 18 4 12 V7 Z", "M8 12 L11 15 L16 9"),
        ["warning-audit"] = ("M12 3 L22 20 H2 Z", "M12 9 V13 M12 16 V16.1"),
        ["view-filter"] = ("M3 5 H21 L14 13 V18 L10 21 V13 Z", "M7 8 H17"),
        ["eye-visibility"] = ("M2 12 Q12 4 22 12 Q12 20 2 12 Z", "M15 12 A3 3 0 1 0 9 12 A3 3 0 1 0 15 12 Z"),
        ["schedule-table"] = ("M3 5 H21 V20 H3 Z M3 10 H21 M3 15 H21 M9 5 V20 M15 5 V20", "M5 7.5 H7 M11 12.5 H13 M17 17.5 H19"),
        ["grid-datum"] = ("M7 8 V21 M17 3 V21 M3 12 H21 M3 18 H21", "M7 3 A2.5 2.5 0 1 0 7 8 A2.5 2.5 0 1 0 7 3 Z M17 12 H21"),
        ["code-script"] = ("M3 4 H21 V20 H3 Z M3 8 H21", "M9 11 L6 14 L9 17 M15 11 L18 14 L15 17 M13 11 L11 17"),
        ["measure-dim"] = ("M4 6 V19 M20 6 V19 M4 14 H20 M7 11 L4 14 L7 17 M17 11 L20 14 L17 17", "M10 7 H14 M12 5 V9"),
        ["wall-elem"] = ("M3 8 L11 4 L21 8 V17 L13 21 L3 17 Z M3 8 L13 12 L21 8 M13 12 V21", "M6 13 L10 15 M16 15 L19 13.5"),
        ["window-elem"] = ("M4 3 H20 V21 H4 Z M7 6 H17 V18 H7 Z M12 6 V18 M7 12 H17", "M8.5 10 L10.5 8 M13.5 16 L15.5 14"),
        ["report-doc"] = ("M5 3 H14 L19 8 V21 H5 Z M14 3 V8 H19 M8 17 H16", "M9 14 V12 M12 14 V10 M15 14 V11"),
        ["folder-out"] = ("M3 6 H9 L11 9 H20 V11 M3 6 V19 H19 V17", "M12 14 H22 M19 11 L22 14 L19 17"),
        ["client-claude"] = ("M12 3 V21 M3 12 H21 M5.6 5.6 L18.4 18.4 M18.4 5.6 L5.6 18.4", "M12 9 L12 15 M9 12 L15 12"),
        ["client-claude-code"] = ("M3 4 H21 V20 H3 Z M3 8 H21", "M7 12 L10 14.5 L7 17 M12 17 H17"),
        ["client-cursor"] = ("M12 3 L20 7.5 V16.5 L12 21 L4 16.5 V7.5 Z M4 7.5 L12 12 L20 7.5 M12 12 V21", "M12 12 L16 15"),
        ["client-vscode"] = ("M16 3 L21 5.5 V18.5 L16 21 L7 13 L3 16 V8 L7 11 Z", "M16 3 V21 M7 11 L16 17"),
        ["client-codex"] = ("M12 3 L19 7 V15 L12 19 L5 15 V7 Z", "M10 10 L8 12 L10 14 M14 10 L16 12 L14 14"),
        ["client-opencode"] = ("M4 3 H20 V21 H4 Z", "M9 9 L9 15 H15 V9 Z"),
        ["compass-coord"] = ("M12 4 A8 8 0 1 0 12 20 A8 8 0 1 0 12 4 Z M12 2 V6 M12 18 V22 M2 12 H6 M18 12 H22", "M16 8 L14 14 L8 16 L10 10 Z")
    };

    private static readonly ConcurrentDictionary<(string Name, BimAccent Accent, bool Dark), DrawingImage> Icons = new();
    private static readonly ConcurrentDictionary<(string Name, BimAccent Accent, int Size, bool Dark), BitmapSource> RibbonBitmaps = new();
    private static readonly ConcurrentDictionary<int, BitmapSource> LogoBitmaps = new();
    private static readonly DrawingImage Logo = MakeLogo();

    internal static Image CreateWpfIcon(string name, BimAccent accent, double size)
    {
        var image = new Image { Width = size, Height = size };
        Update();
        image.Loaded += (_, _) =>
        {
            Update();
            KitTheme.ThemeChanged += Update;
        };
        image.Unloaded += (_, _) => KitTheme.ThemeChanged -= Update;
        return image;

        void Update() => image.Source = GetIcon(name, accent, KitTheme.IsDark);
    }

    internal static ImageSource CreateLogo() => Logo;

    internal static BitmapSource RenderRibbonBitmap(string name, BimAccent accent, int size, bool isDark) =>
        RibbonBitmaps.GetOrAdd((name, accent, size, isDark), static key => RenderBitmap(GetIcon(key.Name, key.Accent, key.Dark), key.Size));

    internal static BitmapSource RenderLogoBitmap(int size) => LogoBitmaps.GetOrAdd(size, static pixels => RenderBitmap(Logo, pixels));

    private static DrawingImage GetIcon(string name, BimAccent accent, bool isDark) =>
        Icons.GetOrAdd((name, accent, isDark), key =>
        {
            var glyph = Glyphs[key.Name];
            var group = new DrawingGroup();
            using (var drawing = group.Open())
            {
                drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 24, 24));
                drawing.DrawGeometry(null, Stroke(key.Dark ? "#D3DCE8" : "#23344D"), Geometry.Parse(glyph.Outline));
                drawing.DrawGeometry(null, Stroke(AccentColor(key.Accent, key.Dark)), Geometry.Parse(glyph.Detail));
            }

            return FreezeImage(group);
        });

    private static string AccentColor(BimAccent accent, bool isDark) => accent switch
    {
        BimAccent.Blue => isDark ? "#5BA8FF" : "#277CE4",
        BimAccent.Cyan => isDark ? "#4FD6E2" : "#0B6572",
        BimAccent.Emerald => isDark ? "#4ADE80" : "#15803D",
        BimAccent.Amber => isDark ? "#FBBF24" : "#B45309",
        BimAccent.Slate => isDark ? "#95A4BA" : "#4A5C76",
        _ => throw new ArgumentOutOfRangeException(nameof(accent))
    };

    private static DrawingImage MakeLogo()
    {
        var group = new DrawingGroup();
        var top = Geometry.Parse("M5 9 L16 3 L27 9 L16 15 Z");
        var edge = Geometry.Parse("M5 9 L16 15 L27 9 V12 L16 18 L5 12 Z");
        using (var drawing = group.Open())
        {
            drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 32, 32));
            foreach (var offset in new[] { 12, 6, 0 })
            {
                drawing.PushTransform(new TranslateTransform(0, offset));
                drawing.DrawGeometry(Brush("#081C38"), null, edge);
                drawing.DrawGeometry(Brush(offset == 0 ? "#3CC7D4" : "#368EF5"), null, top);
                drawing.Pop();
            }
        }

        return FreezeImage(group);
    }

    private static DrawingImage FreezeImage(DrawingGroup group)
    {
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static Pen Stroke(string color) => new(Brush(color), 1.55)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round
    };

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));

    private static BitmapSource RenderBitmap(DrawingImage image, int size)
    {
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));

        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            drawing.DrawImage(image, new Rect(0, 0, size, size));

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
