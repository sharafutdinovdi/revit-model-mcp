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
    private readonly ComboBox _preset;
    private readonly TextBlock _count;
    private readonly TextBlock _notice;
    private readonly Border[] _comparison;
    private readonly Button _apply;
    private HashSet<string> _selected;
    private bool _syncing;

    internal SettingsWindow()
    {
        Title = "Model MCP";
        Width = 760;
        Height = 800;
        MinWidth = 560;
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
        AddDock(CatalogueChrome.Header(this, "Settings", "Choose which built-in tools your AI app can see."), Dock.Top);
        AddDock(CatalogueChrome.Footer(this), Dock.Bottom);
        var actions = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        actions.Children.Add(buttons);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("SecondaryButton") };
        buttons.Children.Add(cancel);
        _apply = new Button { Content = "Apply settings", Margin = new Thickness(8, 0, 0, 0), Style = (Style)FindResource("PrimaryButton") };
        _apply.Click += (_, _) => Apply();
        buttons.Children.Add(_apply);
        actions.Children.Add(CatalogueChrome.Text(this, "Packs and ribbon buttons are not affected.", "Caption"));
        var actionBar = Card(actions, new Thickness(20, 8, 20, 8));
        AddDock(actionBar, Dock.Bottom);

        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var strip = new DockPanel();
        _count = CatalogueChrome.Text(this, "", "SummaryCount");
        _count.Margin = new Thickness(12, 0, 0, 0);
        AutomationProperties.SetLiveSetting(_count, AutomationLiveSetting.Polite);
        DockPanel.SetDock(_count, Dock.Right);
        strip.Children.Add(_count);
        var countLabel = new StackPanel();
        countLabel.Children.Add(CatalogueChrome.Text(this, "AI app tool list", "SectionHeading"));
        countLabel.Children.Add(CatalogueChrome.Text(this, "Built-in tools only. Visibility is not a permission.", "Caption"));
        strip.Children.Add(countLabel);
        var rule = new Border { Child = strip, BorderThickness = new Thickness(4, 0, 0, 0), Padding = new Thickness(12, 8, 12, 8) };
        rule.SetResourceReference(Border.BorderBrushProperty, "Accent");
        body.Children.Add(Card(rule, new Thickness(0)));

        var presetRow = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var presetLabel = CatalogueChrome.Text(this, "Preset");
        presetLabel.Margin = new Thickness(0, 0, 8, 0);
        presetLabel.VerticalAlignment = VerticalAlignment.Center;
        presetRow.Children.Add(presetLabel);
        _preset = new ComboBox { Style = (Style)FindResource("HouseSelect"), ItemTemplate = (DataTemplate)FindResource("HouseStringChoice") };
        AutomationProperties.SetLabeledBy(_preset, presetLabel);
        presetRow.Children.Add(_preset);
        body.Children.Add(presetRow);
        _notice = CatalogueChrome.Text(this, diagnostic ?? (_all.SetEquals(_environment) ? "" : "Deployment settings limit which sets the AI app can see."), "Caption");
        _notice.Margin = new Thickness(0, 8, 0, 0);
        _notice.Visibility = _notice.Text.Length == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        body.Children.Add(_notice);

        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        body.Children.Add(columns);
        var builtIn = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        builtIn.Children.Add(CatalogueChrome.Section(this, "Built-in sets"));
        var sets = new UniformGrid { Columns = 2 };
        foreach (var set in _catalogue.Sets)
            sets.Children.Add(SetCard(set));
        builtIn.Children.Add(sets);
        columns.Children.Add(builtIn);

        var comparison = new StackPanel();
        comparison.Children.Add(CatalogueChrome.Section(this, "Preset comparison"));
        Grid.SetColumn(comparison, 1);
        columns.Children.Add(comparison);
        _comparison = new Border[ToolsetSettingsStore.Presets.Count];
        for (var index = 0; index < _comparison.Length; index++)
        {
            var preset = ToolsetSettingsStore.Presets[index];
            var names = PresetSets(index);
            var count = _catalogue.CountTools(names, _environment);
            _preset.Items.Add($"{preset.Label} ({CatalogueChrome.ToolCount(count)})");
            var entry = new DockPanel();
            var total = CatalogueChrome.Text(this, count.ToString(System.Globalization.CultureInfo.InvariantCulture), "Caption");
            total.FontWeight = FontWeights.SemiBold;
            total.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(total, Dock.Right);
            entry.Children.Add(total);
            var label = new StackPanel();
            var title = CatalogueChrome.Text(this, preset.Label, "Caption");
            title.FontWeight = FontWeights.SemiBold;
            label.Children.Add(title);
            label.Children.Add(CatalogueChrome.Text(this, preset.Sets is null ? "Every built-in set" :
                string.Join(", ", _catalogue.Sets.Where(set => set.Name != _catalogue.AlwaysOn && names.Contains(set.Name)).Select(set => set.Label)), "Caption"));
            entry.Children.Add(label);
            _comparison[index] = Card(entry, new Thickness(8, 4, 8, 4));
            comparison.Children.Add(_comparison[index]);
        }
        _preset.SelectionChanged += (_, _) =>
        {
            if (_syncing || _preset.SelectedIndex < 0 || _preset.SelectedIndex == _comparison.Length) return;
            _selected = PresetSets(_preset.SelectedIndex);
            UpdateSelection();
        };
        UpdateSelection();
        Loaded += (_, _) => _preset.Focus();

        void AddDock(FrameworkElement element, Dock edge)
        {
            DockPanel.SetDock(element, edge);
            layout.Children.Add(element);
        }
    }

    private Border SetCard(DiscoveryCatalogue.Toolset set)
    {
        var card = new DockPanel { MinHeight = 44 };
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
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = CatalogueChrome.Text(this, set.Label);
        title.FontWeight = FontWeights.SemiBold;
        labels.Children.Add(title);
        var status = set.Name == _catalogue.AlwaysOn ? " · Always on" : _environment.Contains(set.Name) ? "" : " · Deployment off";
        labels.Children.Add(CatalogueChrome.Text(this, CatalogueChrome.ToolCount(set.Tools.Length) + status, "Caption"));
        card.Children.Add(labels);
        var border = Card(card, new Thickness(8, 4, 8, 4));
        border.Margin = new Thickness(0, 0, 8, 8);
        return border;
    }

    private Border Card(UIElement child, Thickness padding) => new() { Style = (Style)FindResource("Card"), Child = child, Padding = padding };

    private HashSet<string> PresetSets(int index) => new(ToolsetSettingsStore.Presets[index].Sets ?? _all, StringComparer.Ordinal);

    private void UpdateSelection()
    {
        _syncing = true;
        var matching = _comparison.Length;
        for (var index = 0; index < _comparison.Length; index++)
        {
            var matches = _selected.SetEquals(PresetSets(index));
            if (matches) matching = index;
            _comparison[index].SetResourceReference(Border.BackgroundProperty, matches ? "SelectedTint" : "Raised");
        }
        if (matching == _comparison.Length && _preset.Items.Count == _comparison.Length)
            _preset.Items.Add("Custom");
        else if (matching != _comparison.Length && _preset.Items.Count > _comparison.Length)
            _preset.Items.RemoveAt(_comparison.Length);
        _preset.SelectedIndex = matching;
        foreach (var (name, toggle) in _switches)
        {
            toggle.IsChecked = _selected.Contains(name);
            toggle.Content = toggle.IsChecked == true ? "On" : "Off";
        }
        var baseline = _catalogue.CountTools(_all, _all);
        var effective = _catalogue.CountTools(_selected, _environment);
        _count.Text = $"{baseline} → {effective}   ({baseline - effective} fewer)";
        _syncing = false;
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
