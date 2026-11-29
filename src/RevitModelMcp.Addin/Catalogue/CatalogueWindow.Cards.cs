using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using RevitModelMcp.Activity;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Policy;
using Grid = System.Windows.Controls.Grid;
using MenuItem = System.Windows.Controls.MenuItem;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

public partial class CatalogueWindow
{
    private void InitializeCatalogue()
    {
        PageGlyph.Content = CatalogueChrome.Logo(32);
        CatalogueFooter.Content = CatalogueChrome.Footer(this);
    }

    private static bool Matches(ToolRow row, string query) =>
        row.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || row.Label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
        row.Description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
        (row.Pack?.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
        (row.Pack?.Publisher.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0;

    private void RenderPacks(IReadOnlyList<ToolRow> filtered, string? focus)
    {
        PackCards.Children.Clear();
        foreach (var pack in _packs.OrderBy(pack => pack.Exchange.Pack.Name, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(pack => pack.Exchange.Pack.Id, StringComparer.Ordinal))
        {
            var manifest = pack.Exchange.Pack;
            var rows = filtered.Where(row => row.Pack?.Id == manifest.Id).ToArray();
            var query = Search.Text.Trim();
            if (rows.Length == 0 && manifest.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                manifest.Publisher.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
            var body = new StackPanel();
            var heading = PackReviewWindow.PackHeading(this, manifest);
            var details = Button(manifest.Name, () =>
            {
                var review = new PackReview("details", "details", pack.Members, [], false, [], 0,
                    new PackIdentity(manifest.Id, manifest.Version, pack.Exchange.Fingerprint), manifest);
                new PackReviewWindow(review, manifest.Name) { Owner = this }.ShowDialog();
            }, style: "HouseLinkButton");
            details.Content = heading;
            details.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            details.ToolTip = $"{manifest.Name} {manifest.Version}\n{manifest.Publisher}";
            Identify(details, $"Pack.{manifest.Id}.Details", manifest.Name);
            Button overflow = null!;
            overflow = Button("⋯", () => OpenPackMenu(manifest, overflow), $"Pack.{manifest.Id}.Menu", "IconButton");
            Identify(overflow, $"Pack.{manifest.Id}.Menu", "Actions for " + manifest.Name);
            overflow.ToolTip = "Pack actions";
            overflow.VerticalAlignment = VerticalAlignment.Center;
            overflow.Margin = new Thickness(4, 0, 0, 0);
            var header = new DockPanel();
            DockPanel.SetDock(overflow, Dock.Right);
            header.Children.Add(overflow);
            var eligible = _rows.Where(row => row.Pack?.Id == manifest.Id && row.Tool is not null).ToArray();
            if (eligible.Length != 0)
            {
                var packRibbon = PackRibbonSwitch(manifest, eligible);
                DockPanel.SetDock(packRibbon, Dock.Right);
                header.Children.Add(packRibbon);
                var packLayout = PackLayoutSwitch(manifest, eligible);
                DockPanel.SetDock(packLayout, Dock.Right);
                header.Children.Add(packLayout);
            }
            header.Children.Add(details);
            body.Children.Add(new Border { Padding = new Thickness(12, 8, 4, 8), Child = header });
            foreach (var row in rows) body.Children.Add(BuildPackTool(row, focus == row.Name));
            var group = new Border { Child = body, BorderThickness = new Thickness(0, 0, 0, 1) };
            group.SetResourceReference(Border.BorderBrushProperty, "Border");
            PackCards.Children.Add(group);
        }
        EmptyState.Visibility = PackCards.Children.Count == 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
    }

    private void OpenPackMenu(PackManifest manifest, FrameworkElement target)
    {
        var menu = CreateMenu(target);
        var exportRefusal = ConsentSession.Refusal("get-tool", true);
        var export = new MenuItem { Header = "Export installed version…", IsEnabled = exportRefusal is null, ToolTip = exportRefusal };
        Identify(export, "Pack.Menu.Export", "Export installed version");
        ToolTipService.SetShowOnDisabled(export, true);
        export.Click += (_, _) => Execute(() => SetNotice(ToolShareDialogs.ExportInstalledPack(_application, this, manifest.Id)));
        menu.Items.Add(export);
        var refusal = EditRefusal("delete-tool");
        var remove = new MenuItem { Header = "Remove…", IsEnabled = refusal is null, ToolTip = refusal };
        Identify(remove, "Pack.Menu.Remove", "Remove pack");
        remove.SetResourceReference(MenuItem.ForegroundProperty, "Error");
        ToolTipService.SetShowOnDisabled(remove, true);
        remove.Click += (_, _) => Execute(() =>
        {
            var result = PackCatalogueActions.Remove(_application, this, manifest);
            if (result is null) return;
            Refresh();
            SetNotice(result);
        });
        menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    private Border BuildPackTool(ToolRow row, bool focus)
    {
        var line = new DockPanel { MinHeight = 40 };
        Button menu = null!;
        menu = Button("⋯", () => OpenMenu(row, menu), $"Tool.{row.Name}.Menu", "IconButton");
        Identify(menu, $"Tool.{row.Name}.Menu", "Actions for " + row.Label);
        DockPanel.SetDock(menu, Dock.Right); line.Children.Add(menu);
        var ribbon = RibbonSwitch(row, compact: true);
        ribbon.Margin = new Thickness(8, 0, 4, 0);
        DockPanel.SetDock(ribbon, Dock.Right); line.Children.Add(ribbon);
        var run = Button(row.Label, () => LaunchTool(row.Name), $"Tool.{row.Name}", "HouseLinkButton");
        var label = CatalogueChrome.Name(this, row.Label);
        label.FontWeight = FontWeights.SemiBold;
        var naming = new StackPanel { Children = { label, CatalogueChrome.Name(this, row.Description, "Caption") } };
        run.Content = naming;
        run.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var error = BuildError(row);
        var refusal = RunRefusal() ?? (error is null ? null : $"{BuildRefusal}. {error}");
        run.IsEnabled = refusal is null;
        run.ToolTip = refusal;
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

    private CheckBox PackRibbonSwitch(PackManifest manifest, ToolRow[] eligible)
    {
        var visible = eligible.Count(row => !row.Presentation.Hidden);
        var all = visible == eligible.Length;
        var refusal = EditRefusal();
        var toggle = new CheckBox
        {
            IsChecked = all ? true : visible == 0 ? false : null,
            Content = CatalogueChrome.Text(this, "Show on ribbon", "Caption"),
            IsEnabled = refusal is null,
            ToolTip = refusal ?? "Show or hide all tools in this pack on the Revit ribbon",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 4, 0)
        };
        toggle.SetResourceReference(FrameworkElement.FocusVisualStyleProperty, "HouseFocus");
        Identify(toggle, $"Pack.{manifest.Id}.Ribbon", "Show on ribbon: " + manifest.Name);
        ToolTipService.SetShowOnDisabled(toggle, true);
        toggle.Click += (_, _) =>
        {
            SetNotice();
            try
            {
                // Recompute from the stored state: the captured value can be stale after a failed refresh.
                var hide = eligible.All(row => !CurrentPresentation(row).Hidden);
                using (MyTools.Store.AcquireStoreLock())
                {
                    EditGate();
                    foreach (var row in eligible)
                    {
                        var current = CurrentPresentation(row);
                        if (current.Hidden != hide) MyTools.Presentation.Save(row.Name, current with { Hidden = hide });
                    }
                }
                MyToolsRibbon.Refresh(); Refresh();
            }
            catch (Exception exception)
            {
                Refresh();
                SetNotice("The ribbon setting could not be saved. Select the switch again to retry. " + exception.Message, true);
            }
        };
        return toggle;
    }

    private ComboBox PackLayoutSwitch(PackManifest manifest, ToolRow[] eligible)
    {
        var refusal = EditRefusal();
        var layout = new ComboBox
        {
            ItemsSource = new[] { "Large", "Compact" },
            SelectedIndex = eligible.Any(row => row.Presentation.CompactRibbon) ? 1 : 0,
            IsEnabled = refusal is null,
            ToolTip = refusal ?? "Ribbon button size for this pack",
            MinWidth = 84,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0)
        };
        Identify(layout, $"Pack.{manifest.Id}.Layout", "Ribbon layout: " + manifest.Name);
        ToolTipService.SetShowOnDisabled(layout, true);
        layout.SelectionChanged += (_, _) =>
        {
            var compact = layout.SelectedIndex == 1;
            if (eligible.All(row => CurrentPresentation(row).CompactRibbon == compact)) return;
            SetNotice();
            try
            {
                using (MyTools.Store.AcquireStoreLock())
                {
                    EditGate();
                    foreach (var row in eligible)
                    {
                        var current = CurrentPresentation(row);
                        if (current.CompactRibbon != compact) MyTools.Presentation.Save(row.Name, current with { CompactRibbon = compact });
                    }
                }
                PackRibbon.RequestRefresh(); Refresh();
                if (eligible.Any(row => !CurrentPresentation(row).Hidden) && PackRibbon.LayoutPending(manifest.Id, compact))
                    SetNotice("Layout applies on next Revit start.");
            }
            catch (Exception exception)
            {
                Refresh();
                SetNotice("The ribbon layout could not be saved. Select it again to retry. " + exception.Message, true);
            }
        };
        return layout;
    }

    private ToggleButton RibbonSwitch(ToolRow row, bool compact = false)
    {
        var onRibbon = row.Pack is not null ? !row.Presentation.Hidden : _slots.Contains(row.Name);
        var refusal = EditRefusal() ?? (row.Tool is null ? row.Reason : row.Pack is null && !onRibbon && _slots.Count >= ToolRibbonSlots.Capacity ? "The My tools menu holds 24 tools. Take one off first." : null);
        var toggle = new ToggleButton
        {
            Style = (Style)FindResource("HouseSwitch"),
            IsChecked = onRibbon,
            Content = compact ? null : "On ribbon",
            IsEnabled = refusal is null,
            ToolTip = refusal ?? "Show on the ribbon",
            VerticalAlignment = VerticalAlignment.Center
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
                Change(row, presentation => presentation with { Hidden = !on, Order = on && row.Pack is null ? order : presentation.Order });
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
        var manifest = PackExportWindow.Prompt(this);
        if (manifest is null) return;
        SetNotice(ToolShareDialogs.Export(_application, this, pack: manifest));
    }
}
