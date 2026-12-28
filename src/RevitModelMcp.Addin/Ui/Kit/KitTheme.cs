using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using RevitModelMcp.Activity;
using RevitModelMcp.Localization;

namespace RevitModelMcp.Ui.Kit;

internal static class KitTheme
{
    private static readonly ConditionalWeakTable<Window, object> Windows = new();
    private static readonly Uri FontsBaseUri = new("pack://application:,,,/RevitModelMcp;component/Resources/Fonts/");
    private static readonly FontFamily KitDisplayFont = new(FontsBaseUri, "./#Archivo, ./#Inter, Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily KitFont = new(FontsBaseUri, "./#Inter, Segoe UI Variable Text, Segoe UI");

    private static readonly string? ForcedTheme = Environment.GetEnvironmentVariable("REVIT_MCP_UI_THEME")?.Trim().ToLowerInvariant();

    internal static bool IsDark => ForcedTheme switch
    {
        "dark" => true,
        "light" => false,
        _ => IsHostDark()
    };

    internal static event Action? ThemeChanged
    {
        add => PaneTheme.Changed += value;
        remove => PaneTheme.Changed -= value;
    }

    internal static void Apply(Window window)
    {
        if (Windows.TryGetValue(window, out _)) return;

        var dictionaries = window.Resources.MergedDictionaries;
        var palette = LoadPalette();
        dictionaries.Add(palette);
        dictionaries.Add(LoadDictionary("KitIcons.xaml"));
        dictionaries.Add(LoadDictionary("KitStyles.xaml"));
        dictionaries.Add(new ResourceDictionary { ["KitFont"] = KitFont, ["KitDisplayFont"] = KitDisplayFont });
        Windows.Add(window, new object());

        window.SetResourceReference(Window.BackgroundProperty, "Surface");
        window.SetResourceReference(Window.ForegroundProperty, "TextBody");
        window.SetResourceReference(Window.FontFamilyProperty, "KitFont");
        window.FontSize = 13;
        GlyphLanguage.Apply(window);
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(window, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(window, IsDark ? TextRenderingMode.Grayscale : TextRenderingMode.Auto);
        TextOptions.SetTextHintingMode(window, TextHintingMode.Auto);
        RenderOptions.SetClearTypeHint(window, ClearTypeHint.Enabled);

        window.SourceInitialized += OnSourceInitialized;
        ThemeChanged += UpdateTheme;
        window.Closed += OnClosed;

        void OnSourceInitialized(object? sender, EventArgs args) => ApplyChrome(window);

        void UpdateTheme()
        {
            var replacement = LoadPalette();
            dictionaries[dictionaries.IndexOf(palette)] = replacement;
            palette = replacement;
            TextOptions.SetTextRenderingMode(window, IsDark ? TextRenderingMode.Grayscale : TextRenderingMode.Auto);
            ApplyChrome(window);
        }

        void OnClosed(object? sender, EventArgs args)
        {
            ThemeChanged -= UpdateTheme;
            window.SourceInitialized -= OnSourceInitialized;
            window.Closed -= OnClosed;
        }
    }

    internal static TextBlock Heading(string text, double size = 20)
    {
        var heading = new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.ExtraBold, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(TextBlock.FontFamilyProperty, "KitDisplayFont");
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextHeading");
        return heading;
    }

    private static ResourceDictionary LoadPalette() => LoadDictionary(IsDark ? "KitTokensDark.xaml" : "KitTokensLight.xaml");

    private static bool IsHostDark()
    {
#if REVIT2024_OR_GREATER
        return PaneTheme.IsDark;
#else
        return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
#endif
    }

    private static ResourceDictionary LoadDictionary(string name) => new()
    {
        Source = new Uri("/RevitModelMcp;component/Ui/Kit/" + name, UriKind.Relative)
    };

    private static void ApplyChrome(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            var dark = IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));

            var round = 2;
            _ = DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
}
