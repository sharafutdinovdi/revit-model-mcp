using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Autodesk.Revit.UI;
using RevitModelMcp.Activity;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Policy;
using RevitModelMcp.Ui.Kit;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Grid = System.Windows.Controls.Grid;
using MenuItem = System.Windows.Controls.MenuItem;
using Point = System.Windows.Point;
using TextBox = System.Windows.Controls.TextBox;
using TextElement = System.Windows.Documents.TextElement;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

public partial class CatalogueWindow : Window
{
    private readonly UIApplication _application;
    private readonly bool _hasActiveDocument;
    private IReadOnlyList<PackCatalogEntry> _packs = [];
    private IReadOnlyList<PackCatalogIndexEntry>? _catalog;
    private CatalogState _catalogState;
    private string? _catalogError;
    private string? _downloadingId;
    private enum CatalogState { Idle, Loading, Loaded, Failed }
    private List<ToolRow> _rows = [];
    private List<string> _slots = [];
    private string? _expanded;
    private readonly List<TextBlock> _descriptions = [];
    private readonly Dictionary<(string Revision, string Transaction), string?> _compileResults = new();
    private bool _checkingPackTools;
    private bool _closed;
    private const string BuildRefusal = "Does not build on this Revit version";
    private sealed record ToolRow(string Name, ToolDefinition? Tool, ToolPresentation Presentation, string? Reason = null, PackManifest? Pack = null)
    {
        internal string Label => Tool is null ? Name : Presentation.Label;
        internal string Description => Tool?.Description ?? Reason ?? "";
    }

    internal string? ToolToRun { get; private set; }
    internal PackRibbonBinding? ManagedToolToRun { get; private set; }

    internal CatalogueWindow(UIApplication application)
    {
        _application = application;
        _hasActiveDocument = application.ActiveUIDocument is not null;
        InitializeComponent();
        Icon = AppDialog.LoadAppIcon();
        Title = "My tools";
        HouseTheme.Attach(this);
        FontSize = 13;
        InitializeCatalogue();
        Loaded += (_, _) => Refresh();
        Closed += (_, _) => _closed = true;
        SizeChanged += (_, _) => UpdateDescriptionVisibility();
        PreviewKeyDown += WindowKeyDown;
    }

    private static void Identify(DependencyObject control, string id, string name)
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, name);
    }

    private void SetNotice(string text = "", bool error = false)
    {
        Notice.Text = text;
        NoticeBar.Visibility = text.Length == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        NoticeBar.SetResourceReference(Border.BackgroundProperty, error ? "ErrorBg" : "Raised");
        Notice.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Muted");
    }

    private void Execute(Action action)
    {
        SetNotice();
        try { action(); }
        catch (Exception exception) { SetNotice(exception.Message, true); }
    }

    private static string? EditRefusal(string? policy = null)
    {
        ActionCommandExecutor.ReadOnlyLock.Refresh();
        if (ActionCommandExecutor.ReadOnlyMode) return PolicyProvider.ReadOnlyMessage;
        return policy is null ? null : ConsentSession.Refusal(policy, true);
    }

    private static void EditGate(string? policy = null)
    {
        if (EditRefusal(policy) is string refusal) throw new InvalidOperationException(refusal);
    }

    private void Refresh()
    {
        try
        {
            if (CatalogTab.IsChecked == true && _catalogState == CatalogState.Idle) _ = LoadCatalogAsync();
            if (ConsentSession.Refusal("list-tools", true) is string refusal) throw new InvalidOperationException(refusal);
            var tools = MyTools.Store.List(out var invalid);
            _packs = new PackStore(MyTools.Store).Catalogue();
            var owners = _packs.SelectMany(pack => pack.Members.Where(member => member.Disposition == "managed")
                .Select(member => (member.FinalName, pack.Exchange.Pack))).ToDictionary(member => member.FinalName, member => member.Pack, StringComparer.Ordinal);
            var presentations = tools.ToDictionary(tool => tool.Name, tool => MyTools.Presentation.Get(tool.Name, ToolArguments.Title(tool.Parameters)));
            _slots = ToolRibbonSlots.Assign(presentations.Keys.Where(name => !owners.ContainsKey(name)), name => presentations[name]).ToList();
            _rows = _slots.Select(name => new ToolRow(name, tools.First(tool => tool.Name == name), presentations[name]))
                .Concat(tools.Where(tool => !_slots.Contains(tool.Name)).OrderBy(tool => presentations[tool.Name].Label, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(tool => tool.Name, StringComparer.Ordinal).Select(tool => new ToolRow(tool.Name, tool, presentations[tool.Name],
                        Pack: owners.TryGetValue(tool.Name, out var pack) ? pack : null)))
                .Concat(invalid.Select(tool => new ToolRow(tool.Name, null, MyTools.Presentation.Get(tool.Name, null), tool.Reason))).ToList();
            var importRefusal = PackCatalogueActions.InstallRefusal();
            ImportButton.IsEnabled = importRefusal is null;
            ImportButton.ToolTip = importRefusal;
            ToolTipService.SetShowOnDisabled(ImportButton, true);
            LooseImportButton.IsEnabled = EditRefusal("save-tool") is null;
            ExportButton.IsEnabled = (tools.Count != 0 || _packs.Count != 0) && ConsentSession.Refusal("get-tool", true) is null;
            ExportButton.ToolTip = ConsentSession.Refusal("get-tool", true);
            Render();
            _ = CheckPackToolsAsync();
        }
        catch (Exception exception) { SetNotice("Tools could not be loaded. " + exception.Message, true); }
    }

    private static (string Revision, string Transaction) BuildKey(ToolRow row) =>
        (row.Tool!.Revision, row.Presentation.TransactionMode);

    private string? BuildError(ToolRow row) =>
        row.Pack is not null && _compileResults.TryGetValue(BuildKey(row), out var error) ? error : null;

    private async Task CheckPackToolsAsync()
    {
        if (_checkingPackTools) return;
        _checkingPackTools = true;
        try
        {
            while (!_closed)
            {
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                if (_closed) break;
                var row = _rows.FirstOrDefault(candidate => candidate.Pack is not null && !_compileResults.ContainsKey(BuildKey(candidate)));
                if (row is null) break;
                var tool = row.Tool!;
                var action = new ActionJobContract
                {
                    Code = tool.Code,
                    ToolRevision = tool.Revision,
                    TransactionMode = row.Presentation.TransactionMode
                };
                var compilation = CodeExecution.Execute(_application, null, null, action, new ActionCommandExecutor.ActionFailures(),
                    "catalogue", null, compileOnly: true);
                var firstError = compilation.Diagnostics?.FirstOrDefault();
                _compileResults[BuildKey(row)] = firstError is null ? compilation.CodeError :
                    $"Line {firstError.Line}: {firstError.Id}: {firstError.Message}";
                if (compilation.CodeError is not null) Render();
            }
        }
        catch (Exception exception) { SetNotice("Tool compatibility could not be checked. " + exception.Message, true); }
        finally { _checkingPackTools = false; }
    }

    private TextBlock Text(string text, bool muted = false)
    {
        var label = CatalogueChrome.Text(this, text);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.SetResourceReference(TextBlock.ForegroundProperty, muted ? "Muted" : "Text");
        return label;
    }

    private Button Button(string text, Action action, string? id = null, string? style = null)
    {
        var button = new Button { Content = text };
        if (style is not null) button.Style = (Style)FindResource(style);
        if (id is not null) Identify(button, id, text);
        button.Click += (_, _) => Execute(action);
        return button;
    }

    private void Render(string? focus = null)
    {
        if (Rows is null) return;
        Rows.Children.Clear();
        _descriptions.Clear();
        var query = Search.Text.Trim();
        var filtered = _rows.Where(row => Matches(row, query)).ToList();
        var standalone = _rows.Count(row => row.Pack is null);
        PacksTab.Content = $"Packs ({_packs.Count})";
        SavedTab.Content = $"Saved ({standalone})";
        var saved = SavedTab.IsChecked == true;
        var catalog = CatalogTab.IsChecked == true;
        CatalogTab.Content = _catalog is null ? "Catalog" : $"Catalog ({_catalog.Count})";
        PackList.Visibility = saved || catalog ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        CatalogList.Visibility = catalog ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        Rows.Visibility = saved ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        LooseImportButton.Visibility = saved ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        EmptyState.Text = _packs.Count == 0 ? "No packs installed" : "No matching packs";
        var summary = ToolRibbonSlots.Summarize(_slots);
        SlotHeader.Text = ToolRibbonSlots.HeaderText(summary);
        SlotHeader.Visibility = saved ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        var slotNotice = ToolRibbonSlots.CapacityNotice(summary);
        SlotFullText.Text = slotNotice ?? "";
        SlotFullBanner.SetResourceReference(FrameworkElement.StyleProperty, summary.IsFull ? "BadgeWarning" : "BadgeInfo");
        SlotFullBanner.Visibility = saved && slotNotice is not null ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        if (saved)
        {
            foreach (var row in filtered.Where(row => row.Pack is null))
                Rows.Children.Add(BuildRow(row, focus == row.Name, showIcons: true));
            NoMatches.Visibility = Rows.Children.Count == 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        }
        else if (catalog)
        {
            RenderCatalog();
            NoMatches.Visibility = WpfVisibility.Collapsed;
        }
        else
        {
            RenderPacks(filtered, focus);
            NoMatches.Visibility = WpfVisibility.Collapsed;
        }
        UpdateDescriptionVisibility();
    }

    private void UpdateDescriptionVisibility()
    {
        foreach (var description in _descriptions) description.Visibility = ActualWidth < 620 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
    }

    private Border BuildRow(ToolRow row, bool focus, bool showIcons)
    {
        var expanded = _expanded == row.Name;
        var body = new StackPanel();
        var outer = new Border
        {
            Child = body,
            BorderThickness = expanded ? new Thickness(0, 1, 0, 1) : new Thickness(0)
        };
        outer.SetResourceReference(Border.BorderBrushProperty, "Border");
        var rail = new Border { Style = (Style)FindResource("RowHover"), BorderThickness = new Thickness(2, 0, 0, 0), Child = outer };
        if (expanded)
        {
            outer.SetResourceReference(Border.BackgroundProperty, "Elevated");
            rail.SetResourceReference(Border.BorderBrushProperty, "Accent");
        }
        else outer.Background = Brushes.Transparent;
        var line = new Grid { MinHeight = 40, Margin = new Thickness(8, 0, 0, 0) };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), new GridLength(28) })
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        var rowContent = new Grid();
        foreach (var width in new[] { new GridLength(showIcons ? 28 : 0), new GridLength(1, GridUnitType.Star), new GridLength(1, GridUnitType.Star), new GridLength(28) })
            rowContent.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        var chevron = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource(expanded ? "Icon.ChevronDown" : "Icon.ChevronRight"),
            Style = (Style)FindResource("KitGlyph"),
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        chevron.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "Muted");
        Grid.SetColumn(chevron, 3); rowContent.Children.Add(chevron);
        if (!string.IsNullOrEmpty(row.Presentation.SmallPng))
        {
            var icon = new Image { Width = 20, Height = 20, Source = ToolIcons.Load(row.Presentation, 32, toolName: row.Name), HorizontalAlignment = HorizontalAlignment.Left };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            rowContent.Children.Add(icon);
        }
        var onRibbon = _slots.Contains(row.Name);
        var label = CatalogueChrome.Name(this, row.Label);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.FontWeight = onRibbon ? FontWeights.SemiBold : FontWeights.Normal;
        label.SetResourceReference(TextBlock.ForegroundProperty, onRibbon ? "TextHeading" : "TextBody");
        var placement = ToolRibbonSlots.PlacementFor(row.Name, _slots);
        var badgeText = new TextBlock { Text = ToolRibbonSlots.PlacementLabel(placement) };
        var badge = new Border { Child = badgeText, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        badge.SetResourceReference(FrameworkElement.StyleProperty, placement == ToolRibbonPlacement.Panel ? "BadgeInfo" : "BadgeNeutral");
        var labelPanel = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(badge, Dock.Right);
        labelPanel.Children.Add(badge); labelPanel.Children.Add(label);
        Grid.SetColumn(labelPanel, 1); rowContent.Children.Add(labelPanel);
        var description = CatalogueChrome.Name(this, row.Description);
        description.VerticalAlignment = VerticalAlignment.Center;
        description.Margin = new Thickness(8, 0, 6, 0);
        description.SetResourceReference(TextBlock.ForegroundProperty, row.Tool is null ? "Warning" : "Muted");
        Grid.SetColumn(description, 2); rowContent.Children.Add(description); _descriptions.Add(description);
        var expand = Button(row.Label, () => { _expanded = expanded ? null : row.Name; Render(row.Name); }, "Tool." + row.Name, "QuietButton");
        expand.Content = rowContent;
        expand.Background = Brushes.Transparent;
        expand.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        expand.Padding = new Thickness(0);
        Grid.SetColumn(expand, 1); line.Children.Add(expand);
        if (focus) expand.Loaded += (_, _) => expand.Focus();
        var ribbon = RibbonSwitch(row, compact: true);
        line.Children.Add(ribbon);
        Button menu = null!;
        menu = Button("⋯", () => OpenMenu(row, menu), $"Tool.{row.Name}.Menu", "IconButton");
        menu.Background = Brushes.Transparent;
        AutomationProperties.SetName(menu, "Actions for " + row.Label);
        Grid.SetColumn(menu, 2); line.Children.Add(menu);
        line.PreviewKeyDown += (_, args) => RowKeyDown(row, menu, args);
        outer.MouseRightButtonUp += (_, args) => { OpenMenu(row, menu); args.Handled = true; };
        body.Children.Add(new Border { Style = (Style)FindResource("RowHover"), Child = line });
        if (expanded)
        {
            var details = new StackPanel { Margin = new Thickness(36 + (showIcons ? 28 : 0), 4, 16, 12) };
            details.Children.Add(Text(row.Description));
            if (row.Tool is ToolDefinition tool)
            {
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
                meta.FontSize = 11.5; meta.Margin = new Thickness(0, 8, 0, 8); details.Children.Add(meta);
                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                var code = Button("View code", () =>
                {
                    if (ConsentSession.Refusal("get-tool", true) is string refusal) throw new InvalidOperationException(refusal);
                    new ToolCodeWindow(tool, row.Label) { Owner = this }.ShowDialog();
                }, $"Tool.{row.Name}.ViewCode");
                code.IsEnabled = ConsentSession.Refusal("get-tool", true) is null;
                code.ToolTip = ConsentSession.Refusal("get-tool", true);
                ToolTipService.SetShowOnDisabled(code, true);
                buttons.Children.Add(code); details.Children.Add(buttons);
            }
            body.Children.Add(details);
        }
        return rail;
    }


    private void Change(ToolRow row, Func<ToolPresentation, ToolPresentation> change)
    {
        if (row.Tool is null) return;
        using (MyTools.Store.AcquireStoreLock())
        {
            EditGate();
            MyTools.Presentation.Save(row.Name, change(CurrentPresentation(row)));
        }
        MyToolsRibbon.Refresh(); Refresh();
    }

    private void SaveOrder(IReadOnlyList<string> names)
    {
        EditGate();
        var remaining = _rows.Where(row => row.Tool is not null && row.Pack is null && !names.Contains(row.Name))
            .OrderBy(row => row.Presentation.Order).Select(row => row.Name);
        var ordered = names.Concat(remaining).ToArray();
        using (MyTools.Store.AcquireStoreLock())
        {
            EditGate();
            var presentations = ordered.Select(name => CurrentPresentation(_rows.First(candidate => candidate.Name == name))).ToArray();
            for (var index = 0; index < ordered.Length; index++)
                MyTools.Presentation.Save(ordered[index], presentations[index] with { Order = index });
        }
        MyToolsRibbon.Refresh();
    }

    private void Move(ToolRow row, int destination)
    {
        var ordered = _slots.ToList();
        if (!ordered.Remove(row.Name) || destination < 0 || destination > ordered.Count) return;
        ordered.Insert(destination, row.Name); SaveOrder(ordered); Refresh(); Render(row.Name);
    }

    private void Edit(ToolRow row)
    {
        EditGate();
        if (row.Tool is null) return;
        var current = MyTools.Presentation.Get(row.Name, ToolArguments.Title(row.Tool.Parameters));
        string? error = null;
        while (true)
        {
            var edited = ToolEditDialog.Show(this, row.Label, current, error);
            if (edited is null) return;
            EditGate();
            try
            {
                using var storeLock = MyTools.Store.AcquireStoreLock();
                EditGate();
                if (CurrentPresentation(row) != current)
                    throw new InvalidOperationException("The presentation changed during review. Review the tool again.");
                MyTools.Presentation.Save(row.Name, edited);
            }
            catch (ArgumentException exception)
            {
                error = exception.Message;
                continue;
            }
            MyToolsRibbon.Refresh(); Refresh(); Render(row.Name);
            return;
        }
    }

    private ToolPresentation CurrentPresentation(ToolRow row)
    {
        var current = MyTools.Store.Get(row.Name);
        if (current.ApprovalBinding() != row.Tool?.ApprovalBinding())
            throw new InvalidOperationException("The installed tool changed. Review the tool again.");
        return MyTools.Presentation.Get(row.Name, ToolArguments.Title(current.Parameters));
    }

    private void Delete(ToolRow row)
    {
        EditGate("delete-tool");
        var store = new PackStore(MyTools.Store);
        string? binding;
        PackIdentity? owner;
        using (MyTools.Store.AcquireStoreLock())
        {
            binding = MyTools.Store.DeletionBinding(row.Name);
            owner = store.Owner(row.Name);
        }
        var description = "This deletes the saved tool and all its revisions. Deletion cannot be undone.";
        if (owner is not null) description += $" This tool belongs to pack {owner.Id}.";
        if (!KitDialog.Show($"Delete {row.Label}?", description, "Delete tool", this, danger: true)) return;
        string? note;
        using (MyTools.Store.AcquireStoreLock())
        {
            EditGate("delete-tool");
            if (MyTools.Store.DeletionBinding(row.Name) != binding || store.Owner(row.Name) != owner)
                throw new InvalidOperationException("The installed tool or owning pack changed during review.");
            MyTools.Store.Delete(row.Name, binding);
            note = MyTools.Presentation.Delete(row.Name);
        }
        var summary = $"Deleted saved tool {row.Label}." + (note is null ? "" : " " + note);
        ActivityRecorder.RecordSystemNotice(summary);
        MyToolsRibbon.Refresh();
        Refresh();
        SetNotice(summary);
    }

    private void OpenMenu(ToolRow row, FrameworkElement target)
    {
        var menu = CreateMenu(target);
        MenuItem Item(string label, string id, Action action, string? refusal = null, bool enabled = true)
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled && refusal is null, ToolTip = refusal };
            Identify(item, "Tool.Menu." + id, label);
            item.Click += (_, _) => Execute(action); menu.Items.Add(item); return item;
        }
        var valid = row.Tool is not null;
        Item("Run…", "Run", () => LaunchTool(row.Name), RunRefusal() ?? (BuildError(row) is null ? null : BuildRefusal), valid);
        menu.Items.Add(new Separator());
        Item("Edit…", "Edit", () => Edit(row), EditRefusal(), valid);
        Item("Export…", "Export", () => Export(row.Name), ConsentSession.Refusal("get-tool", true), valid);
        var index = _slots.IndexOf(row.Name);
        if (index >= 0)
        {
            menu.Items.Add(new Separator());
            Item("Move up", "MoveUp", () => Move(row, index - 1), EditRefusal(), index > 0);
            Item("Move down", "MoveDown", () => Move(row, index + 1), EditRefusal(), index < _slots.Count - 1);
        }
        menu.Items.Add(new Separator());
        var delete = Item("Delete…", "Delete", () => Delete(row), EditRefusal("delete-tool"));
        delete.SetResourceReference(MenuItem.ForegroundProperty, "Error");
        menu.IsOpen = true;
    }

    private ContextMenu CreateMenu(FrameworkElement target)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = target,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        menu.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
            [new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(targetSize.Width - popupSize.Width, targetSize.Height), System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal)];
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        menu.Resources.MergedDictionaries.Add(Resources);
        return menu;
    }

    private void RowKeyDown(ToolRow row, Button menu, KeyEventArgs args)
    {
        if (args.Key == Key.F2) { Execute(() => Edit(row)); args.Handled = true; }
        else if (args.Key == Key.Delete) { Execute(() => Delete(row)); args.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && (args.Key is Key.Up or Key.Down || args.SystemKey is Key.Up or Key.Down))
        {
            Execute(() => Move(row, _slots.IndexOf(row.Name) + (args.Key == Key.Up || args.SystemKey == Key.Up ? -1 : 1))); args.Handled = true;
        }
        else if (args.Key == Key.Apps) { OpenMenu(row, menu); args.Handled = true; }
    }


    private void WindowKeyDown(object sender, KeyEventArgs args)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && args.Key == Key.F) { Search.Focus(); Search.SelectAll(); args.Handled = true; }
        else if (args.Key == Key.Escape && Search.Text.Length != 0) { Search.Clear(); args.Handled = true; }
    }

    private string? RunRefusal() => RibbonToolRunner.FormRefusal() ?? (_hasActiveDocument ? null : "Open a document to run this tool.");

    private void LaunchTool(string name)
    {
        if (RunRefusal() is string refusal) throw new InvalidOperationException(refusal);
        var row = _rows.FirstOrDefault(candidate => candidate.Name == name);
        if (row?.Tool is null) throw new InvalidOperationException("The saved tool no longer has a valid definition.");
        if (row.Pack is not null)
        {
            var pack = _packs.First(candidate => candidate.Exchange.Pack.Id == row.Pack.Id);
            var member = pack.Members.First(candidate => candidate.FinalName == name && PackRibbonPlan.IsManaged(candidate));
            var transaction = row.Presentation.TransactionMode;
            ManagedToolToRun = new PackRibbonBinding(new PackRibbonMember(row.Pack.Id, member.OriginalName), name,
                row.Tool.ExecutionApprovalBinding(transaction), transaction);
        }
        ToolToRun = name;
        Close();
    }

    private void SearchChanged(object sender, TextChangedEventArgs args) => Render();

    private void PageClick(object sender, RoutedEventArgs args) => Execute(() =>
    {
        if (CatalogTab.IsChecked == true && _catalogState == CatalogState.Idle) _catalogState = CatalogState.Loading;
        Render();
        if (CatalogTab.IsChecked == true && _catalogState == CatalogState.Loading && _catalog is null && _catalogError is null) _ = LoadCatalogAsync();
    });
    private void ClearSearchClick(object sender, RoutedEventArgs args) { Search.Clear(); Search.Focus(); }
    private void Export(string? name = null) { SetNotice(ToolShareDialogs.Export(_application, this, name)); Refresh(); }
    private void ExportClick(object sender, RoutedEventArgs args) => Execute(() => ExportPack());
    private void ImportClick(object sender, RoutedEventArgs args) => Execute(() =>
    {
        var result = PackCatalogueActions.Install(_application, this);
        if (result is null) return;
        Refresh();
        SetNotice(result);
    });

    private void LooseImportClick(object sender, RoutedEventArgs args) => Execute(() =>
    {
        var result = ToolShareDialogs.Import(_application, this);
        Refresh();
        SetNotice(result.Status, result.Error);
    });

    private void SettingsClick(object sender, RoutedEventArgs args) => Execute(() =>
    {
        if (new SettingsWindow { Owner = this }.ShowDialog() == true)
            SetNotice("Selection saved. Refresh tools in your AI app if it still shows the previous list.");
    });
}
