using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using Grid = System.Windows.Controls.Grid;
using MenuItem = System.Windows.Controls.MenuItem;
using TextElement = System.Windows.Documents.TextElement;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

public partial class CatalogueWindow
{
    private const double WideWidth = 760;
    private readonly Dictionary<string, string?> _shownErrors = new(StringComparer.Ordinal);
    private bool _wide = true;

    private void InitializeCatalogue()
    {
        PageGlyph.Content = CatalogueChrome.Logo(32);
        CatalogueFooter.Content = CatalogueChrome.Footer(this);
        BuildHeadings();
        SizeChanged += (_, _) =>
        {
            if (_wide == ActualWidth >= WideWidth) return;
            _wide = !_wide;
            BuildHeadings();
            Render();
        };
    }

    private static bool Matches(ToolRow row, string query) =>
        Contains(row.Name, query) || Contains(row.Label, query) || Contains(row.Description, query) ||
        row.Pack is { } pack && (Contains(pack.Name, query) || Contains(pack.Publisher, query));

    private static bool Contains(string text, string query) => text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

    private List<CatalogueEntry> BuildEntries(string query)
    {
        var entries = new List<CatalogueEntry>();
        void AddRows(IEnumerable<ToolRow> rows)
        {
            foreach (var row in rows) entries.Add(new CatalogueEntry("Tool." + row.Name, () => BuildRow(row), IsRow: true));
        }

        var own = _rows.Where(row => row.Pack is null).ToArray();
        var shownOwn = own.Where(row => Matches(row, query)).ToArray();
        if (query.Length == 0 || shownOwn.Length != 0)
        {
            entries.Add(new CatalogueEntry("Section.Own", () => BuildOwnHeader(own.Length)));
            if (own.Length == 0) entries.Add(new CatalogueEntry("Section.Own.Empty", BuildOwnEmpty));
            AddRows(shownOwn);
        }
        var rowsByPack = _rows.Where(row => row.Pack is not null).ToLookup(row => row.Pack!.Id, StringComparer.Ordinal);
        foreach (var pack in _packs.OrderBy(pack => pack.Exchange.Pack.Name, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(pack => pack.Exchange.Pack.Id, StringComparer.Ordinal))
        {
            var manifest = pack.Exchange.Pack;
            var rows = rowsByPack[manifest.Id].ToArray();
            var shown = rows.Where(row => Matches(row, query)).ToArray();
            if (shown.Length == 0 && !Contains(manifest.Name, query) && !Contains(manifest.Publisher, query)) continue;
            entries.Add(new CatalogueEntry("Section." + manifest.Id, () => BuildPackHeader(pack, rows)));
            AddRows(shown);
        }
        return entries;
    }

    /// <summary>Redraws only the rows whose shown build result differs.</summary>
    private void ShowBuildResult((string Revision, string TransactionMode, int RevitYear) key, string? error)
    {
        foreach (var row in _rows)
            if (row.Pack is not null && BuildKey(row) == key && _shownErrors.TryGetValue(row.Name, out var shown) && shown != error)
                ToolList.Rebuild("Tool." + row.Name);
    }

    private FrameworkElement BuildOwnHeader(int count)
    {
        var heading = CatalogueChrome.Text(this, "Made by you", "SectionHeading");
        heading.VerticalAlignment = VerticalAlignment.Center;
        var caption = CatalogueChrome.Text(this, CatalogueChrome.ToolCount(count), "Caption");
        caption.VerticalAlignment = VerticalAlignment.Center;
        caption.Margin = new Thickness(8, 0, 0, 0);
        var overflow = MenuButton("MyTools.OwnMenu", "Actions for your tools", OpenOwnMenu);
        DockPanel.SetDock(overflow, Dock.Right);
        var header = new DockPanel { Children = { overflow, new StackPanel { Orientation = Orientation.Horizontal, Children = { heading, caption } } } };
        return Line(header, new Thickness(0, 8, 0, 4));
    }

    private FrameworkElement BuildOwnEmpty()
    {
        var hint = CatalogueChrome.Text(this, "No tools yet. Ask your AI app to save a tool, or use the ⋯ menu to import one.", "Caption");
        hint.Margin = new Thickness(8, 8, 0, 12);
        return hint;
    }

    private FrameworkElement BuildPackHeader(PackCatalogEntry pack, ToolRow[] rows)
    {
        var manifest = pack.Exchange.Pack;
        var details = Button(manifest.Name, () =>
        {
            var review = new PackReview("details", "details", pack.Members, [], false, [], 0,
                new PackIdentity(manifest.Id, manifest.Version, pack.Exchange.Fingerprint), manifest);
            new PackReviewWindow(review, manifest.Name) { Owner = this }.ShowDialog();
        }, $"Pack.{manifest.Id}.Details", "HouseLinkButton");
        details.Content = PackReviewWindow.PackHeading(this, manifest);
        details.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        details.ToolTip = $"{manifest.Name} {manifest.Version}\n{manifest.Publisher}";
        var overflow = MenuButton($"Pack.{manifest.Id}.Menu", "Actions for " + manifest.Name, target => OpenPackMenu(manifest, rows, target));
        var header = new DockPanel();
        DockPanel.SetDock(overflow, Dock.Right);
        header.Children.Add(overflow);
        if (rows.Length != 0)
        {
            var ribbon = PackRibbonSwitch(manifest, rows);
            DockPanel.SetDock(ribbon, Dock.Right);
            header.Children.Add(ribbon);
        }
        header.Children.Add(details);
        return Line(header, new Thickness(0, 16, 0, 4));
    }

    private static Border Line(UIElement content, Thickness margin)
    {
        var line = new Border { Child = content, Margin = margin, Padding = new Thickness(0, 0, 0, 4), BorderThickness = new Thickness(0, 0, 0, 1) };
        line.SetResourceReference(Border.BorderBrushProperty, "Border");
        return line;
    }

    private Button MenuButton(string id, string name, Action<FrameworkElement> open)
    {
        Button menu = null!;
        menu = Button("⋯", () => open(menu), id, "IconButton");
        AutomationProperties.SetName(menu, name);
        menu.VerticalAlignment = VerticalAlignment.Center;
        menu.HorizontalAlignment = HorizontalAlignment.Right;
        return menu;
    }

    private MenuItem AddItem(ContextMenu menu, string label, string id, Action action, string? refusal = null, bool enabled = true)
    {
        var item = new MenuItem { Header = label.Replace("_", "__"), IsEnabled = enabled && refusal is null, ToolTip = refusal };
        Identify(item, id, label);
        item.Click += (_, _) => Execute(action);
        menu.Items.Add(item);
        return item;
    }

    private void OpenOwnMenu(FrameworkElement target)
    {
        var menu = CreateMenu(target);
        AddItem(menu, "Import tools…", "MyTools.ImportTools", ImportTools, _importToolsRefusal);
        AddItem(menu, "Export as pack…", "MyTools.Export", ExportPack, _exportRefusal, _rows.Any(row => row.Tool is not null) || _packs.Count != 0);
        menu.IsOpen = true;
    }

    private void OpenPackMenu(PackManifest manifest, ToolRow[] rows, FrameworkElement target)
    {
        var menu = CreateMenu(target);
        if (rows.Length != 0)
        {
            var compact = rows.Any(row => row.Presentation.CompactRibbon);
            AddItem(menu, "Small ribbon buttons", "Pack.Menu.SmallButtons", () => SetPackButtonSize(manifest, rows, compact: true), _editRefusal).IsChecked = compact;
            AddItem(menu, "Large ribbon buttons", "Pack.Menu.LargeButtons", () => SetPackButtonSize(manifest, rows, compact: false), _editRefusal).IsChecked = !compact;
            menu.Items.Add(new Separator());
        }
        AddItem(menu, "Export installed version…", "Pack.Menu.Export",
            () => SetNotice(ToolShareDialogs.ExportInstalledPack(_application, this, manifest.Id)), _exportRefusal);
        AddItem(menu, "Remove…", "Pack.Menu.Remove", () =>
        {
            var result = PackCatalogueActions.Remove(_application, this, manifest);
            if (result is null) return;
            Refresh();
            SetNotice(result);
        }, _deleteRefusal).SetResourceReference(MenuItem.ForegroundProperty, "Error");
        menu.IsOpen = true;
    }

    /// <summary>One set of columns for the headings and every row: icon, name, description, group, switch, run, menu.</summary>
    private Grid Columns()
    {
        var grid = new Grid();
        foreach (var width in new[] { new GridLength(36), new GridLength(1, GridUnitType.Star), _wide ? new GridLength(1.3, GridUnitType.Star) : new GridLength(0),
                     new GridLength(144), new GridLength(76), new GridLength(72), new GridLength(32) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        return grid;
    }

    private static void Place(Grid grid, UIElement element, int column)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private void BuildHeadings()
    {
        ColumnHeadings.Children.Clear();
        var headings = Columns();
        foreach (var (text, column) in new[] { ("Tool", 1), ("Group on ribbon", 3), ("On ribbon", 4) })
        {
            var heading = CatalogueChrome.Text(this, text, "Caption");
            heading.TextWrapping = TextWrapping.NoWrap;
            Place(headings, heading, column);
        }
        ColumnHeadings.Children.Add(headings);
    }

    private FrameworkElement BuildRow(ToolRow row)
    {
        var expanded = _expanded == row.Name;
        var line = Columns();
        line.MinHeight = 40;
        if (row.Tool is not null)
        {
            var icon = new Image
            {
                Width = 20,
                Height = 20,
                Source = ToolIcons.Load(row.Presentation, 32, toolName: row.Name),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            Place(line, icon, 0);
        }
        var label = CatalogueChrome.Name(this, row.Label);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.FontWeight = FontWeights.SemiBold;
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextHeading");
        Place(line, label, 1);
        if (_wide)
        {
            var description = CatalogueChrome.Name(this, row.Description);
            description.VerticalAlignment = VerticalAlignment.Center;
            description.Margin = new Thickness(8, 0, 8, 0);
            description.SetResourceReference(TextBlock.ForegroundProperty, row.Tool is null ? "Warning" : "Muted");
            Place(line, description, 2);
        }
        if (row.Pack is null && row.Tool is not null) Place(line, GroupButton(row), 3);
        Place(line, RibbonSwitch(row), 4);

        var error = BuildError(row);
        _shownErrors[row.Name] = error;
        var refusal = row.Tool is null ? row.Reason : _runRefusal ?? (error is null ? null : $"{BuildRefusal}. {error}");
        var run = Button("Run", () => LaunchTool(row.Name), $"Tool.{row.Name}.Run");
        AutomationProperties.SetName(run, "Run " + row.Label);
        run.MinHeight = 28;
        run.VerticalAlignment = VerticalAlignment.Center;
        run.HorizontalAlignment = HorizontalAlignment.Left;
        run.IsEnabled = refusal is null;
        run.ToolTip = refusal;
        ToolTipService.SetShowOnDisabled(run, true);
        Place(line, run, 5);
        var menu = MenuButton($"Tool.{row.Name}.Menu", "Actions for " + row.Label, target => OpenMenu(row, target));
        Place(line, menu, 6);

        var body = new StackPanel();
        body.Children.Add(line);
        if (error is not null)
        {
            var heading = CatalogueChrome.Text(this, BuildRefusal, "Caption");
            heading.FontWeight = FontWeights.SemiBold;
            heading.Margin = new Thickness(36, 0, 0, 0);
            heading.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            body.Children.Add(heading);
            var diagnostic = CatalogueChrome.Name(this, error, "Caption");
            diagnostic.Margin = new Thickness(36, 0, 0, 8);
            body.Children.Add(diagnostic);
        }
        if (expanded) body.Children.Add(BuildDetails(row));
        var rail = new Border { Style = (Style)FindResource("RowHover"), Child = body, Padding = new Thickness(0, 0, 0, expanded ? 8 : 0) };
        if (expanded) rail.SetResourceReference(Border.BackgroundProperty, "Elevated");

        var control = new CatalogueRow { Content = rail, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 1, 4, 1) };
        control.SetResourceReference(FocusVisualStyleProperty, "KitFocus");
        Identify(control, "Tool." + row.Name, row.Description.Length == 0 ? row.Label : $"{row.Label}. {row.Description}");
        AutomationProperties.SetHelpText(control, "Press Enter to run this tool.");
        control.PreviewKeyDown += (_, args) => RowKeyDown(row, control, menu, args);
        control.MouseRightButtonUp += (_, args) => { OpenMenu(row, menu); args.Handled = true; };
        return control;
    }

    private StackPanel BuildDetails(ToolRow row)
    {
        var details = new StackPanel { Margin = new Thickness(36, 4, 16, 4) };
        details.Children.Add(Text(row.Description));
        if (row.Tool is not { } tool) return details;
        foreach (var field in new ToolParameterForm(tool.Parameters).Fields)
        {
            var parameter = Text("");
            parameter.Inlines.Add(new Run(field.Label));
            var descriptionSuffix = string.IsNullOrWhiteSpace(field.Description) ? "" : " · " + field.Description;
            var requirement = new Run($" {(field.Required ? "required" : "optional")}{descriptionSuffix}");
            requirement.SetResourceReference(TextElement.ForegroundProperty, "Muted");
            parameter.Inlines.Add(requirement);
            details.Children.Add(parameter);
        }
        var saved = DateTimeOffset.TryParse(tool.Created, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? "Saved " + time.LocalDateTime.ToString("dd MMM yyyy", CultureInfo.GetCultureInfo("en")) : "";
        var mode = tool.Mode == "read" ? "Read only" : "Changes the model";
        var meta = Text(saved.Length == 0 ? mode : $"{mode} · {saved}", true);
        if (row.Presentation.TransactionMode == "group") meta.Text += " · Manages its own transactions";
        meta.FontSize = 11.5;
        meta.Margin = new Thickness(0, 8, 0, 8);
        details.Children.Add(meta);
        var code = Button("View code", () =>
        {
            if (ConsentSession.Refusal("get-tool", true) is string refusal) throw new InvalidOperationException(refusal);
            new ToolCodeWindow(tool, row.Label) { Owner = this }.ShowDialog();
        }, $"Tool.{row.Name}.ViewCode");
        code.HorizontalAlignment = HorizontalAlignment.Left;
        code.IsEnabled = _exportRefusal is null;
        code.ToolTip = _exportRefusal;
        ToolTipService.SetShowOnDisabled(code, true);
        details.Children.Add(code);
        return details;
    }

    private Button GroupButton(ToolRow row)
    {
        var place = _plan.PlaceOf(row.Name) ?? _plan.AssignedPlaceOf(row.Name);
        var text = place?.Label ?? (row.Presentation.Hidden ? "Not set" : "No free place");
        var label = CatalogueChrome.Name(this, text);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.SetResourceReference(TextBlock.ForegroundProperty, _plan.PlaceOf(row.Name) is null ? "Muted" : "Text");
        var chevron = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("Icon.ChevronDown"),
            Style = (Style)FindResource("KitGlyph"),
            Width = 8,
            Height = 8,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        chevron.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Muted");
        DockPanel.SetDock(chevron, Dock.Right);
        Button button = null!;
        button = Button(text, () => OpenGroupMenu(row, button), $"Tool.{row.Name}.Group");
        AutomationProperties.SetName(button, $"Group on ribbon for {row.Label}: {text}");
        button.Content = new DockPanel { Children = { chevron, label } };
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.MinHeight = 28;
        button.Padding = new Thickness(8, 2, 8, 2);
        button.Margin = new Thickness(0, 0, 12, 0);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.IsEnabled = _layoutRefusal is null;
        button.ToolTip = _layoutRefusal;
        ToolTipService.SetShowOnDisabled(button, true);
        return button;
    }

    private void OpenGroupMenu(ToolRow row, FrameworkElement target)
    {
        var menu = CreateMenu(target);
        var draft = CreateDraft();
        var current = draft.PlaceOf(row.Name);
        for (var index = 0; index < draft.Places.Count; index++)
        {
            var destination = index;
            var place = draft.Places[index];
            var full = index != current && !draft.IsHidden(row.Name) && draft.Room(index) <= 0;
            var item = AddItem(menu, $"{place.Label}  {draft.Count(index)} / {place.Capacity}", "Tool.Group." + index,
                () => { if (destination != current) ChangeLayout(row.Name, edited => edited.MoveTo([row.Name], destination)); },
                full ? $"{place.Label} is full." : null);
            item.IsChecked = index == current;
        }
        menu.Items.Add(new Separator());
        AddItem(menu, "New group…", "Tool.Group.New", () =>
        {
            if (RibbonLayoutPrompts.Group(this, "New group", "", RibbonPlaceKind.Menu, label => draft.LabelRefusal(label)) is not { } created) return;
            ChangeLayout(row.Name, edited => edited.MoveTo([row.Name], edited.AddGroup(created.Label, created.Kind)));
        }, draft.Places.Count > RibbonPlan.MaxGroups ? RibbonPlan.GroupLimitText : null);
        menu.IsOpen = true;
    }

    private ToggleButton RibbonSwitch(ToolRow row)
    {
        var onRibbon = row.Tool is not null && !row.Presentation.Hidden;
        var refusal = _editRefusal ?? (row.Tool is null ? row.Reason :
            row.Pack is null && !onRibbon && !_plan.HasRoomFor(row.Name) ? RibbonPlan.FullText : null);
        var toggle = new ToggleButton
        {
            Style = (Style)FindResource("HouseSwitch"),
            IsChecked = onRibbon,
            IsEnabled = refusal is null,
            ToolTip = refusal ?? "Show on the ribbon",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        Identify(toggle, $"Tool.{row.Name}.Ribbon", "On ribbon: " + row.Label);
        ToolTipService.SetShowOnDisabled(toggle, true);
        toggle.Click += (_, _) =>
        {
            SetNotice();
            try
            {
                var on = toggle.IsChecked == true;
                var expected = _plan.AssignedPlaceOf(row.Name)?.Label;
                var order = _rows.Where(candidate => candidate.Tool is not null).Select(candidate => candidate.Presentation.Order).DefaultIfEmpty(-1).Max() + 1;
                Change(row, presentation => presentation with { Hidden = !on, Order = on && row.Pack is null ? order : presentation.Order });
                if (on && expected is not null && _plan.PlaceOf(row.Name) is { } place && place.Label != expected)
                    SetNotice($"{expected} is full, so {row.Label} is in {place.Label}.");
            }
            catch (Exception exception)
            {
                Refresh();
                SetNotice("The ribbon setting could not be saved. Select the switch again to retry. " + exception.Message, true);
            }
        };
        return toggle;
    }

    private CheckBox PackRibbonSwitch(PackManifest manifest, ToolRow[] rows)
    {
        var visible = rows.Count(row => !row.Presentation.Hidden);
        var toggle = new CheckBox
        {
            IsChecked = visible == rows.Length ? true : visible == 0 ? false : null,
            Content = CatalogueChrome.Text(this, "Show on ribbon", "Caption"),
            IsEnabled = _editRefusal is null,
            ToolTip = _editRefusal ?? "Show or hide all tools in this pack on the Revit ribbon",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 4, 0)
        };
        toggle.SetResourceReference(FocusVisualStyleProperty, "HouseFocus");
        Identify(toggle, $"Pack.{manifest.Id}.Ribbon", "Show on ribbon: " + manifest.Name);
        ToolTipService.SetShowOnDisabled(toggle, true);
        toggle.Click += (_, _) =>
        {
            SetNotice();
            try
            {
                using (MyTools.Store.AcquireStoreLock())
                {
                    EditGate();
                    // Recompute from the stored state: the captured value can be stale after a failed refresh.
                    var stored = rows.Select(row => (row.Name, Presentation: CurrentPresentation(row))).ToArray();
                    var hide = stored.All(tool => !tool.Presentation.Hidden);
                    foreach (var (name, current) in stored)
                        if (current.Hidden != hide) MyTools.Presentation.Save(name, current with { Hidden = hide });
                }
                MyToolsRibbon.Refresh();
                Refresh();
            }
            catch (Exception exception)
            {
                Refresh();
                SetNotice("The ribbon setting could not be saved. Select the switch again to retry. " + exception.Message, true);
            }
        };
        return toggle;
    }

    private void SetPackButtonSize(PackManifest manifest, ToolRow[] rows, bool compact)
    {
        try
        {
            using var storeLock = MyTools.Store.AcquireStoreLock();
            EditGate();
            var stored = rows.Select(row => (row.Name, Presentation: CurrentPresentation(row))).ToArray();
            if (stored.All(tool => tool.Presentation.CompactRibbon == compact)) return;
            foreach (var (name, current) in stored)
                if (current.CompactRibbon != compact) MyTools.Presentation.Save(name, current with { CompactRibbon = compact });
        }
        catch
        {
            // Some tools can already have the new size.
            Refresh();
            throw;
        }
        PackRibbon.RequestRefresh();
        Refresh();
        if (_rows.Any(row => row.Pack?.Id == manifest.Id && !row.Presentation.Hidden) && PackRibbon.LayoutPending(manifest.Id, compact))
            SetNotice("Layout applies on next Revit start.");
    }

    private void ExportPack()
    {
        var manifest = PackExportWindow.Prompt(this);
        if (manifest is null) return;
        SetNotice(ToolShareDialogs.Export(_application, this, pack: manifest));
    }
}
