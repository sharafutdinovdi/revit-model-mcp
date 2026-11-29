using System.Windows;
using System.Windows.Media;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.Catalogue;

internal static class HouseTheme
{
    private static readonly (string Key, Func<Brush> Brush)[] ContrastPalette =
    [
        ("Surface", () => SystemColors.WindowBrush), ("Raised", () => SystemColors.WindowBrush),
        ("Elevated", () => SystemColors.WindowBrush), ("Border", () => SystemColors.WindowTextBrush),
        ("ControlBorder", () => SystemColors.WindowTextBrush), ("Text", () => SystemColors.WindowTextBrush),
        ("TextBody", () => SystemColors.WindowTextBrush), ("TextHeading", () => SystemColors.WindowTextBrush),
        ("Muted", () => SystemColors.WindowTextBrush), ("Accent", () => SystemColors.HighlightBrush),
        ("AccentHover", () => SystemColors.HighlightBrush), ("AccentPressed", () => SystemColors.HighlightBrush),
        ("PrimaryFill", () => SystemColors.HighlightBrush), ("PrimaryHover", () => SystemColors.HighlightBrush),
        ("PrimaryPressed", () => SystemColors.HighlightBrush), ("OnPrimary", () => SystemColors.HighlightTextBrush),
        ("OnAccent", () => SystemColors.HighlightTextBrush), ("Link", () => SystemColors.HotTrackBrush),
        ("Focus", () => SystemColors.HotTrackBrush), ("HoverTint", () => SystemColors.WindowBrush),
        ("SelectedTint", () => SystemColors.WindowBrush), ("DisabledSurface", () => SystemColors.ControlBrush),
        ("Off", () => SystemColors.WindowTextBrush), ("Knob", () => SystemColors.WindowBrush),
        ("Success", () => SystemColors.WindowTextBrush), ("SuccessBg", () => SystemColors.WindowBrush),
        ("Warning", () => SystemColors.WindowTextBrush), ("WarningBg", () => SystemColors.WindowBrush),
        ("Error", () => SystemColors.WindowTextBrush), ("ErrorBg", () => SystemColors.WindowBrush),
        ("Icon", () => SystemColors.WindowTextBrush), ("IconAccent", () => SystemColors.HotTrackBrush)
    ];

    internal static void Attach(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.Icon = Control.AppDialog.LoadAppIcon();
        const string path = "/RevitModelMcp;component/Catalogue/HouseStyle.xaml";
        window.Resources.MergedDictionaries.Insert(0, new ResourceDictionary { Source = new Uri(path, UriKind.Relative) });
        KitTheme.Apply(window);
        var palette = new ResourceDictionary();
        window.Resources.MergedDictionaries.Add(palette);

        void Refresh()
        {
            palette.Clear();
            if (SystemParameters.HighContrast)
                foreach (var (key, brush) in ContrastPalette) palette[key] = brush();
            if (!KitTheme.IsDark) return;
            palette["HouseBriefcase"] = window.FindResource("HouseBriefcaseDark");
            palette["HouseLogo"] = window.FindResource("HouseLogoDark");
        }
        void OnSystemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Refresh();
        KitTheme.ThemeChanged += Refresh;
        SystemParameters.StaticPropertyChanged += OnSystemChanged;
        window.Closed += (_, _) =>
        {
            KitTheme.ThemeChanged -= Refresh;
            SystemParameters.StaticPropertyChanged -= OnSystemChanged;
        };
        Refresh();
    }
}
