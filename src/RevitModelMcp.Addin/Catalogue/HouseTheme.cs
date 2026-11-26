using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using RevitModelMcp.Activity;
using Color = System.Windows.Media.Color;

namespace RevitModelMcp.Catalogue;

internal static class HouseTheme
{
    private static readonly (string Key, uint Dark, Func<Brush> Contrast)[] Palette =
    [
        ("Surface", 0x24272C, () => SystemColors.WindowBrush), ("Raised", 0x2C3036, () => SystemColors.WindowBrush),
        ("Border", 0x40464E, () => SystemColors.WindowTextBrush), ("ControlBorder", 0x858F9D, () => SystemColors.WindowTextBrush),
        ("Text", 0xF1F3F6, () => SystemColors.WindowTextBrush), ("Muted", 0xB5BFCC, () => SystemColors.WindowTextBrush),
        ("Accent", 0x82B8FA, () => SystemColors.HighlightBrush), ("AccentHover", 0x9AC7FF, () => SystemColors.HighlightBrush),
        ("AccentPressed", 0x6DAAF4, () => SystemColors.HighlightBrush), ("OnAccent", 0x081C38, () => SystemColors.HighlightTextBrush),
        ("Link", 0x9AC7FF, () => SystemColors.HotTrackBrush), ("Focus", 0x9AC7FF, () => SystemColors.HotTrackBrush),
        ("HoverTint", 0x363D46, () => SystemColors.WindowBrush), ("SelectedTint", 0x263C57, () => SystemColors.WindowBrush),
        ("DisabledSurface", 0x363D46, () => SystemColors.ControlBrush), ("Off", 0x626E7D, () => SystemColors.WindowTextBrush),
        ("Knob", 0xFFFFFF, () => SystemColors.WindowBrush), ("Success", 0x93DDB6, () => SystemColors.WindowTextBrush),
        ("SuccessBg", 0x243E35, () => SystemColors.WindowBrush), ("Warning", 0xF6CD7A, () => SystemColors.WindowTextBrush),
        ("WarningBg", 0x493A21, () => SystemColors.WindowBrush), ("Error", 0xFFABA6, () => SystemColors.WindowTextBrush),
        ("ErrorBg", 0x4A292B, () => SystemColors.WindowBrush), ("Icon", 0xE6E6E6, () => SystemColors.WindowTextBrush),
        ("IconAccent", 0x7FB2E5, () => SystemColors.HotTrackBrush)
    ];

    internal static void Attach(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.Icon = Control.AppDialog.LoadAppIcon();
        const string path = "/RevitModelMcp;component/Catalogue/HouseStyle.xaml";
        if (!window.Resources.MergedDictionaries.Any(dictionary => dictionary.Source?.OriginalString.EndsWith("/Catalogue/HouseStyle.xaml", StringComparison.OrdinalIgnoreCase) == true))
            window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(path, UriKind.Relative) });
        var palette = new ResourceDictionary();
        window.Resources.MergedDictionaries.Add(palette);
        var forcedTheme = Environment.GetEnvironmentVariable("REVIT_MCP_UI_THEME")?.Trim().ToLowerInvariant();
        window.SetResourceReference(FrameworkElement.StyleProperty, "HouseWindow");
        void Refresh()
        {
            var dark = forcedTheme switch
            {
                "dark" => true,
                "light" => false,
                _ => IsHostDark()
            };
            var contrast = SystemParameters.HighContrast;
            if (!contrast && !dark) palette.Clear();
            else foreach (var (key, color, contrastBrush) in Palette)
            {
                if (contrast) palette[key] = contrastBrush();
                else
                {
                    var brush = new SolidColorBrush(Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color));
                    brush.Freeze();
                    palette[key] = brush;
                }
            }
            palette["HouseDark"] = dark;
            if (dark)
            {
                palette["HouseBriefcase"] = window.FindResource("HouseBriefcaseDark");
                palette["HouseLogo"] = window.FindResource("HouseLogoDark");
            }
            else
            {
                palette.Remove("HouseBriefcase");
                palette.Remove("HouseLogo");
            }
        }
        void OnSystemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Refresh();
        PaneTheme.Changed += Refresh;
        SystemParameters.StaticPropertyChanged += OnSystemChanged;
        window.Closed += (_, _) =>
        {
            PaneTheme.Changed -= Refresh;
            SystemParameters.StaticPropertyChanged -= OnSystemChanged;
        };
        Refresh();
    }

    internal static bool IsDark(Window window) => window.TryFindResource("HouseDark") is true;

    private static bool IsHostDark()
    {
#if REVIT2024_OR_GREATER
        return PaneTheme.IsDark;
#else
        return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
#endif
    }
}
