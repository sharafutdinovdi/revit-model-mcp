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
    internal static PackManifest? Prompt(Window owner)
    {
        var dialog = new Window
        {
            Owner = owner,
            Title = "Export pack",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Icon = AppDialog.LoadAppIcon()
        };
        HouseTheme.Attach(dialog);
        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        panel.Children.Add(CatalogueChrome.Header(dialog, "Export pack", "Choose a reusable identity for this pack."));
        var id = Field("Pack ID (publisher.pack-name)", "", 80);
        var name = Field("Name", "", 160);
        var version = Field("Version", "1.0.0", 80);
        var publisher = Field("Publisher", "", 160);
        var description = Field("Description", "", 4000);
        var minimum = Field("Minimum Model MCP version", Application.AddinVersion.Split('+')[0], 80);
        var instruction = Field("Instructions for AI apps (optional)", "", 512);
        var error = CatalogueChrome.Text(dialog, "");
        error.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        panel.Children.Add(error);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)dialog.FindResource("SecondaryButton") };
        var next = new Button { Content = "Choose tools…", Style = (Style)dialog.FindResource("PrimaryButton"), Margin = new Thickness(8, 0, 0, 0) };
        actions.Children.Add(cancel); actions.Children.Add(next); panel.Children.Add(actions);
        PackManifest? result = null;
        next.Click += (_, _) =>
        {
            var manifest = new PackManifest
            {
                Id = id.Text.Trim(),
                Name = name.Text.Trim(),
                Version = version.Text.Trim(),
                Publisher = publisher.Text.Trim(),
                Description = description.Text.Trim(),
                MinProductVersion = minimum.Text.Trim(),
                RevitYears = [],
                AiInstruction = string.IsNullOrWhiteSpace(instruction.Text) ? null : instruction.Text.Trim()
            };
            try { manifest.ValidateV2(); }
            catch (ArgumentException exception) { error.Text = exception.Message; return; }
            result = manifest;
            dialog.DialogResult = true;
        };
        var layout = new DockPanel();
        var footer = CatalogueChrome.Footer(dialog);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(panel);
        dialog.Content = layout;
        dialog.Loaded += (_, _) => id.Focus();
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
