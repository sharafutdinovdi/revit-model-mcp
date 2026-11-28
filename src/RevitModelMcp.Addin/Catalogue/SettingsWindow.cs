using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using RevitModelMcp.Core.Control;
using Grid = System.Windows.Controls.Grid;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

internal sealed class SettingsWindow : Window
{
    private readonly ToolsetSettingsStore _store = new(ToolsetSettingsStore.DefaultPath);
    private readonly DiscoveryCatalogue _catalogue = DiscoveryCatalogue.Load();
    private readonly Dictionary<string, ToggleButton> _switches = new(StringComparer.Ordinal);
    private readonly HashSet<string> _all;
    private readonly HashSet<string> _environment;
    private readonly RadioButton[] _presets;
    private readonly TextBlock _count;
    private readonly TextBlock _notice;
    private readonly Button _apply;
    private HashSet<string> _selected;

    internal SettingsWindow()
    {
        Icon = RevitModelMcp.Control.AppDialog.LoadAppIcon();
        Title = "Settings";
        Width = 900;
        Height = 600;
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
        var header = new DockPanel { Margin = new Thickness(20, 12, 20, 4) };
        _count = CatalogueChrome.Text(this, "", "SectionHeading");
        _count.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(_count, "Visible AI tools");
        AutomationProperties.SetLiveSetting(_count, AutomationLiveSetting.Polite);
        DockPanel.SetDock(_count, Dock.Right);
        header.Children.Add(_count);
        header.Children.Add(CatalogueChrome.Text(this, "Settings", "WindowHeading"));
        AddDock(header, Dock.Top);
        var actions = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        actions.Children.Add(buttons);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("SecondaryButton") };
        buttons.Children.Add(cancel);
        _apply = new Button { Content = "Apply", Margin = new Thickness(8, 0, 0, 0), Style = (Style)FindResource("PrimaryButton") };
        _apply.Click += (_, _) => Apply();
        buttons.Children.Add(_apply);
        actions.Children.Add(CatalogueChrome.Text(this, "Packs and ribbon buttons are not affected.", "Caption"));
        var actionBar = new Border { Child = actions, Padding = new Thickness(20, 8, 20, 8), BorderThickness = new Thickness(0, 1, 0, 0) };
        actionBar.SetResourceReference(Border.BorderBrushProperty, "Border");
        AddDock(actionBar, Dock.Bottom);

        var body = new StackPanel { Margin = new Thickness(20, 0, 20, 16) };
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var tabs = new WrapPanel();
        var tabBar = new Border { Child = tabs, BorderThickness = new Thickness(0, 0, 0, 1) };
        tabBar.SetResourceReference(Border.BorderBrushProperty, "Border");
        body.Children.Add(tabBar);
        _presets = new RadioButton[ToolsetSettingsStore.Presets.Count];
        for (var index = 0; index < _presets.Length; index++)
        {
            var presetIndex = index;
            var preset = ToolsetSettingsStore.Presets[index];
            var button = new RadioButton { Content = preset.Label, GroupName = "ToolsetPreset", Style = (Style)FindResource("KitTab") };
            AutomationProperties.SetHelpText(button, $"{_catalogue.CountTools(PresetSets(index), _environment)} visible tools");
            button.Click += (_, _) => { _selected = PresetSets(presetIndex); UpdateSelection(); };
            _presets[index] = button;
            tabs.Children.Add(button);
        }
        _notice = CatalogueChrome.Text(this, diagnostic ?? (_all.SetEquals(_environment) ? "" : "Deployment settings limit which sets the AI app can see."), "Caption");
        _notice.Margin = new Thickness(0, 8, 0, 0);
        _notice.Visibility = _notice.Text.Length == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        body.Children.Add(_notice);

        var columns = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        body.Children.Add(columns);
        var first = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
        var second = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };
        var divider = new Border();
        divider.SetResourceReference(Border.BackgroundProperty, "Border");
        Grid.SetColumn(divider, 1);
        Grid.SetColumn(second, 2);
        columns.Children.Add(first);
        columns.Children.Add(divider);
        columns.Children.Add(second);
        var sets = _catalogue.Sets.ToArray();
        for (var index = 0; index < sets.Length; index++)
            (index < (sets.Length + 1) / 2 ? first : second).Children.Add(SetCard(sets[index]));
        UpdateSelection();
        Loaded += (_, _) => (_presets.FirstOrDefault(preset => preset.IsChecked == true) ?? _presets[0]).Focus();

        void AddDock(FrameworkElement element, Dock edge)
        {
            DockPanel.SetDock(element, edge);
            layout.Children.Add(element);
        }
    }

    private Border SetCard(DiscoveryCatalogue.Toolset set)
    {
        var card = new DockPanel { MinHeight = 38 };
        if (set.Name != _catalogue.AlwaysOn)
        {
            var toggle = new ToggleButton { Style = (Style)FindResource("HouseSwitch"), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(toggle, set.Label);
            ToolTipService.SetShowOnDisabled(toggle, true);
            if (!_environment.Contains(set.Name)) toggle.ToolTip = "Excluded by deployment settings. Local preferences cannot enable this set for the current connection.";
            toggle.Click += (_, _) =>
            {
                if (toggle.IsChecked == true) _selected.Add(set.Name);
                else _selected.Remove(set.Name);
                UpdateSelection();
            };
            _switches.Add(set.Name, toggle);
            DockPanel.SetDock(toggle, Dock.Right);
            card.Children.Add(toggle);
        }
        var labels = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var title = CatalogueChrome.Text(this, set.Label);
        title.FontWeight = FontWeights.SemiBold;
        labels.Children.Add(title);
        var status = set.Name == _catalogue.AlwaysOn ? " · Always on" : _environment.Contains(set.Name) ? "" : " · Deployment off";
        var count = CatalogueChrome.Text(this, set.Tools.Length + status, "Caption");
        count.Margin = new Thickness(8, 0, 0, 0);
        count.VerticalAlignment = VerticalAlignment.Center;
        labels.Children.Add(count);
        card.Children.Add(labels);
        var row = new Border { Child = card, BorderThickness = new Thickness(0, 0, 0, 1) };
        row.SetResourceReference(Border.BorderBrushProperty, "Border");
        return row;
    }

    private HashSet<string> PresetSets(int index) => new(ToolsetSettingsStore.Presets[index].Sets ?? _all, StringComparer.Ordinal);

    private void UpdateSelection()
    {
        var matching = -1;
        for (var index = 0; index < _presets.Length; index++)
            if (matching < 0 && _selected.SetEquals(PresetSets(index))) matching = index;
        for (var index = 0; index < _presets.Length; index++)
            _presets[index].IsChecked = index == matching;
        foreach (var (name, toggle) in _switches)
            toggle.IsChecked = _selected.Contains(name);
        var baseline = _catalogue.CountTools(_all, _all);
        var effective = _catalogue.CountTools(_selected, _environment);
        _count.Text = $"{effective} / {baseline}";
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
            _notice.Text = "Settings could not be saved. Check access to the settings folder and try again.";
            _notice.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            _notice.Visibility = WpfVisibility.Visible;
        }
    }
}
