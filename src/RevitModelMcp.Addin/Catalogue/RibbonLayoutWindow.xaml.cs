using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Ui.Kit;
using ComboBox = System.Windows.Controls.ComboBox;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

/// <summary>A tool that can be put on the ribbon.</summary>
internal sealed record RibbonLayoutTool(string Name, string Label, string Description, ToolPresentation Presentation);

/// <summary>Edits a copy of the ribbon. Only Save writes to the tool store.</summary>
public partial class RibbonLayoutWindow : Window
{
    private readonly RibbonDraft _draft;
    private readonly IReadOnlyDictionary<string, RibbonLayoutTool> _tools;
    private readonly Action _gate;
    private string _stamp;
    private bool _updating;

    internal RibbonLayoutWindow(RibbonDraft draft, string stamp, IReadOnlyDictionary<string, RibbonLayoutTool> tools, Action gate)
    {
        _draft = draft;
        _stamp = stamp;
        _tools = tools;
        _gate = gate;
        InitializeComponent();
        Icon = Control.AppDialog.LoadAppIcon();
        HouseTheme.Attach(this);
        Kind.ItemsSource = RibbonLayoutPrompts.KindLabels;
        ShowPlaces(0);
        Loaded += (_, _) => FocusItem(PlaceList);
    }

    private int Place => PlaceList.SelectedIndex;

    private string[] SelectedTools => ToolItems.SelectedItems.Cast<ListBoxItem>().OrderBy(item => ToolItems.Items.IndexOf(item)).Select(item => (string)item.Tag).ToArray();

    private void Edit(Action edit)
    {
        Error.Text = "";
        try { edit(); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { Error.Text = Loc.Message(exception.Message); }
    }

    /// <summary>Shows the draft after a change and keeps the given selection.</summary>
    private void ShowPlaces(int selected, params string[] tools)
    {
        _updating = true;
        PlaceList.Items.Clear();
        for (var index = 0; index < _draft.Places.Count; index++)
        {
            var place = _draft.Places[index];
            var count = new TextBlock { Text = $"{_draft.Count(index)} / {place.Capacity}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            count.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            DockPanel.SetDock(count, Dock.Right);
            var kind = new TextBlock { Text = KindText(place), FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
            kind.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var item = new ListBoxItem
            {
                Content = new DockPanel
                {
                    Children = { count, new StackPanel { Children = { new TextBlock { Text = place.DisplayLabel, TextTrimming = TextTrimming.CharacterEllipsis }, kind } } }
                }
            };
            AutomationProperties.SetName(item, Loc.N("{1}, {2}, {3} of {0} tools", "{1}, {2}, {3} of {0} tools", place.Capacity,
                place.DisplayLabel, KindText(place), _draft.Count(index)));
            PlaceList.Items.Add(item);
        }
        PlaceList.SelectedIndex = selected;
        PlaceList.ScrollIntoView(PlaceList.SelectedItem);
        _updating = false;
        ShowPlace(tools);
        ShowPreview();
    }

    private static string KindText(RibbonDraft.Place place) => place.Kind switch
    {
        RibbonPlaceKind.Favorites => Loc.T("Large buttons"),
        RibbonPlaceKind.Menu => place.TakesNewTools ? Loc.T("Menu, takes new tools") : Loc.T("Menu"),
        _ => place.TakesNewTools ? Loc.T("Small buttons, takes new tools") : Loc.T("Small buttons")
    };

    private void ShowPlace(params string[] selected)
    {
        var index = Place;
        var place = _draft.Places[index];
        var isGroup = index > 0;
        _updating = true;
        ToolsHeading.Text = Loc.F("Tools in {0}", place.DisplayLabel);
        ToolsHeading.ToolTip = ToolsHeading.Text;
        ToolItems.Items.Clear();
        foreach (var name in _draft.Shown(index))
        {
            var item = new ListBoxItem { Content = ToolLabel(name, 20), Tag = name };
            AutomationProperties.SetName(item, Label(name));
            ToolItems.Items.Add(item);
            if (selected.Contains(name)) item.IsSelected = true;
        }
        GroupOptions.Visibility = isGroup ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        Kind.SelectedIndex = place.Kind == RibbonPlaceKind.SmallButtons ? 1 : 0;
        KindHelp.Text = RibbonLayoutPrompts.KindHelp(place.Kind);
        TakesNew.IsChecked = place.TakesNewTools;
        _updating = false;
        NoTools.Visibility = ToolItems.Items.Count == 0 ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        AddGroup.IsEnabled = _draft.Places.Count <= RibbonPlan.MaxGroups;
        AddGroup.ToolTip = AddGroup.IsEnabled ? null : Loc.Message(RibbonPlan.GroupLimitText);
        RenameGroup.IsEnabled = DeleteGroup.IsEnabled = isGroup;
        GroupUp.IsEnabled = index > 1;
        GroupDown.IsEnabled = isGroup && index < _draft.Places.Count - 1;
        AddTools.IsEnabled = _draft.Room(index) > 0;
        AddTools.ToolTip = AddTools.IsEnabled ? null : Loc.F("{0} is full.", place.DisplayLabel);
        UpdateToolButtons();
    }

    private void UpdateToolButtons()
    {
        var count = ToolItems.SelectedItems.Count;
        RemoveTools.IsEnabled = MoveTools.IsEnabled = count > 0;
        ToolUp.IsEnabled = count == 1 && ToolItems.SelectedIndex > 0;
        ToolDown.IsEnabled = count == 1 && ToolItems.SelectedIndex < ToolItems.Items.Count - 1;
    }

    private string Label(string name) => _tools.TryGetValue(name, out var tool) ? tool.Label : name;

    private StackPanel ToolLabel(string name, double iconSize)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (_tools.TryGetValue(name, out var tool))
        {
            var icon = new Image { Source = ToolIcons.Load(tool.Presentation, iconSize > 16 ? 32 : 16, toolName: name), Width = iconSize, Height = iconSize, Margin = new Thickness(0, 0, 6, 0) };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            panel.Children.Add(icon);
        }
        panel.Children.Add(new TextBlock { Text = Label(name), VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    /// <summary>Draws the places in the order Revit shows them: Favorites, all menus, then the panels of small buttons.</summary>
    private void ShowPreview()
    {
        Preview.Children.Clear();
        var favorites = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var name in _draft.Shown(0)) favorites.Children.Add(PreviewLarge(name));
        if (favorites.Children.Count > 0) AddPreviewPanel(_draft.Places[0].DisplayLabel, favorites);
        var groups = Enumerable.Range(1, _draft.Places.Count - 1).Where(index => _draft.Count(index) > 0).ToArray();
        var menus = groups.Where(index => _draft.Places[index].Kind == RibbonPlaceKind.Menu).Select(index => PreviewMenu(_draft.Places[index].DisplayLabel)).ToArray();
        if (menus.Length > 0) AddPreviewPanel(Loc.T("All tools"), PreviewStacks(menus));
        foreach (var index in groups.Where(index => _draft.Places[index].Kind == RibbonPlaceKind.SmallButtons))
            AddPreviewPanel(_draft.Places[index].DisplayLabel, PreviewStacks(_draft.Shown(index).Select(PreviewSmall).ToArray()));
        var count = Enumerable.Range(0, _draft.Places.Count).Sum(index => _draft.Count(index));
        if (count == 0) Preview.Children.Add(new TextBlock { Text = Loc.T("No tools on the ribbon."), Margin = new Thickness(8), VerticalAlignment = VerticalAlignment.Center });
        Counter.Text = Loc.F("{0} of {1} on ribbon", count, RibbonPlan.Capacity);
    }

    private void AddPreviewPanel(string title, UIElement content)
    {
        var caption = new TextBlock { Text = title, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(caption, Dock.Bottom);
        var panel = new Border { Child = new DockPanel { Children = { caption, content } }, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(8, 0, 8, 0) };
        panel.SetResourceReference(Border.BorderBrushProperty, "Border");
        Preview.Children.Add(panel);
    }

    private StackPanel PreviewLarge(string name)
    {
        var tile = new StackPanel { Width = 64, Margin = new Thickness(2, 0, 2, 0) };
        if (_tools.TryGetValue(name, out var tool))
            tile.Children.Add(new Image { Source = ToolIcons.Load(tool.Presentation, 32, toolName: name), Width = 28, Height = 28 });
        tile.Children.Add(new TextBlock
        {
            Text = Label(name),
            FontSize = 11,
            MaxHeight = 32,
            Margin = new Thickness(0, 4, 0, 0),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        return tile;
    }

    private UIElement PreviewSmall(string name)
    {
        var label = ToolLabel(name, 16);
        label.MaxWidth = 150;
        return label;
    }

    private UIElement PreviewMenu(string label)
    {
        var chevron = new System.Windows.Shapes.Path { Data = (Geometry)FindResource("Icon.ChevronDown"), Style = (Style)FindResource("KitGlyph"), Width = 8, Height = 8, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        chevron.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Muted");
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = label, MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis }, chevron } };
    }

    private static StackPanel PreviewStacks(UIElement[] items)
    {
        var stacks = new StackPanel { Orientation = Orientation.Horizontal };
        for (var index = 0; index < items.Length; index += 3)
        {
            var stack = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            foreach (var item in items.Skip(index).Take(3)) stack.Children.Add(new Border { Child = item, Height = 24 });
            stacks.Children.Add(stack);
        }
        return stacks;
    }

    private void PlaceSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_updating) return;
        if (Place < 0)
        {
            // Ctrl+click clears the selection of a list. One place always stays selected here.
            _updating = true;
            PlaceList.SelectedItem = args.RemovedItems[0];
            _updating = false;
            return;
        }
        Error.Text = "";
        ShowPlace();
    }

    private void ToolSelected(object sender, SelectionChangedEventArgs args)
    {
        if (!_updating) UpdateToolButtons();
    }

    private void KindChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_updating || Place < 0) return;
        Edit(() => _draft.SetKind(Place, RibbonLayoutPrompts.KindAt(((ComboBox)sender).SelectedIndex)));
        ShowPlaces(Place, SelectedTools);
    }

    private void TakesNewClick(object sender, RoutedEventArgs args)
    {
        if (Place < 0) return;
        Edit(() => _draft.SetTakesNewTools(Place, TakesNew.IsChecked == true));
        ShowPlaces(Place, SelectedTools);
    }

    private void AddGroupClick(object sender, RoutedEventArgs args) => Edit(() =>
    {
        if (RibbonLayoutPrompts.Group(this, Loc.T("Add group"), "", RibbonPlaceKind.Menu, label => _draft.LabelRefusal(label)) is not { } created) return;
        ShowPlaces(_draft.AddGroup(created.Label, created.Kind));
        FocusItem(PlaceList);
    });

    private void RenameGroupClick(object sender, RoutedEventArgs args) => Edit(() =>
    {
        var group = Place;
        if (RibbonLayoutPrompts.Group(this, Loc.T("Rename group"), _draft.Places[group].DisplayLabel, null, label => _draft.LabelRefusal(label, group)) is not { } renamed) return;
        _draft.Rename(group, renamed.Label);
        ShowPlaces(group, SelectedTools);
    });

    private void DeleteGroupClick(object sender, RoutedEventArgs args) => Edit(() =>
    {
        var group = Place;
        var count = _draft.Count(group);
        int? target = null;
        if (count > 0)
        {
            var targets = Enumerable.Range(0, _draft.Places.Count).Where(index => index != group && _draft.Room(index) >= count).ToArray();
            if (!RibbonLayoutPrompts.DeleteGroup(this, _draft.Places[group].DisplayLabel, count, targets.Select(index => _draft.Places[index].DisplayLabel).ToArray(), out var choice)) return;
            target = choice is int chosen ? targets[chosen] : null;
        }
        _draft.DeleteGroup(group, target);
        ShowPlaces(Math.Min(group, _draft.Places.Count - 1));
        FocusItem(PlaceList);
    });

    private void GroupUpClick(object sender, RoutedEventArgs args) => MoveGroup(-1);

    private void GroupDownClick(object sender, RoutedEventArgs args) => MoveGroup(1);

    private void MoveGroup(int direction) => Edit(() =>
    {
        var group = Place;
        if (_draft.MoveGroup(group, direction)) ShowPlaces(group + direction, SelectedTools);
        if (!(direction < 0 ? GroupUp : GroupDown).IsEnabled) FocusItem(PlaceList);
    });

    private void AddToolsClick(object sender, RoutedEventArgs args) => Edit(() =>
    {
        var place = Place;
        var choices = _tools.Values.Where(tool => _draft.IsHidden(tool.Name) || _draft.PlaceOf(tool.Name) != place)
            .OrderBy(tool => tool.Label, StringComparer.CurrentCultureIgnoreCase)
            .Select(tool => new RibbonToolChoice(tool, _draft.IsHidden(tool.Name) || _draft.PlaceOf(tool.Name) < 0
                ? Loc.T("Not on ribbon")
                : string.Format(CultureInfo.CurrentCulture, Loc.T("In {0}", "ribbon group"), _draft.Places[_draft.PlaceOf(tool.Name)].DisplayLabel))).ToArray();
        var picker = new RibbonToolPicker(_draft.Places[place].DisplayLabel, choices, _draft.Room(place)) { Owner = this };
        if (picker.ShowDialog() != true) return;
        var names = picker.Chosen;
        _draft.Add(names, place);
        ShowPlaces(place, names);
    });

    private void RemoveToolsClick(object sender, RoutedEventArgs args) => Edit(() =>
    {
        if (SelectedTools is not { Length: > 0 } names) return;
        _draft.Remove(names);
        ShowPlaces(Place);
        FocusItem(ToolItems);
    });

    private void ToolUpClick(object sender, RoutedEventArgs args) => MoveTool(-1);

    private void ToolDownClick(object sender, RoutedEventArgs args) => MoveTool(1);

    private void MoveTool(int direction) => Edit(() =>
    {
        if (SelectedTools is not [var name]) return;
        if (_draft.Move(name, direction)) ShowPlaces(Place, name);
        if (!(direction < 0 ? ToolUp : ToolDown).IsEnabled) FocusItem(ToolItems);
    });

    private void MoveToolsClick(object sender, RoutedEventArgs args)
    {
        if (SelectedTools is not { Length: > 0 } names) return;
        var from = Place;
        var menu = new ContextMenu { PlacementTarget = MoveTools, Placement = PlacementMode.Bottom };
        menu.Resources.MergedDictionaries.Add(Resources);
        for (var index = 0; index < _draft.Places.Count; index++)
        {
            if (index == from) continue;
            var destination = index;
            var place = _draft.Places[index];
            var label = $"{place.DisplayLabel}  {_draft.Count(index)} / {place.Capacity}";
            var item = new MenuItem { Header = label.Replace("_", "__"), IsEnabled = _draft.Room(index) >= names.Length };
            if (!item.IsEnabled) item.ToolTip = Loc.N("{1} has no room for {0} tool.", "{1} has no room for {0} tools.", names.Length, place.DisplayLabel);
            AutomationProperties.SetAutomationId(item, "RibbonLayout.MoveTo." + index);
            AutomationProperties.SetName(item, label);
            item.Click += (_, _) => Edit(() =>
            {
                _draft.MoveTo(names, destination);
                ShowPlaces(from);
                FocusItem(ToolItems);
            });
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = Loc.T("Add another group first"), IsEnabled = false });
        menu.IsOpen = true;
    }

    private void SaveClick(object sender, RoutedEventArgs args) => Edit(() =>
    {
        while (true)
        {
            try
            {
                new RibbonLayoutStore(MyTools.Store).Save(_draft.ToLayout(), _stamp, _draft.HiddenChanges(), _gate);
                DialogResult = true;
                return;
            }
            catch (RibbonLayoutChangedException changed)
            {
                if (!KitDialog.Show(Loc.T("The ribbon was changed elsewhere"),
                        Loc.T("Another window or another Revit saved a different ribbon layout while you were editing. " +
                            "Replace it with your layout, or cancel to keep editing. Close this window without saving to see the other layout."),
                        Loc.T("Replace with my layout"), this)) return;
                _stamp = changed.Stamp;
            }
            catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
            {
                Error.Text = Loc.F("The layout could not be saved, but some On ribbon switches may be. Try again. {0}", Loc.Message(exception.Message));
                return;
            }
        }
    });

    private static void FocusItem(ListBox list)
    {
        list.UpdateLayout();
        if ((list.SelectedItem ?? (list.Items.Count > 0 ? list.Items[0] : null)) is ListBoxItem item) item.Focus();
        else list.Focus();
    }
}
