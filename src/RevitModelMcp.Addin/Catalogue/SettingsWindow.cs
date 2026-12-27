using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using ComboBox = System.Windows.Controls.ComboBox;
using Grid = System.Windows.Controls.Grid;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

internal sealed class SettingsWindow : Window
{
    private readonly IReadOnlyList<ToolsetSettingsStore.Preset> _presets = ToolsetSettingsStore.Presets;
    private readonly ToolsetSettingsStore _store = new(ToolsetSettingsStore.DefaultPath);
    private readonly DiscoveryCatalogue _catalogue = DiscoveryCatalogue.Load();
    private readonly Dictionary<string, ToggleButton> _switches = new(StringComparer.Ordinal);
    private readonly HashSet<string> _all;
    private readonly HashSet<string> _environment;
    private readonly ComboBox _role;
    private readonly ComboBoxItem _custom;
    private readonly TextBlock _roleDescription;
    private readonly TextBlock _count;
    private readonly TextBlock _notice;
    private HashSet<string> _selected;
    private bool _updating;

    internal SettingsWindow()
    {
        Title = Loc.T("What AI can use");
        Icon = Control.AppDialog.LoadAppIcon();
        Width = 900;
        Height = Math.Min(760, SystemParameters.WorkArea.Height);
        MinWidth = 640;
        MinHeight = 420;
        ShowInTaskbar = false;
        HouseTheme.Attach(this);
        _all = _catalogue.ResolveEnvironment(null);
        _selected = new HashSet<string>(_store.Load(out var diagnostic), StringComparer.Ordinal) { _catalogue.AlwaysOn };
        try { _environment = _catalogue.ResolveEnvironment(Environment.GetEnvironmentVariable("REVIT_MCP_TOOLSETS")); }
        catch (InvalidOperationException exception)
        {
            diagnostic = exception.Message;
            _environment = new HashSet<string>(StringComparer.Ordinal) { _catalogue.AlwaysOn };
        }

        var layout = new DockPanel();
        Content = layout;
        var header = new StackPanel { Margin = new Thickness(20, 12, 20, 8) };
        header.Children.Add(CatalogueChrome.Text(this, Title, "WindowHeading"));
        var lead = CatalogueChrome.Text(this, Loc.T("Choose what your AI app may do in Revit."));
        lead.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        header.Children.Add(lead);
        AddDock(header, Dock.Top);

        var actions = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(buttons, Dock.Right);
        actions.Children.Add(buttons);
        buttons.Children.Add(new Button { Content = Loc.T("Cancel"), IsCancel = true });
        var apply = new Button { Content = Loc.T("Apply"), Margin = new Thickness(8, 0, 0, 0), Style = (Style)FindResource("PrimaryButton") };
        apply.Click += (_, _) => Apply();
        buttons.Children.Add(apply);
        var timing = Description(Loc.T("Changes start working within about 10 seconds. You do not need to restart Revit.\nIf a new tool does not appear, restart your AI app."));
        timing.Margin = new Thickness(0, 0, 16, 0);
        timing.VerticalAlignment = VerticalAlignment.Center;
        actions.Children.Add(timing);
        var actionBar = new Border { Child = actions, Padding = new Thickness(20, 8, 20, 8), BorderThickness = new Thickness(0, 1, 0, 0) };
        actionBar.SetResourceReference(Border.BorderBrushProperty, "Border");
        AddDock(actionBar, Dock.Bottom);

        var body = new StackPanel { Margin = new Thickness(20, 4, 20, 16) };
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var roleLabel = CatalogueChrome.Text(this, Loc.T("Role"));
        roleLabel.FontWeight = FontWeights.SemiBold;
        roleLabel.VerticalAlignment = VerticalAlignment.Center;
        roleLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextHeading");
        _role = new ComboBox { MinWidth = 230, MinHeight = 34, Margin = new Thickness(12, 0, 12, 0) };
        AutomationProperties.SetName(_role, Loc.T("Role"));
        foreach (var preset in _presets)
            _role.Items.Add(new ComboBoxItem { Content = preset.Label });
        _custom = new ComboBoxItem { Content = Loc.T("Custom", "role") };
        _role.Items.Add(_custom);
        _role.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            if (_role.SelectedIndex >= 0 && _role.SelectedIndex < _presets.Count)
                _selected = PresetSets(_presets[_role.SelectedIndex]);
            UpdateSelection();
        };
        _roleDescription = CatalogueChrome.Text(this, "");
        _roleDescription.VerticalAlignment = VerticalAlignment.Center;
        _roleDescription.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _count = CatalogueChrome.Text(this, "");
        _count.FontWeight = FontWeights.SemiBold;
        _count.Margin = new Thickness(12, 0, 0, 0);
        _count.VerticalAlignment = VerticalAlignment.Center;
        _count.SetResourceReference(TextBlock.ForegroundProperty, "TextHeading");
        AutomationProperties.SetLiveSetting(_count, AutomationLiveSetting.Polite);
        var roleRow = new DockPanel();
        roleRow.Children.Add(roleLabel);
        roleRow.Children.Add(_role);
        DockPanel.SetDock(_count, Dock.Right);
        roleRow.Children.Add(_count);
        roleRow.Children.Add(_roleDescription);
        body.Children.Add(new Border { Child = roleRow, Style = (Style)FindResource("Card") });

        _notice = Description(Loc.Message(diagnostic) ?? (_all.SetEquals(_environment) ? "" : Loc.T("Deployment settings (REVIT_MCP_TOOLSETS) limit which sets the AI app can see.")));
        _notice.Margin = new Thickness(0, 8, 0, 0);
        _notice.Visibility = _notice.Text.Length == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        body.Children.Add(_notice);

        var sets = _catalogue.Sets.Where(set => set.Name != DiscoveryCatalogue.CodeSet).ToArray();
        AddSection(Loc.T("Read only"), null, sets.Where(set => set.IsReadOnly).ToArray());
        AddSection(Loc.T("Can change the model"), Loc.T("or save files", "smaller text after the heading Can change the model"), sets.Where(set => !set.IsReadOnly).ToArray());
        body.Children.Add(CodeRow(_catalogue.Sets.Single(set => set.Name == DiscoveryCatalogue.CodeSet)));
        UpdateSelection();
        Loaded += (_, _) => _role.Focus();

        void AddDock(FrameworkElement element, Dock edge)
        {
            DockPanel.SetDock(element, edge);
            layout.Children.Add(element);
        }

        void AddSection(string heading, string? detail, DiscoveryCatalogue.Toolset[] sectionSets)
        {
            if (sectionSets.Length == 0) return;
            var title = new WrapPanel { Margin = new Thickness(0, 16, 0, 2) };
            title.Children.Add(CatalogueChrome.Text(this, heading, "SectionHeading"));
            if (detail is not null)
            {
                var detailText = Description(detail);
                detailText.Margin = new Thickness(8, 0, 0, 0);
                detailText.VerticalAlignment = VerticalAlignment.Center;
                title.Children.Add(detailText);
            }
            body.Children.Add(title);

            var columns = sectionSets.Length == 1 ? 1 : 2;
            var grid = new Grid();
            for (var column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (var index = 0; index < sectionSets.Length; index++)
            {
                if (index % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var row = new Border
                {
                    Child = SetRow(sectionSets[index]),
                    MinHeight = 56,
                    Padding = new Thickness(0, 8, 0, 8),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Margin = columns == 1 ? new Thickness() : index % 2 == 0 ? new Thickness(0, 0, 16, 0) : new Thickness(16, 0, 0, 0)
                };
                row.SetResourceReference(Border.BorderBrushProperty, "Border");
                Grid.SetRow(row, index / columns);
                Grid.SetColumn(row, index % columns);
                grid.Children.Add(row);
            }
            body.Children.Add(grid);
        }
    }

    private Border CodeRow(DiscoveryCatalogue.Toolset set)
    {
        var badge = CatalogueChrome.Badge(CatalogueChrome.Text(this, Loc.T("Runs C# code"), "Caption"), "Warning", "WarningBg");
        badge.BorderThickness = new Thickness(1);
        badge.SetResourceReference(Border.BorderBrushProperty, "Warning");
        var row = new Border { Child = SetRow(set, badge, Loc.T("When this is off, saved tools and Batch processing can still run C#.")), Style = (Style)FindResource("Card"), Margin = new Thickness(0, 16, 0, 0) };
        row.SetResourceReference(Border.BackgroundProperty, "WarningBg");
        return row;
    }

    private DockPanel SetRow(DiscoveryCatalogue.Toolset set, Border? badge = null, string? warning = null)
    {
        var row = new DockPanel();
        var allowed = _environment.Contains(set.Name);
        if (set.Name == _catalogue.AlwaysOn)
        {
            var alwaysOn = CatalogueChrome.Badge(CatalogueChrome.Text(this, Loc.T("Always on"), "Caption"), "Muted");
            alwaysOn.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(alwaysOn, Dock.Right);
            row.Children.Add(alwaysOn);
        }
        else
        {
            var toggle = new ToggleButton { Style = (Style)FindResource("HouseSwitch"), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var help = warning is null ? set.Description : set.Description + " " + warning;
            if (!allowed)
            {
                var reason = Loc.T("Excluded by deployment settings. Local preferences cannot enable this set for the current connection.");
                toggle.ToolTip = reason;
                help += " " + reason;
            }
            AutomationProperties.SetName(toggle, set.Label);
            AutomationProperties.SetHelpText(toggle, help);
            toggle.Click += (_, _) =>
            {
                if (toggle.IsChecked == true) _selected.Add(set.Name);
                else _selected.Remove(set.Name);
                UpdateSelection();
            };
            _switches.Add(set.Name, toggle);
            DockPanel.SetDock(toggle, Dock.Right);
            row.Children.Add(toggle);
        }

        var name = CatalogueChrome.Text(this, set.Label);
        name.FontWeight = FontWeights.SemiBold;
        name.Margin = new Thickness(0, 0, 8, 0);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextHeading");
        var title = new WrapPanel();
        title.Children.Add(name);
        if (badge is not null)
        {
            badge.Margin = new Thickness(0, 0, 8, 0);
            title.Children.Add(badge);
        }
        var count = Description(CatalogueChrome.ToolCount(set.Tools.Length) + (allowed ? "" : " · " + Loc.T("Deployment off")));
        count.VerticalAlignment = VerticalAlignment.Center;
        title.Children.Add(count);

        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(title);
        var description = Description(set.Description);
        labels.Children.Add(description);
        if (warning is not null)
        {
            var warningText = Description(warning);
            labels.Children.Add(warningText);
            foreach (var text in new[] { count, description, warningText })
                text.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        }
        row.Children.Add(labels);
        return row;
    }

    private TextBlock Description(string text)
    {
        var description = CatalogueChrome.Text(this, text, "Caption");
        description.FontSize = 12;
        return description;
    }

    private HashSet<string> PresetSets(ToolsetSettingsStore.Preset preset) => new(preset.Sets ?? _all, StringComparer.Ordinal);

    private void UpdateSelection()
    {
        var matching = _presets.FirstOrDefault(preset => _selected.SetEquals(PresetSets(preset)));
        _updating = true;
        _custom.IsEnabled = matching is null;
        _custom.Visibility = matching is null ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        _role.SelectedIndex = matching is null ? _role.Items.Count - 1 : _presets.ToList().IndexOf(matching);
        _updating = false;
        _roleDescription.Text = matching?.Description ?? Loc.T("Your own set of tools.");
        AutomationProperties.SetHelpText(_role, _roleDescription.Text);
        foreach (var (name, toggle) in _switches)
            toggle.IsChecked = _selected.Contains(name);
        _count.Text = Loc.N("{1} of {0} tools on", "{1} of {0} tools on", _catalogue.CountTools(_all, _all), _catalogue.CountTools(_selected, _environment));
    }

    private void Apply()
    {
        try
        {
            _store.Save(_selected);
            DialogResult = true;
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
        {
            _notice.Text = Loc.T("Your choice could not be saved. Check access to the Model MCP folder and try again.");
            _notice.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            _notice.Visibility = WpfVisibility.Visible;
            _notice.BringIntoView();
        }
    }
}
