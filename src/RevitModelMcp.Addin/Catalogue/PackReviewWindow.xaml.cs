using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Policy;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

public partial class PackReviewWindow : Window
{
    internal PackReviewWindow(PackManifest pack, IReadOnlyList<ToolShare> tools)
        : this(pack, tools.Select(tool => new ToolShare.ShareEntry(tool, tool.Name, null)).ToArray(), null, null, null) { }

    internal PackReviewWindow(PackManifest pack, IReadOnlyList<ToolShare.ShareEntry> entries, string? fileName, string? fingerprint, int? revitYear)
    {
        InitializeComponent();
        HouseTheme.Attach(this);
        Icon = AppDialog.LoadAppIcon();
        PageGlyph.Content = CatalogueChrome.Briefcase(32);
        ProductFooter.Content = CatalogueChrome.Footer(this);
        FileName.Text = fileName ?? pack.Name;
        FileName.ToolTip = FileName.Text;
        Summary.Content = PackHeading(this, pack, "Declared publisher: " + pack.Publisher);
        TrustBadge.Content = CatalogueChrome.Badge(CatalogueChrome.Text(this, "Publisher not verified", "Caption"), "Warning", "WarningBg");
        AddsHeading.Content = CatalogueChrome.Section(this, fileName is null ? "Tools in this pack" : "What this pack adds", CatalogueChrome.ToolCount(entries.Count));
        var unsupportedYear = false;
        foreach (var entry in entries)
        {
            var tool = entry.Share;
            var name = tool?.Label ?? entry.Name;
            var row = new DockPanel { MinHeight = 48, Margin = new Thickness(0, 4, 0, 4) };
            var effects = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            if (entry.Refusal is not null) AddBadge("Cannot import", "Error", "ErrorBg");
            if (tool is not null)
            {
                if (tool.Mode == "action") AddBadge("Changes model");
                if (tool.Form?.Any(block => block.Kind == "file" && block.Direction == "out") == true) AddBadge("Writes a file");
                if (effects.Children.Count == 0) AddBadge("Read mode");
                unsupportedYear |= revitYear is int year && tool.TestedRevitYears.Length != 0 && !tool.TestedRevitYears.Contains(year);
                var source = new Button
                {
                    Content = CatalogueChrome.Name(this, name), Style = (Style)FindResource("HouseLinkButton"),
                    ToolTip = PolicyProvider.Refusal("get-tool") ?? name, IsEnabled = PolicyProvider.Refusal("get-tool") is null
                };
                ToolTipService.SetShowOnDisabled(source, true);
                System.Windows.Automation.AutomationProperties.SetName(source, "Review source for " + name);
                source.Click += (_, _) =>
                {
                    if (PolicyProvider.Refusal("get-tool") is string refusal)
                    {
                        AppDialog.Show("Source unavailable", refusal, owner: this);
                        return;
                    }
                    new ToolCodeWindow(tool.ToDefinition(tool.Name, "", "", ""), name) { Owner = this }.ShowDialog();
                };
                Sources.Children.Add(source);
            }
            void AddBadge(string label, string foreground = "Link", string background = "SelectedTint") =>
                effects.Children.Add(CatalogueChrome.Badge(CatalogueChrome.Text(this, label, "Caption"), foreground, background));
            DockPanel.SetDock(effects, Dock.Right); row.Children.Add(effects);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var title = CatalogueChrome.Name(this, name);
            title.FontWeight = FontWeights.SemiBold;
            labels.Children.Add(title);
            labels.Children.Add(CatalogueChrome.Text(this, entry.Refusal ?? tool?.Description ?? "", "Caption"));
            row.Children.Add(labels);
            var border = new Border { Child = row, BorderThickness = new Thickness(0, Members.Children.Count == 0 ? 0 : 1, 0, 0) };
            border.SetResourceReference(Border.BorderBrushProperty, "Border");
            Members.Children.Add(border);
        }
        Warning.Visibility = fileName is null ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        RibbonHint.Visibility = Warning.Visibility;
        InstallButton.Visibility = Warning.Visibility;
        CancelButton.Content = fileName is null ? "Close" : "Cancel";
        var invalid = entries.Any(entry => entry.Refusal is not null);
        InstallButton.IsEnabled = !invalid;
        MemberWarning.Text = invalid ? "This pack has invalid members. Ask the sender for a corrected file." :
            unsupportedYear ? $"Some tools do not list Revit {revitYear} as a tested version." : "";
        MemberWarning.Visibility = MemberWarning.Text.Length == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        AddDetail("Pack ID", pack.Id);
        AddDetail("Description", pack.Description);
        AddDetail("Homepage", pack.Homepage);
        AddDetail("Support", pack.Support);
        AddDetail("File SHA-256", fingerprint);
        if (fingerprint is not null) Details.Children.Add(CatalogueChrome.Text(this, "A file fingerprint identifies its contents, not its publisher.", "Caption"));

        void AddDetail(string label, string? value)
        {
            if (value is null) return;
            var text = CatalogueChrome.Text(this, $"{label}: {value}");
            text.FontWeight = FontWeights.Normal;
            Details.Children.Add(text);
        }
    }

    internal static DockPanel PackHeading(Window window, PackManifest pack, string summary)
    {
        var panel = new DockPanel();
        var glyph = CatalogueChrome.Briefcase(20);
        if (pack.Icon is not null)
        {
            try { glyph.Source = ToolIcons.Decode(pack.Icon, 32); }
            catch (Exception exception) when (exception is ArgumentException or FormatException or System.IO.IOException or NotSupportedException or InvalidOperationException) { }
        }
        var tile = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(4), Child = glyph, Margin = new Thickness(0, 0, 8, 0) };
        tile.SetResourceReference(Border.BackgroundProperty, "SelectedTint");
        panel.Children.Add(tile);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = CatalogueChrome.Name(window, pack.Name, tooltip: $"{pack.Name} {pack.Version}");
        title.FontWeight = FontWeights.SemiBold;
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var version = new Run(" " + pack.Version) { FontSize = 11 };
        version.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Muted");
        title.Inlines.Add(version);
        labels.Children.Add(title);
        labels.Children.Add(CatalogueChrome.Name(window, summary, "Caption"));
        panel.Children.Add(labels);
        return panel;
    }

    private void InstallClick(object sender, RoutedEventArgs args) => DialogResult = true;
}
