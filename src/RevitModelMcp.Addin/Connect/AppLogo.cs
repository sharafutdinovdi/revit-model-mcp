using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.Connect;

/// <summary>The official logos of the supported apps, unmodified, in the version their owner offers for the current theme.</summary>
internal static class AppLogo
{
    /// <summary>The logo of an app in a 32 pixel column.</summary>
    internal static Image Create(string appId) => appId switch
    {
        "claude" => Create("Claude", false, 32),
        // The Blossom file has wide clear space of its own. It is kept and may only reach into the empty card padding.
        "codex" => Create("Codex", true, 48, -8),
        "vscode" => Create("VsCode", false, 32),
        "cursor" => Create("Cursor", true, 32),
        "opencode" => Create("OpenCode", true, 32),
        _ => throw new ArgumentOutOfRangeException(nameof(appId))
    };

    /// <summary>The Claude Code logo with its name.</summary>
    internal static Image CreateClaudeCode() => Create("ClaudeCode", true, 110);

    private static Image Create(string name, bool hasDark, double width, double margin = 0)
    {
        var image = new Image { Width = width, MaxHeight = width, Margin = new Thickness(margin), Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        Update();
        if (!hasDark) return image;
        image.Loaded += (_, _) =>
        {
            Update();
            KitTheme.ThemeChanged += Update;
            SystemParameters.StaticPropertyChanged += OnSystemChanged;
        };
        image.Unloaded += (_, _) =>
        {
            KitTheme.ThemeChanged -= Update;
            SystemParameters.StaticPropertyChanged -= OnSystemChanged;
        };
        return image;

        void OnSystemChanged(object? sender, PropertyChangedEventArgs eventArgs) => Update();

        void Update()
        {
            var suffix = hasDark && IsDarkSurface() ? "-dark" : string.Empty;
            image.Source = new BitmapImage(new Uri($"pack://application:,,,/RevitModelMcp;component/Resources/Icons/App{name}{suffix}.png"));
        }
    }

    // High contrast replaces the window colours, so the Revit theme does not tell the background there.
    private static bool IsDarkSurface()
    {
        if (!SystemParameters.HighContrast) return KitTheme.IsDark;
        var color = SystemColors.WindowColor;
        return color.R * 0.299 + color.G * 0.587 + color.B * 0.114 < 128;
    }
}
