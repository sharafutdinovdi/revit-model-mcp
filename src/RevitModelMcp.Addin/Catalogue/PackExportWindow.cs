using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Tools;
using TextBox = System.Windows.Controls.TextBox;
using WpfControl = System.Windows.Controls.Control;

namespace RevitModelMcp.Catalogue;

internal static class PackExportWindow
{
    internal sealed record ExportRequest(PackManifest Manifest, PackManifest? Selection);
    private sealed record Choice(string Label, PackManifest? Pack);

    internal static ExportRequest? Prompt(Window owner, IReadOnlyList<PackManifest> packs)
    {
        var dialog = new Window
        {
            Owner = owner, Title = "Export pack", Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Icon = AppDialog.LoadAppIcon()
        };
        HouseTheme.Attach(dialog);
        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        panel.Children.Add(CatalogueChrome.Text(dialog, "Export pack", "WindowHeading"));
        var choices = new ComboBox { ItemTemplate = (DataTemplate)dialog.FindResource("HouseChoiceLabel") };
        choices.SetResourceReference(WpfControl.StyleProperty, "HouseSelect");
        choices.Items.Add(new Choice("Choose tools in the next step", null));
        foreach (var pack in packs) choices.Items.Add(new Choice($"{pack.Name} {pack.Version} · {pack.Publisher}", pack));
        choices.SelectedIndex = 0;
        if (packs.Count != 0) AddField("Start with", choices);
        var name = Field("Name", "", 160);
        var version = Field("Version", "1.0.0", 80);
        var publisher = Field("Publisher", "", 160);
        var error = CatalogueChrome.Text(dialog, "");
        error.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        panel.Children.Add(error);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)dialog.FindResource("SecondaryButton") };
        var next = new Button { Content = "Choose tools…", Style = (Style)dialog.FindResource("PrimaryButton"), Margin = new Thickness(8, 0, 0, 0) };
        actions.Children.Add(cancel); actions.Children.Add(next); panel.Children.Add(actions);
        choices.SelectionChanged += (_, _) =>
        {
            var selected = ((Choice)choices.SelectedItem).Pack;
            name.Text = selected?.Name ?? "";
            version.Text = selected?.Version ?? "1.0.0";
            publisher.Text = selected?.Publisher ?? "";
            error.Text = "";
        };
        ExportRequest? result = null;
        next.Click += (_, _) =>
        {
            var selected = ((Choice)choices.SelectedItem).Pack;
            var manifest = (selected ?? new PackManifest { Id = Guid.NewGuid().ToString("N") }) with
            {
                Name = name.Text.Trim(), Version = version.Text.Trim(), Publisher = publisher.Text.Trim()
            };
            try { manifest.Validate(); }
            catch (ArgumentException exception) { error.Text = "Check the name, version and publisher. " + exception.Message; return; }
            result = new ExportRequest(manifest, selected);
            dialog.DialogResult = true;
        };
        var layout = new DockPanel();
        var footer = CatalogueChrome.Footer(dialog);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(panel);
        dialog.Content = layout;
        dialog.Loaded += (_, _) => (packs.Count == 0 ? (WpfControl)name : choices).Focus();
        return dialog.ShowDialog() == true ? result : null;

        void AddField(string label, WpfControl input)
        {
            var caption = new Label { Content = label, Target = input, Padding = new Thickness(0), Margin = new Thickness(0, 8, 0, 4) };
            caption.SetResourceReference(WpfControl.ForegroundProperty, "Text");
            AutomationProperties.SetName(input, label);
            panel.Children.Add(caption); panel.Children.Add(input);
        }

        TextBox Field(string label, string value, int length)
        {
            var input = new TextBox { Text = value, MaxLength = length };
            input.SetResourceReference(WpfControl.StyleProperty, "HouseTextField");
            AddField(label, input);
            return input;
        }
    }
}
