using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;

namespace RevitModelMcp.Catalogue;

/// <summary>Small questions that both My tools and Arrange ribbon ask about a ribbon group.</summary>
internal static class RibbonLayoutPrompts
{
    internal static string[] KindLabels => [Loc.T("Menu"), Loc.T("Small buttons")];

    internal static RibbonPlaceKind KindAt(int index) => index == 1 ? RibbonPlaceKind.SmallButtons : RibbonPlaceKind.Menu;

    internal static string KindHelp(RibbonPlaceKind kind) => kind == RibbonPlaceKind.SmallButtons
        ? Loc.T("Up to 15 small buttons on a panel with the group name.")
        : Loc.T("One drop-down button with the group name and up to 15 tools.");

    /// <summary>Asks for a group name, and for its kind when <paramref name="kind"/> is given.</summary>
    internal static (string Label, RibbonPlaceKind Kind)? Group(Window owner, string heading, string label, RibbonPlaceKind? kind, Func<string, string?> refusal)
    {
        var (dialog, content, accept) = Create(owner, heading, kind is null ? Loc.T("Rename") : Loc.T("Add"));
        content.Children.Add(CatalogueChrome.Text(dialog, Loc.T("Name"), "Caption"));
        var name = new TextBox { Text = label, MaxLength = RibbonLayoutStore.MaxLabelLength, Margin = new Thickness(0, 4, 0, 0) };
        name.SetResourceReference(FrameworkElement.StyleProperty, "HouseTextField");
        Identify(name, "RibbonGroup.Name", Loc.T("Group name"));
        content.Children.Add(name);
        var choice = new ComboBox { ItemsSource = KindLabels, SelectedIndex = kind == RibbonPlaceKind.SmallButtons ? 1 : 0, Margin = new Thickness(0, 4, 0, 4) };
        Identify(choice, "RibbonGroup.Kind", Loc.T("Show the group as"));
        if (kind is not null)
        {
            var caption = CatalogueChrome.Text(dialog, Loc.T("Show as"), "Caption");
            caption.Margin = new Thickness(0, 12, 0, 0);
            content.Children.Add(caption);
            content.Children.Add(choice);
            var help = CatalogueChrome.Text(dialog, KindHelp(KindAt(choice.SelectedIndex)), "Caption");
            choice.SelectionChanged += (_, _) => help.Text = KindHelp(KindAt(choice.SelectedIndex));
            content.Children.Add(help);
        }
        var error = CatalogueChrome.Text(dialog, "");
        error.Margin = new Thickness(0, 8, 0, 0);
        error.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        content.Children.Add(error);
        accept.Click += (_, _) =>
        {
            error.Text = refusal(name.Text) ?? "";
            if (error.Text.Length == 0) dialog.DialogResult = true;
            else name.Focus();
        };
        dialog.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        return dialog.ShowDialog() == true ? (name.Text.Trim(), KindAt(choice.SelectedIndex)) : null;
    }

    /// <summary>Asks what happens to the tools of a deleted group.</summary>
    /// <param name="choice">Index in <paramref name="targets"/>, or null to take the tools off the ribbon.</param>
    internal static bool DeleteGroup(Window owner, string label, int count, string[] targets, out int? choice)
    {
        var (dialog, content, accept) = Create(owner, Loc.F("Delete {0}?", label), Loc.T("Delete group"));
        accept.SetResourceReference(FrameworkElement.StyleProperty, "DangerButton");
        var question = CatalogueChrome.Text(dialog, Loc.N("What should happen to its {0} tool?", "What should happen to its {0} tools?", count));
        content.Children.Add(question);
        var options = new ComboBox
        {
            ItemsSource = new[] { Loc.T("Take off the ribbon, keep in My tools") }.Concat(targets.Select(target => Loc.F("Move to {0}", target))).ToArray(),
            SelectedIndex = 0,
            Margin = new Thickness(0, 8, 0, 0)
        };
        Identify(options, "RibbonGroup.DeleteTarget", Loc.T("What happens to the tools"));
        content.Children.Add(options);
        accept.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => options.Focus();
        var confirmed = dialog.ShowDialog() == true;
        choice = options.SelectedIndex > 0 ? options.SelectedIndex - 1 : null;
        return confirmed;
    }

    private static (Window Dialog, StackPanel Content, Button Accept) Create(Window owner, string heading, string action)
    {
        var dialog = new Window
        {
            Owner = owner,
            Title = heading,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Icon = Control.AppDialog.LoadAppIcon()
        };
        HouseTheme.Attach(dialog);
        var content = new StackPanel();
        var title = CatalogueChrome.Text(dialog, heading, "WindowHeading");
        title.Margin = new Thickness(0, 0, 0, 12);
        content.Children.Add(title);
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButton");
        Identify(cancel, "RibbonGroup.Cancel", Loc.T("Cancel"));
        var accept = new Button { Content = action, IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        accept.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        Identify(accept, "RibbonGroup.Accept", action);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { cancel, accept } };
        dialog.Content = new StackPanel { Margin = new Thickness(20, 16, 20, 16), Children = { content, footer } };
        return (dialog, content, accept);
    }

    private static void Identify(DependencyObject control, string id, string name)
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, name);
    }
}
