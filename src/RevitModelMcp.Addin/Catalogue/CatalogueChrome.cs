using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Help;
using RevitModelMcp.Core.Localization;
using Grid = System.Windows.Controls.Grid;

namespace RevitModelMcp.Catalogue;

internal static class CatalogueChrome
{
    internal static string ToolCount(int count) => Loc.N("{0} tool", "{0} tools", count);

    internal static TextBlock Text(Window window, string text, string style = "BodyText") => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Style = (Style)window.FindResource(style)
    };

    internal static TextBlock Name(Window window, string text, string style = "BodyText", string? tooltip = null)
    {
        var label = Text(window, text, style);
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.ToolTip = tooltip ?? text;
        return label;
    }

    internal static Image Briefcase(int size)
    {
        var image = new Image { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        image.SetResourceReference(Image.SourceProperty, "HouseBriefcase");
        return image;
    }

    internal static Image Logo(int size)
    {
        var image = new Image { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        image.SetResourceReference(Image.SourceProperty, "HouseLogo");
        return image;
    }

    internal static Border Header(Window window, string heading, string subtitle)
    {
        var layout = new DockPanel();
        var logo = Logo(32);
        logo.Margin = new Thickness(0, 0, 8, 0);
        layout.Children.Add(logo);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(Text(window, heading, "WindowHeading"));
        labels.Children.Add(Text(window, subtitle, "Caption"));
        layout.Children.Add(labels);
        var border = new Border { Child = layout, Padding = new Thickness(20, 12, 20, 12), MinHeight = 72, BorderThickness = new Thickness(0, 0, 0, 1) };
        border.SetResourceReference(Border.BackgroundProperty, "Raised");
        border.SetResourceReference(Border.BorderBrushProperty, "Border");
        return border;
    }

    internal static Border Badge(TextBlock text, string foreground = "Link", string background = "SelectedTint")
    {
        text.FontWeight = FontWeights.SemiBold;
        text.SetResourceReference(TextBlock.ForegroundProperty, foreground);
        var badge = new Border { Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(4), Child = text, VerticalAlignment = VerticalAlignment.Center };
        badge.SetResourceReference(Border.BackgroundProperty, background);
        return badge;
    }

    internal static Grid Section(Window window, string heading, string? status = null)
    {
        var grid = new Grid { Margin = new Thickness(0, 12, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Text(window, heading, "SectionHeading"));
        var rule = new Border { Height = 1, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        rule.SetResourceReference(Border.BackgroundProperty, "Border");
        Grid.SetColumn(rule, 1); grid.Children.Add(rule);
        if (status is not null)
        {
            var label = Text(window, status, "Caption");
            label.Margin = new Thickness(12, 0, 0, 0);
            label.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(label, 2); grid.Children.Add(label);
        }
        return grid;
    }

    internal static FrameworkElement Footer(Window owner)
    {
        var dock = new DockPanel { LastChildFill = false };
        var version = FileVersionInfo.GetVersionInfo(typeof(CatalogueChrome).Assembly.Location).ProductVersion ?? "0.0.0";
        var versionText = Text(owner, "Model MCP " + VersionText.Format(version), "Caption");
        versionText.VerticalAlignment = VerticalAlignment.Center;
        versionText.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(versionText, Dock.Right); dock.Children.Add(versionText);
        var links = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var (label, url) in new[] { (Loc.T("Documentation"), HelpLinks.Documentation), (Loc.T("Star on GitHub"), HelpLinks.Source), (Loc.T("Support the project"), HelpLinks.Support) })
        {
            var text = Text(owner, "");
            text.Margin = new Thickness(0, 0, 16, 0);
            var link = new Hyperlink(new Run(label)) { NavigateUri = new Uri(url) };
            link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Link");
            link.RequestNavigate += (_, args) =>
            {
                args.Handled = true;
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { AppDialog.Show(Loc.T("Could not open link"), Loc.F("Open this address in your browser: {0}", url), owner: owner); }
            };
            text.Inlines.Add(link); links.Children.Add(text);
        }
        dock.Children.Add(links);
        var footer = new Border { MinHeight = 44, Padding = new Thickness(20, 8, 20, 8), BorderThickness = new Thickness(0, 1, 0, 0), Child = dock };
        footer.SetResourceReference(Border.BackgroundProperty, "Raised");
        footer.SetResourceReference(Border.BorderBrushProperty, "Border");
        return footer;
    }
}
