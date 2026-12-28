using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Ui.Kit;
using TextBox = System.Windows.Controls.TextBox;
using Visibility = System.Windows.Visibility;

namespace RevitModelMcp.Control;

internal static class ToolEditDialog
{
    internal static ToolPresentation? Show(Window owner, string toolName, string label, ToolPresentation presentation, string? error = null)
    {
        var dialog = new Window
        {
            Title = Loc.T("Edit tool"),
            Owner = owner,
            Icon = AppDialog.LoadAppIcon(),
            Width = 440,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        KitTheme.Apply(dialog);
        var chosen = presentation;
        ToolPresentation? result = null;
        void Identify(DependencyObject control, string id, string name)
        {
            AutomationProperties.SetAutomationId(control, "Edit." + id);
            AutomationProperties.SetName(control, name);
        }
        static TextBlock Caption(string text)
        {
            var caption = new TextBlock { Text = text, FontSize = 11.5, Margin = new Thickness(0, 12, 0, 4), TextWrapping = TextWrapping.Wrap };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            return caption;
        }
        var root = new DockPanel { Margin = new Thickness(20) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true };
        var save = new Button { Content = Loc.T("Save"), IsDefault = true, Style = (Style)dialog.FindResource("PrimaryButton"), Margin = new Thickness(8, 0, 0, 0) };
        Identify(cancel, "Cancel", Loc.T("Cancel")); Identify(save, "Save", Loc.T("Save"));
        footer.Children.Add(cancel); footer.Children.Add(save);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var content = new StackPanel();
        var heading = KitTheme.Heading(label, 18);
        heading.Margin = new Thickness(0, 0, 0, 12);
        content.Children.Add(heading);
        var labelRow = new DockPanel();
        var preview = new Image { Source = ToolIcons.Load(chosen, 32, toolName: toolName), Width = 32, Height = 32, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(preview, BitmapScalingMode.HighQuality);
        DockPanel.SetDock(preview, Dock.Left); labelRow.Children.Add(preview);
        var labelPanel = new StackPanel();
        var caption = Caption(Loc.T("Label")); caption.Margin = new Thickness(0, 0, 0, 4);
        labelPanel.Children.Add(caption);
        var box = new TextBox { Text = presentation.Label, MaxLength = 80 };
        Identify(box, "Label", Loc.T("Label")); labelPanel.Children.Add(box); labelRow.Children.Add(labelPanel); content.Children.Add(labelRow);
        content.Children.Add(Caption(Loc.T("Icon")));
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        var load = new Button { Content = Loc.T("Load PNG…") };
        var reset = new Button { Content = Loc.T("Use default"), Margin = new Thickness(8, 0, 0, 0) };
        Identify(load, "LoadIcon", Loc.T("Load PNG…")); Identify(reset, "DefaultIcon", Loc.T("Use default"));
        choices.Children.Add(load); choices.Children.Add(reset); content.Children.Add(choices);
        var hint = Caption(Loc.T("PNG up to 256 KB.")); hint.Margin = new Thickness(0, 4, 0, 12); content.Children.Add(hint);
        var hairline = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 12) };
        hairline.SetResourceReference(Border.BackgroundProperty, "Border"); content.Children.Add(hairline);
        var own = new CheckBox { Content = Loc.T("This tool manages its own model changes"), IsChecked = presentation.TransactionMode == "group", FontSize = 12.5 };
        Identify(own, "OwnTransactions", Loc.T("This tool manages its own model changes")); content.Children.Add(own);
        var transactionHint = Caption(Loc.T("Leave this off unless the author of the tool asks for it.")); transactionHint.Margin = new Thickness(0, 4, 0, 0); content.Children.Add(transactionHint);
        var errorLine = new TextBlock { Text = error ?? "", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), Visibility = string.IsNullOrEmpty(error) ? Visibility.Collapsed : Visibility.Visible };
        errorLine.SetResourceReference(TextBlock.ForegroundProperty, "Error"); Identify(errorLine, "Error", Loc.T("Error")); content.Children.Add(errorLine);
        box.TextChanged += (_, _) =>
        {
            errorLine.Text = "";
            errorLine.Visibility = Visibility.Collapsed;
        };
        load.Click += (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = Loc.T("PNG image") + " (*.png)|*.png", CheckFileExists = true };
            if (picker.ShowDialog(dialog) != true) return;
            try
            {
                chosen = ToolIcons.Import(picker.FileName, presentation);
                preview.Source = ToolIcons.Load(chosen, 32, toolName: toolName);
                errorLine.Text = ""; errorLine.Visibility = Visibility.Collapsed;
            }
            catch (Exception exception) { errorLine.Text = Loc.Message(exception.Message); errorLine.Visibility = Visibility.Visible; }
        };
        reset.Click += (_, _) => { chosen = chosen with { SmallPng = "", LargePng = "" }; preview.Source = ToolIcons.Load(chosen, 32, toolName: toolName); };
        save.Click += (_, _) =>
        {
            result = presentation with { Label = box.Text, SmallPng = chosen.SmallPng, LargePng = chosen.LargePng, TransactionMode = own.IsChecked == true ? "group" : "auto" };
            dialog.DialogResult = true;
        };
        root.Children.Add(content); dialog.Content = root;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return dialog.ShowDialog() == true ? result : null;
    }
}
