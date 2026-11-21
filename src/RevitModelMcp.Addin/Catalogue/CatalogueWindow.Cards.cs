using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using RevitModelMcp.Activity;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using MenuItem = System.Windows.Controls.MenuItem;
using Grid = System.Windows.Controls.Grid;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

public partial class CatalogueWindow
{
    private readonly ToolsetSettingsStore _toolsetSettings = new(ToolsetSettingsStore.DefaultPath);
    private HashSet<string> _enabledSets = new(StringComparer.Ordinal);
    private int _packColumns = 2;

    private void InitializeCatalogue()
    {
        PageGlyph.Content = CatalogueChrome.Briefcase(32);
        CatalogueFooter.Content = CatalogueChrome.Footer(this);
        BuiltInHeading.Content = CatalogueChrome.Section(this, "Built-in sets", "Already installed");
        SizeChanged += (_, args) =>
        {
            BuiltInSets.Columns = args.NewSize.Width < 680 ? 2 : 3;
            var columns = args.NewSize.Width < 680 ? 1 : 2;
            if (columns == _packColumns) return;
            _packColumns = columns;
            LayoutPacks();
        };
        try
        {
            var catalogue = DiscoveryCatalogue.Load();
            _enabledSets = new HashSet<string>(_toolsetSettings.Load(out var diagnostic), StringComparer.Ordinal);
            foreach (var set in catalogue.Sets) BuiltInSets.Children.Add(BuildSetCard(catalogue, set));
            UpdateDiscovery(catalogue);
            if (diagnostic is not null) SetNotice(diagnostic, true);
        }
        catch (Exception exception) { SetNotice("Built-in sets could not be loaded. " + exception.Message, true); }
    }

    private void UpdateDiscovery(DiscoveryCatalogue catalogue)
    {
        var all = catalogue.ResolveEnvironment(null);
        var baseline = catalogue.CountTools(all, all);
        try
        {
            var environment = catalogue.ResolveEnvironment(Environment.GetEnvironmentVariable("REVIT_MCP_TOOLSETS"));
            var effective = catalogue.CountTools(_enabledSets, environment);
            DiscoveryCount.Text = $"{baseline} → {effective}";
            DiscoveryCount.ToolTip = "Calculated from the Revit selection and this process's environment. Your AI app can use a different environment.";
            DiscoveryDelta.Content = CatalogueChrome.Badge(CatalogueChrome.Text(this, $"{baseline - effective} fewer", "Caption"));
        }
        catch (InvalidOperationException exception)
        {
            DiscoveryCount.Text = "";
            DiscoveryDelta.Content = null;
            SetNotice(exception.Message, true);
        }
    }

    private Border BuildSetCard(DiscoveryCatalogue catalogue, DiscoveryCatalogue.Toolset set)
    {
        var title = CatalogueChrome.Text(this, set.Label);
        title.FontWeight = FontWeights.SemiBold;
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(title);
        label.Children.Add(CatalogueChrome.Text(this, CatalogueChrome.ToolCount(set.Tools.Length), "Caption"));
        var dock = new DockPanel();
        FrameworkElement state;
        if (set.Name == catalogue.AlwaysOn)
            state = CatalogueChrome.Badge(CatalogueChrome.Text(this, "Always on", "Caption"));
        else
        {
            var toggle = new ToggleButton { IsChecked = _enabledSets.Contains(set.Name), Style = (Style)FindResource("HouseSwitch") };
            toggle.Content = toggle.IsChecked == true ? "On" : "Off";
            Identify(toggle, $"MyTools.Set.{set.Name}", set.Label);
            toggle.Click += (_, _) =>
            {
                var previous = _enabledSets.Contains(set.Name);
                var requested = toggle.IsChecked == true;
                toggle.IsEnabled = false;
                try
                {
                    _toolsetSettings.Save(requested ? _enabledSets.Append(set.Name) : _enabledSets.Where(name => name != set.Name));
                    if (requested) _enabledSets.Add(set.Name);
                    else _enabledSets.Remove(set.Name);
                    toggle.Content = requested ? "On" : "Off";
                    SetNotice("Selection saved. Refresh tools in your AI app if it still shows the previous list.");
                    UpdateDiscovery(catalogue);
                }
                catch (Exception exception)
                {
                    toggle.IsChecked = previous;
                    SetNotice($"Could not save {set.Label}. Select the switch again to retry. {exception.Message}", true);
                }
                finally { toggle.IsEnabled = true; }
            };
            state = toggle;
        }
        state.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(state, Dock.Right); dock.Children.Add(state); dock.Children.Add(label);
        return new Border { Style = (Style)FindResource("SetCard"), Child = dock, Margin = new Thickness(0, 0, 8, 8) };
    }

    private static bool Matches(ToolRow row, string query) =>
        row.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || row.Label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
        row.Description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
        (row.Tool?.Pack?.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
        (row.Tool?.Pack?.Publisher.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0;

    private void RenderPacks(IReadOnlyList<ToolRow> filtered, string? focus)
    {
        var total = _rows.Select(row => row.Tool?.Pack).OfType<PackManifest>().Distinct().Count();
        PacksHeading.Content = CatalogueChrome.Section(this, total == 0 ? "Installed packs" : $"Installed packs {total}");
        ((FrameworkElement)PacksHeading.Content).Margin = new Thickness(0);
        EmptyState.Visibility = total == 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        PackCards.Children.Clear();
        foreach (var pack in filtered.Where(row => row.Tool?.Pack is not null).GroupBy(row => row.Tool!.Pack!)
                     .OrderBy(group => group.Key.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(group => group.Key.Version, StringComparer.Ordinal))
        {
            var rows = pack.ToArray();
            var manifest = pack.Key;
            var body = new StackPanel();
            var members = _rows.Where(row => row.Tool?.Pack == manifest).ToArray();
            var heading = PackReviewWindow.PackHeading(this, manifest, $"{manifest.Publisher} · {CatalogueChrome.ToolCount(members.Length)}");
            var details = Button(manifest.Name, () => new PackReviewWindow(manifest, members.Select(row => ToolShare.From(row.Tool!, row.Presentation)).ToArray()) { Owner = this }.ShowDialog(), style: "HouseLinkButton");
            details.Content = heading;
            details.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            details.ToolTip = $"{manifest.Name} {manifest.Version}\n{manifest.Publisher}";
            Identify(details, $"Pack.{manifest.Id}.Details", manifest.Name);
            Button overflow = null!;
            overflow = Button("⋯", () => OpenPackMenu(manifest, members, overflow), $"Pack.{manifest.Id}.Menu", "IconButton");
            Identify(overflow, $"Pack.{manifest.Id}.Menu", "Actions for " + manifest.Name);
            overflow.ToolTip = "Pack actions";
            overflow.VerticalAlignment = VerticalAlignment.Center;
            overflow.Margin = new Thickness(4, 0, 0, 0);
            var header = new DockPanel();
            DockPanel.SetDock(overflow, Dock.Right);
            header.Children.Add(overflow);
            header.Children.Add(details);
            body.Children.Add(new Border { Padding = new Thickness(12, 8, 4, 8), Child = header });
            foreach (var row in rows) body.Children.Add(BuildPackTool(row, focus == row.Name));
            PackCards.Children.Add(new Border { Style = (Style)FindResource("Card"), Padding = new Thickness(0), Child = body, Margin = new Thickness(0, 0, 8, 8), VerticalAlignment = VerticalAlignment.Top });
        }
        PackCards.Margin = new Thickness(0, 0, -8, -8);
        OwnHeading.Visibility = _rows.Count == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        OwnLabel.Visibility = _rows.Any(row => row.Tool?.Pack is null) ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        LayoutPacks();
    }

    private void OpenPackMenu(PackManifest manifest, IReadOnlyList<ToolRow> members, FrameworkElement target)
    {
        var menu = CreateMenu(target);
        var refusal = EditRefusal("delete-tool");
        var remove = new MenuItem { Header = "Remove…", IsEnabled = refusal is null, ToolTip = refusal };
        Identify(remove, "Pack.Menu.Remove", "Remove pack");
        remove.SetResourceReference(MenuItem.ForegroundProperty, "Error");
        ToolTipService.SetShowOnDisabled(remove, true);
        remove.Click += (_, _) => Execute(() =>
        {
            var names = string.Join("\n", members.Select(row => $"{row.Label} ({row.Name})"));
            DeleteTools(members, $"Remove {manifest.Name}?",
                $"This deletes the following saved tools and all their revisions. Deletion cannot be undone.\n\n{names}", "Remove pack");
        });
        menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    private void LayoutPacks()
    {
        PackCards.ColumnDefinitions.Clear();
        PackCards.RowDefinitions.Clear();
        for (var column = 0; column < _packColumns; column++) PackCards.ColumnDefinitions.Add(new ColumnDefinition());
        for (var index = 0; index < PackCards.Children.Count; index++)
        {
            if (index % _packColumns == 0) PackCards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(PackCards.Children[index], index / _packColumns);
            Grid.SetColumn(PackCards.Children[index], index % _packColumns);
        }
    }

    private Border BuildPackTool(ToolRow row, bool focus)
    {
        var line = new DockPanel { MinHeight = 40 };
        Button menu = null!;
        menu = Button("⋯", () => OpenMenu(row, menu), $"Tool.{row.Name}.Menu", "IconButton");
        Identify(menu, $"Tool.{row.Name}.Menu", "Actions for " + row.Label);
        DockPanel.SetDock(menu, Dock.Right); line.Children.Add(menu);
        var ribbon = RibbonSwitch(row);
        ribbon.Margin = new Thickness(8, 0, 4, 0);
        DockPanel.SetDock(ribbon, Dock.Right); line.Children.Add(ribbon);
        var run = Button(row.Label, () => LaunchTool(row.Name), $"Tool.{row.Name}", "HouseLinkButton");
        var label = CatalogueChrome.Name(this, row.Label);
        label.TextDecorations = TextDecorations.Underline;
        run.Content = label;
        run.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var error = BuildError(row);
        var refusal = RunRefusal() ?? (error is null ? null : $"{BuildRefusal}. {error}");
        run.IsEnabled = refusal is null;
        ToolTipService.SetShowOnDisabled(run, true);
        if (focus) run.Loaded += (_, _) => run.Focus();
        line.Children.Add(run);
        line.PreviewKeyDown += (_, args) => RowKeyDown(row, menu, args);
        var content = new StackPanel();
        content.Children.Add(line);
        if (error is not null)
        {
            var heading = CatalogueChrome.Text(this, BuildRefusal, "Caption");
            heading.FontWeight = FontWeights.SemiBold;
            heading.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            content.Children.Add(heading);
            var diagnostic = CatalogueChrome.Name(this, error, "Caption");
            diagnostic.Margin = new Thickness(0, 0, 0, 8);
            content.Children.Add(diagnostic);
        }
        var border = new Border { Child = content, Padding = new Thickness(12, 0, 4, 0), BorderThickness = new Thickness(0, 1, 0, 0) };
        border.SetResourceReference(Border.BorderBrushProperty, "Border");
        return border;
    }

    private ToggleButton RibbonSwitch(ToolRow row, bool compact = false)
    {
        var onRibbon = _slots.Contains(row.Name);
        var refusal = EditRefusal() ?? (row.Tool is null ? row.Reason : !onRibbon && _slots.Count >= ToolRibbonSlots.Capacity ? "The ribbon holds 24 tools. Take one off first." : null);
        var toggle = new ToggleButton
        {
            Style = (Style)FindResource("HouseSwitch"), IsChecked = onRibbon, Content = compact ? null : "On ribbon",
            IsEnabled = refusal is null, ToolTip = refusal ?? "Show on the ribbon", VerticalAlignment = VerticalAlignment.Center
        };
        Identify(toggle, $"Tool.{row.Name}.Ribbon", "On ribbon: " + row.Label);
        ToolTipService.SetShowOnDisabled(toggle, true);
        toggle.Click += (_, _) =>
        {
            SetNotice();
            try
            {
                var on = toggle.IsChecked == true;
                var order = _rows.Where(candidate => candidate.Tool is not null).Select(candidate => candidate.Presentation.Order).DefaultIfEmpty(-1).Max() + 1;
                Change(row, presentation => presentation with { Hidden = !on, Order = on ? order : presentation.Order });
            }
            catch (Exception exception)
            {
                Refresh();
                SetNotice("The ribbon setting could not be saved. Select the switch again to retry. " + exception.Message, true);
            }
        };
        return toggle;
    }

    private void ExportPack()
    {
        var packs = _rows.Select(row => row.Tool?.Pack).OfType<PackManifest>().Distinct().OrderBy(pack => pack.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var export = PackExportWindow.Prompt(this, packs);
        if (export is null) return;
        SetNotice(ToolShareDialogs.Export(_application, this, pack: export.Manifest, selection: export.Selection));
    }
}
