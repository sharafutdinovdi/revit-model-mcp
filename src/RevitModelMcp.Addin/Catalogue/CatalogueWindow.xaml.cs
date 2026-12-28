using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Autodesk.Revit.UI;
using RevitModelMcp.Activity;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Policy;
using RevitModelMcp.Ui.Kit;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Point = System.Windows.Point;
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
    private Dictionary<string, ToolRow> _rowsByName = new(StringComparer.Ordinal);
    private RibbonPlan _plan = RibbonPlan.Create(null, []);
    private SavedRibbonLayout? _layout;
    private string? _expanded;
    private string? _editRefusal;
    private string? _layoutRefusal;
    private string? _deleteRefusal;
    private string? _exportRefusal;
    private string? _importToolsRefusal;
    private string? _runRefusal;
    private static readonly CompileStatusCache CompileCache = new(256, () => CodeExecution.ReferenceVersion);
    private CancellationTokenSource? _compileCts;
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly int _revitYear;
    private bool _closed;
    private static string BuildRefusal => Loc.T("Does not build on this Revit version");
    private sealed record ToolRow(string Name, ToolDefinition? Tool, ToolPresentation Presentation, string? Reason = null, PackManifest? Pack = null)
    {
        internal string Label => Tool is null ? Name : Presentation.Label;
        /// <summary><see cref="Reason"/> in the interface language.</summary>
        internal string? ShownReason => Loc.Message(Reason);
        internal string Description => Tool?.Description ?? ShownReason ?? "";
    }

    internal string? ToolToRun { get; private set; }
    internal PackRibbonBinding? ManagedToolToRun { get; private set; }

    internal CatalogueWindow(UIApplication application)
    {
        _application = application;
        _hasActiveDocument = application.ActiveUIDocument is not null;
        _revitYear = int.TryParse(application.Application.VersionNumber, out var year) ? year : 0;
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); Render(); };
        InitializeComponent();
        Icon = AppDialog.LoadAppIcon();
        Title = Loc.T("My tools");
        HouseTheme.Attach(this);
        FontSize = 13;
        InitializeCatalogue();
        Loaded += (_, _) => Refresh();
        Closed += (_, _) =>
        {
            _closed = true;
            _searchTimer.Stop();
            CancelCompile();
        };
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
        catch (Exception exception) { SetNotice(Loc.Message(exception.Message), true); }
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

    private void CancelCompile()
    {
        _compileCts?.Cancel();
        _compileCts?.Dispose();
        _compileCts = null;
    }

    private void Refresh(string? focus = null)
    {
        try
        {
            CancelCompile();
            if (CatalogTab.IsChecked == true && _catalogState == CatalogState.Idle) _ = LoadCatalogAsync();
            if (ConsentSession.Refusal("list-tools", true) is string refusal) throw new InvalidOperationException(refusal);
            var snapshot = ToolStoreSnapshot.Read(MyTools.Store);
            // The ribbon shares this read when the action also changed its buttons.
            MyToolsRibbon.ApplyHeld(snapshot, name => _application.CreateRibbonPanel(RibbonText.TabName, name));
            var tools = snapshot.Tools;
            _packs = snapshot.Packs;
            var owners = _packs.SelectMany(pack => pack.Members.Where(member => member.Disposition == "managed")
                .Select(member => (member.FinalName, pack.Exchange.Pack))).ToDictionary(member => member.FinalName, member => member.Pack, StringComparer.Ordinal);
            _layout = snapshot.Layout;
            _plan = MyToolsRibbon.Plan(snapshot);
            _rows = _plan.Places.SelectMany(place => place.Tools).Select(name => new ToolRow(name, snapshot[name].Definition, snapshot[name].Presentation))
                .Concat(tools.Where(tool => _plan.PlaceOf(tool.Name) is null).OrderBy(tool => snapshot[tool.Name].Presentation.Label, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(tool => tool.Name, StringComparer.Ordinal).Select(tool => new ToolRow(tool.Name, tool, snapshot[tool.Name].Presentation,
                        Pack: owners.TryGetValue(tool.Name, out var pack) ? pack : null)))
                .Concat(snapshot.Invalid.Select(entry => new ToolRow(entry.Tool.Name, null, entry.Presentation, entry.Tool.Reason))).ToList();
            _rowsByName = _rows.ToDictionary(row => row.Name, StringComparer.Ordinal);
            var importRefusal = Loc.Message(PackCatalogueActions.InstallRefusal());
            ImportButton.IsEnabled = importRefusal is null;
            ImportButton.ToolTip = importRefusal;
            _editRefusal = Loc.Message(EditRefusal());
            _layoutRefusal = _editRefusal ?? (_layout.Status == RibbonLayoutStatus.Newer ? Loc.Message(SavedRibbonLayout.NewerText) : null);
            _deleteRefusal = Loc.Message(EditRefusal("delete-tool"));
            _importToolsRefusal = Loc.Message(EditRefusal("save-tool"));
            _exportRefusal = Loc.Message(ConsentSession.Refusal("get-tool", true));
            _runRefusal = Loc.Message(RunRefusal());
            ArrangeButton.IsEnabled = _layoutRefusal is null;
            ArrangeButton.ToolTip = _layoutRefusal;
            Render(focus);
            _compileCts = new CancellationTokenSource();
            _ = CheckPackToolsAsync(_compileCts.Token);
        }
        catch (Exception exception) { SetNotice(Loc.F("Tools could not be loaded. {0}", Loc.Message(exception.Message)), true); }
    }

    private (string Revision, string TransactionMode, int RevitYear) BuildKey(ToolRow row) =>
        (row.Tool!.Revision, row.Presentation.TransactionMode, _revitYear);

    private string? BuildError(ToolRow row) =>
        row.Pack is null ? null : CompileCache.LastError(BuildKey(row));

    private async Task CheckPackToolsAsync(CancellationToken ct)
    {
        try
        {
            foreach (var row in _rows)
            {
                if (row.Pack is null) continue;
                var tool = row.Tool!;
                var key = BuildKey(row);
                // An earlier check can finish between drawing the row and this lookup, so a cached result is shown too.
                if (CompileCache.TryGet(key, out var error))
                {
                    ShowBuildResult(key, error);
                    continue;
                }
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                if (_closed || ct.IsCancellationRequested) break;
                var action = new ActionJobContract
                {
                    Code = tool.Code,
                    ToolRevision = tool.Revision,
                    TransactionMode = row.Presentation.TransactionMode
                };
                // Compile-only execution reads no Revit state, so Roslyn runs off the UI thread.
                // A check that a refresh canceled may still compile this tool. Both then share that result.
                var application = _application;
                error = await CompileCache.GetOrCompileAsync(key, () =>
                {
                    var compilation = CodeExecution.Execute(application, null, null, action, new ActionCommandExecutor.ActionFailures(),
                        "catalogue", null, compileOnly: true);
                    var firstError = compilation.Diagnostics?.FirstOrDefault();
                    return firstError is null ? Loc.Message(compilation.CodeError) :
                        Loc.F("Line {0}: {1}: {2}", firstError.Line, firstError.Id, firstError.Message);
                });
                if (_closed || ct.IsCancellationRequested) break;
                ShowBuildResult(key, error);
            }
        }
        catch (Exception exception) when (!_closed && !ct.IsCancellationRequested)
        {
            SetNotice(Loc.F("Tool compatibility could not be checked. {0}", Loc.Message(exception.Message)), true);
        }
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

    /// <summary>Shows the selected page and applies the search.</summary>
    /// <param name="focus">The tool whose row takes the keyboard focus.</param>
    private void Render(string? focus = null)
    {
        var query = Search.Text.Trim();
        var catalog = CatalogTab.IsChecked == true;
        CatalogPage.Visibility = catalog ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        ToolList.Visibility = ColumnHeadings.Visibility = catalog ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        SlotHeader.Text = _plan.CounterText;
        SlotFullText.Text = string.Join("\n", new[] { Loc.Message(_layout?.Notice), _plan.OverflowNotice, MyToolsRibbon.NeedsRestart ? Loc.Message(MyToolsRibbon.RestartMessage) : null }.Where(text => text is not null));
        SlotFullBanner.Visibility = !catalog && SlotFullText.Text.Length != 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        if (catalog)
        {
            NoMatches.Visibility = WpfVisibility.Collapsed;
            RenderCatalog();
            return;
        }
        var entries = BuildEntries(query);
        ToolList.Update(entries, focus is null ? null : "Tool." + focus);
        NoMatches.Visibility = entries.Count == 0 && query.Length != 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
    }

    private void ToggleExpanded(string name)
    {
        _expanded = _expanded == name ? null : name;
        Render(name);
    }

    private RibbonDraft CreateDraft() => new(_plan, _layout?.Layout,
        _rows.Where(row => row.Pack is null && (row.Tool is null || row.Presentation.Hidden)).Select(row => row.Name));

    /// <summary>Changes where tools sit on the ribbon. A layout that was saved elsewhere meanwhile is kept and shown instead.</summary>
    private void ChangeLayout(string focus, Action<RibbonDraft> change)
    {
        EditGate();
        var draft = CreateDraft();
        change(draft);
        try { new RibbonLayoutStore(MyTools.Store).Save(draft.ToLayout(), _layout!.Stamp, draft.HiddenChanges(), () => EditGate()); }
        catch (RibbonLayoutChangedException)
        {
            Refresh(focus);
            throw;
        }
        MyToolsRibbon.Refresh();
        Refresh(focus);
    }

    private void ArrangeClick(object sender, RoutedEventArgs args) => Execute(() =>
    {
        EditGate();
        if (_layout is null) return;
        var tools = _rows.Where(row => row.Pack is null && row.Tool is not null)
            .ToDictionary(row => row.Name, row => new RibbonLayoutTool(row.Name, row.Label, row.Description, row.Presentation), StringComparer.Ordinal);
        var saved = new RibbonLayoutWindow(CreateDraft(), _layout.Stamp, tools, () => EditGate()) { Owner = this }.ShowDialog() == true;
        // Another process may have changed the store while the dialog was open, so a canceled dialog is followed by a read too.
        MyToolsRibbon.Refresh();
        Refresh();
        if (saved) SetNotice(Loc.T("The ribbon layout was saved."));
    });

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

    private void Move(ToolRow row, int direction)
    {
        if (_layoutRefusal is not null) throw new InvalidOperationException(_layoutRefusal);
        if (CanMove(row, direction)) ChangeLayout(row.Name, draft => draft.Move(row.Name, direction));
    }

    private bool CanMove(ToolRow row, int direction)
    {
        if (row.Pack is not null || _plan.PlaceOf(row.Name) is not { } place) return false;
        return place.Tools[direction < 0 ? 0 : place.Tools.Count - 1] != row.Name;
    }

    private void Edit(ToolRow row)
    {
        EditGate();
        if (row.Tool is null) return;
        var current = MyTools.Presentation.Get(row.Name, ToolArguments.Title(row.Tool.Parameters));
        string? error = null;
        while (true)
        {
            var edited = ToolEditDialog.Show(this, row.Name, row.Label, current, error);
            if (edited is null) return;
            EditGate();
            try
            {
                using var storeLock = MyTools.Store.AcquireStoreLock();
                EditGate();
                if (CurrentPresentation(row) != current)
                    throw new InvalidOperationException(Loc.Source("The presentation changed during review. Review the tool again."));
                MyTools.Presentation.Save(row.Name, edited);
            }
            catch (ArgumentException exception)
            {
                error = Loc.Message(exception.Message);
                continue;
            }
            MyToolsRibbon.Refresh(); Refresh(row.Name);
            return;
        }
    }

    private ToolPresentation CurrentPresentation(ToolRow row)
    {
        var current = MyTools.Store.Get(row.Name);
        if (current.ApprovalBinding() != row.Tool?.ApprovalBinding())
            throw new InvalidOperationException(Loc.Source("The installed tool changed. Review the tool again."));
        return MyTools.Presentation.Get(row.Name, ToolArguments.Title(current.Parameters));
    }

    private void Delete(ToolRow row)
    {
        EditGate("delete-tool");
        var store = new PackStore(MyTools.Store);
        // The question describes the tool in the list, so exactly that tool is deleted.
        var binding = row.Tool?.ApprovalBinding() ?? "not approved";
        var pack = _packs.FirstOrDefault(entry => entry.Members.Any(member => member.Disposition == "managed" && member.FinalName == row.Name))?.Exchange;
        var owner = pack is null ? null : new PackIdentity(pack.Pack.Id, pack.Pack.Version, pack.Fingerprint);
        if (!IsInstalled()) throw Changed();
        var description = pack is null
            ? Loc.T("This deletes the tool and all its saved versions. You cannot undo this.")
            : Loc.F("This deletes the tool and all its saved versions. You cannot undo this. This tool is part of the pack {0}.",
                pack.Pack.Name);
        if (!KitDialog.Show(Loc.F("Delete {0}?", row.Label), description, Loc.T("Delete tool"), this, danger: true)) return;
        string? note;
        using (MyTools.Store.AcquireStoreLock())
        {
            EditGate("delete-tool");
            if (!IsInstalled()) throw Changed();
            MyTools.Store.Delete(row.Name, binding);
            note = MyTools.Presentation.Delete(row.Name);
        }
        ActivityRecorder.RecordSystemNotice(note is null
            ? Loc.Source("Deleted saved tool {0}.", row.Label) : Loc.Source("Deleted saved tool {0}. {1}", row.Label, note));
        MyToolsRibbon.Refresh();
        Refresh();
        SetNotice(note is null
            ? Loc.F("Deleted saved tool {0}.", row.Label) : Loc.F("Deleted saved tool {0}. {1}", row.Label, Loc.Message(note)));

        bool IsInstalled()
        {
            using var storeLock = MyTools.Store.AcquireStoreLock();
            return Directory.Exists(Path.Combine(MyTools.Store.DirectoryPath, row.Name)) &&
                MyTools.Store.DeletionBinding(row.Name) == binding && store.Owner(row.Name) == owner;
        }

        InvalidOperationException Changed()
        {
            Refresh();
            return new InvalidOperationException(Loc.Source("This tool or its pack changed. Check it in the list, then choose Delete again."));
        }
    }

    private void OpenMenu(ToolRow row, FrameworkElement target)
    {
        var menu = CreateMenu(target);
        var valid = row.Tool is not null;
        AddItem(menu, Loc.T("Run…"), "Tool.Menu.Run", () => LaunchTool(row.Name), _runRefusal ?? (BuildError(row) is null ? null : BuildRefusal), valid);
        AddItem(menu, _expanded == row.Name ? Loc.T("Hide details") : Loc.T("Show details"), "Tool.Menu.Details", () => ToggleExpanded(row.Name));
        menu.Items.Add(new Separator());
        AddItem(menu, Loc.T("Edit…"), "Tool.Menu.Edit", () => Edit(row), _editRefusal, valid);
        AddItem(menu, Loc.T("Export…"), "Tool.Menu.Export", () => Export(row.Name), _exportRefusal, valid);
        if (row.Pack is null && _plan.PlaceOf(row.Name) is not null)
        {
            menu.Items.Add(new Separator());
            AddItem(menu, Loc.T("Move up"), "Tool.Menu.MoveUp", () => Move(row, -1), _layoutRefusal, CanMove(row, -1));
            AddItem(menu, Loc.T("Move down"), "Tool.Menu.MoveDown", () => Move(row, 1), _layoutRefusal, CanMove(row, 1));
        }
        menu.Items.Add(new Separator());
        AddItem(menu, Loc.T("Delete…"), "Tool.Menu.Delete", () => Delete(row), _deleteRefusal).SetResourceReference(MenuItem.ForegroundProperty, "Error");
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

    private void RowKeyDown(ToolRow row, CatalogueRow control, Button menu, KeyEventArgs args)
    {
        if (control.IsKeyboardFocused && Keyboard.Modifiers == ModifierKeys.None && args.Key is Key.Enter or Key.Up or Key.Down)
        {
            if (args.Key == Key.Enter) Execute(() => LaunchTool(row.Name));
            else ToolList.FocusNext("Tool." + row.Name, args.Key == Key.Up ? -1 : 1);
            args.Handled = true;
        }
        else if (args.Key == Key.F2) { Execute(() => Edit(row)); args.Handled = true; }
        else if (args.Key == Key.Delete) { Execute(() => Delete(row)); args.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && (args.Key is Key.Up or Key.Down || args.SystemKey is Key.Up or Key.Down))
        {
            Execute(() => Move(row, args.Key == Key.Up || args.SystemKey == Key.Up ? -1 : 1)); args.Handled = true;
        }
        else if (args.Key == Key.Apps) { OpenMenu(row, menu); args.Handled = true; }
    }

    private void WindowKeyDown(object sender, KeyEventArgs args)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && args.Key == Key.F) { Search.Focus(); Search.SelectAll(); args.Handled = true; }
        else if (args.Key == Key.Escape && Search.Text.Length != 0) { Search.Clear(); args.Handled = true; }
    }

    private string? RunRefusal() => RibbonToolRunner.FormRefusal() ?? (_hasActiveDocument ? null : Loc.Source("Open a document to run this tool."));

    private void LaunchTool(string name)
    {
        if (RunRefusal() is string refusal) throw new InvalidOperationException(refusal);
        if (!_rowsByName.TryGetValue(name, out var row) || row.Tool is null) throw new InvalidOperationException(Loc.Source("The saved tool no longer has a valid definition."));
        if (BuildError(row) is not null) throw new InvalidOperationException(BuildRefusal);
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

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    // Checked, not Click: assistive technology selects a tab without clicking it.
    private void PageChecked(object sender, RoutedEventArgs args)
    {
        // The first tab is checked while the window is still being built.
        if (!IsLoaded) return;
        Execute(() =>
        {
            if (CatalogTab.IsChecked == true && _catalogState == CatalogState.Idle) _catalogState = CatalogState.Loading;
            Render();
            if (CatalogTab.IsChecked == true && _catalogState == CatalogState.Loading && _catalog is null && _catalogError is null) _ = LoadCatalogAsync();
        });
    }
    private void ClearSearchClick(object sender, RoutedEventArgs args) { Search.Clear(); Search.Focus(); }
    private void Export(string? name = null) { SetNotice(Loc.Message(ToolShareDialogs.Export(_application, this, name))); Refresh(); }
    private void ImportClick(object sender, RoutedEventArgs args) => Execute(() =>
    {
        var result = PackCatalogueActions.Install(_application, this);
        if (result is null) return;
        Refresh();
        SetNotice(Loc.Message(result));
    });

    private void ImportTools()
    {
        var result = ToolShareDialogs.Import(_application, this);
        Refresh();
        SetNotice(Loc.Message(result.Status), result.Error);
    }

    private void SettingsClick(object sender, RoutedEventArgs args) => Execute(() =>
    {
        if (new SettingsWindow { Owner = this }.ShowDialog() == true)
            SetNotice(Loc.T("Selection saved. Refresh tools in your AI app if it still shows the previous list."));
    });
}
