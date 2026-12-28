using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using RevitModelMcp.Core.Connect;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Grid = System.Windows.Controls.Grid;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Connect;

/// <summary>The card of one app: logo, name, one button, a menu, and the result of the last action.</summary>
internal sealed class ConnectAppRow : Border
{
    private readonly TextBlock _description = Text("Caption");
    private readonly Button _action = new() { MinWidth = 86, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _more = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Visibility = WpfVisibility.Hidden };
    private readonly StackPanel _result = new();
    private readonly Border _resultFrame;
    private ConnectRow _row = new(ConnectRowAction.None, [], []);

    internal ConnectAppRow(ConnectApp app)
    {
        Snapshot = new ConnectAppSnapshot(app, [], false, [], null);
        SetResourceReference(StyleProperty, "Card");
        Padding = new Thickness(16, 12, 14, 12);
        Margin = new Thickness(0, 0, 0, 8);
        AutomationProperties.SetName(this, app.Name);

        var name = Text("SectionHeading");
        name.Text = app.Name;
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 12, 0) };
        names.Children.Add(name);
        names.Children.Add(_description);

        _action.SetResourceReference(StyleProperty, "PrimaryButton");
        _action.Click += (_, _) =>
        {
            if (IsBusy) return;
            if (_row.Action == ConnectRowAction.Check) CheckRequested?.Invoke(this);
            else ChangeRequested?.Invoke(this, _row.Change, _row.Targets);
        };
        _more.SetResourceReference(StyleProperty, "IconButton");
        _more.ToolTip = ConnectText.MoreActions;
        AutomationProperties.SetName(_more, ConnectText.MoreActionsName(app.Name));
        var dots = new Path { Data = Geometry.Parse("M3,8 L3,8.01 M8,8 L8,8.01 M13,8 L13,8.01"), Width = 16, Height = 16, StrokeThickness = 2.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        dots.SetResourceReference(Shape.StrokeProperty, "Muted");
        _more.Content = dots;
        _more.Click += (_, _) => OpenMenu();

        _resultFrame = new Border { Child = _result, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 10, 0, 0), Margin = new Thickness(14, 10, 0, 0) };
        _resultFrame.SetResourceReference(BorderBrushProperty, "Border");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(AppLogo.Create(app.Id));
        Grid.SetColumn(names, 1);
        grid.Children.Add(names);
        Grid.SetColumn(_action, 2);
        grid.Children.Add(_action);
        Grid.SetColumn(_more, 3);
        grid.Children.Add(_more);
        Grid.SetRow(_resultFrame, 1);
        Grid.SetColumn(_resultFrame, 1);
        Grid.SetColumnSpan(_resultFrame, 3);
        grid.Children.Add(_resultFrame);
        Child = grid;
    }

    /// <summary>The main button or Disconnect was pressed for the given parts.</summary>
    internal event Action<ConnectAppRow, ConnectChange, IReadOnlyList<McpClientTarget>>? ChangeRequested;

    /// <summary>The user asked to look into the network folder.</summary>
    internal event Action<ConnectAppRow>? CheckRequested;

    /// <summary>The user asked to open a settings file.</summary>
    internal event Action<string>? OpenRequested;

    /// <summary>The user asked to see a file in its folder.</summary>
    internal event Action<string>? RevealRequested;

    internal ConnectAppSnapshot Snapshot { get; private set; }

    internal bool IsBusy { get; private set; }

    /// <summary>Shows that work is running. The pressed button stays enabled, because a disabled one loses the keyboard focus.</summary>
    /// <param name="text">The visible text.</param>
    /// <param name="accessibleName">The text with the name of the app, for screen readers.</param>
    internal void ShowBusy(string text, string accessibleName)
    {
        IsBusy = true;
        _more.Opacity = 0.55;
        if (_action.Visibility == WpfVisibility.Visible)
        {
            SetAction(text, accessibleName);
            _action.Opacity = 0.55;
            return;
        }
        _result.Children.Clear();
        AddLine(new ConnectRowLine(text, ConnectRowTone.Neutral), true);
    }

    /// <summary>Shows a new state and keeps the keyboard focus in the row.</summary>
    internal void Show(ConnectAppSnapshot snapshot, ConnectRow row, bool announce)
    {
        var hadFocus = IsKeyboardFocusWithin;
        IsBusy = false;
        Snapshot = snapshot;
        _row = row;
        _description.Text = snapshot.App.Description;
        _action.Opacity = _more.Opacity = 1;
        _action.Visibility = row.Action == ConnectRowAction.None ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        var name = snapshot.App.Name;
        var (action, accessibleName) = row.Action switch
        {
            ConnectRowAction.Update when row.ConnectsMissing => (ConnectText.ConnectAndUpdate, ConnectText.ConnectAndUpdateName(name)),
            ConnectRowAction.Update => (ConnectText.Update, ConnectText.UpdateName(name)),
            ConnectRowAction.TryAgain => (ConnectText.TryAgain, ConnectText.TryAgainName(name)),
            ConnectRowAction.Check => (ConnectText.Check, ConnectText.CheckName(name)),
            _ => (ConnectText.Connect, ConnectText.ConnectName(name))
        };
        SetAction(action, accessibleName);
        // Hidden and not collapsed, so the main buttons of all rows stay in one column.
        _more.Visibility = row.CanDisconnect || row.Detail is not null || snapshot.Backup is not null ? WpfVisibility.Visible : WpfVisibility.Hidden;

        _result.Children.Clear();
        foreach (var line in row.Lines) AddLine(line, announce);
        if (row.AskQuestion) AddQuestion();
        if (row.Detail is not null) AddDetails(row.Detail);
        _resultFrame.Visibility = _result.Children.Count == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;

        if (!hadFocus || (Keyboard.FocusedElement is UIElement { IsVisible: true } focused && IsAncestorOf(focused))) return;
        if (_action.Visibility == WpfVisibility.Visible) _action.Focus();
        else if (_more.Visibility == WpfVisibility.Visible) _more.Focus();
        else MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
    }

    private void SetAction(string text, string accessibleName)
    {
        _action.Content = text;
        AutomationProperties.SetName(_action, accessibleName);
    }

    private void OpenMenu()
    {
        if (IsBusy) return;
        var menu = new ContextMenu { PlacementTarget = _more, Placement = PlacementMode.Bottom };
        menu.Resources.MergedDictionaries.Add(Window.GetWindow(this)!.Resources);
        if (_row.CanDisconnect)
            Add(ConnectText.Disconnect, () => ChangeRequested?.Invoke(this, ConnectChange.Disconnect, Snapshot.App.Parts));
        foreach (var part in Snapshot.SettingsFiles)
            Add(Snapshot.SettingsFiles.Count == 1 ? ConnectText.OpenSettings : ConnectText.OpenSettingsOf(part.DisplayName),
                () => OpenRequested?.Invoke(part.ConfigPath));
        if (Snapshot.Backup is { } backup) Add(ConnectText.ShowBackup, () => RevealRequested?.Invoke(backup.Path));
        menu.IsOpen = menu.Items.Count != 0;

        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private void AddLine(ConnectRowLine line, bool announce)
    {
        _resultFrame.Visibility = WpfVisibility.Visible;
        var brush = line.Tone switch
        {
            ConnectRowTone.Success => "Success",
            ConnectRowTone.Warning => "Warning",
            ConnectRowTone.Error => "Error",
            _ => "Muted"
        };
        var text = Text("BodyText");
        text.Text = line.Text;
        text.SetResourceReference(TextBlock.ForegroundProperty, brush);
        if (line.Tone != ConnectRowTone.Neutral) text.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);

        var panel = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (line.Tone != ConnectRowTone.Neutral)
        {
            var glyph = new Path { Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Top };
            glyph.SetResourceReference(StyleProperty, "KitGlyph");
            glyph.SetResourceReference(Shape.StrokeProperty, brush);
            if (line.Tone == ConnectRowTone.Success) glyph.Data = Geometry.Parse("M2,7 L6,11 13,3");
            else glyph.SetResourceReference(Path.DataProperty, "Icon.Warning");
            panel.Children.Add(glyph);
        }
        Grid.SetColumn(text, 1);
        panel.Children.Add(text);
        _result.Children.Add(panel);
        if (announce) UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void AddQuestion()
    {
        var text = Text("BodyText");
        text.Text = ConnectText.ThenAsk(ConnectRow.Question);
        text.VerticalAlignment = VerticalAlignment.Center;
        var copy = new Button { Content = ConnectText.Copy, Margin = new Thickness(8, 0, 0, 0) };
        copy.SetResourceReference(StyleProperty, "TextLinkButton");
        AutomationProperties.SetName(copy, ConnectText.CopyQuestion);
        var line = new WrapPanel { Margin = new Thickness(24, 0, 0, 0) };
        line.Children.Add(text);
        line.Children.Add(copy);
        var fallback = new CopyFallback(ConnectRow.Question) { Margin = new Thickness(24, 4, 0, 0) };
        copy.Click += async (_, _) =>
        {
            if (!await fallback.CopyAsync(copy)) return;
            copy.Content = ConnectText.Copied;
            AutomationProperties.SetName(copy, ConnectText.Copied);
        };
        _result.Children.Add(line);
        _result.Children.Add(fallback);
    }

    private void AddDetails(string detail)
    {
        var box = CopyFallback.ReadOnlyBox(detail, ConnectText.ErrorDetails);
        box.Margin = new Thickness(24, 4, 0, 0);
        box.MaxHeight = 140;
        box.Visibility = WpfVisibility.Collapsed;
        var toggle = new Button { Content = ConnectText.ShowDetails, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(16, 0, 0, 0) };
        toggle.SetResourceReference(StyleProperty, "TextLinkButton");
        toggle.Click += (_, _) =>
        {
            var show = box.Visibility != WpfVisibility.Visible;
            box.Visibility = show ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            toggle.Content = show ? ConnectText.HideDetails : ConnectText.ShowDetails;
        };
        _result.Children.Add(toggle);
        _result.Children.Add(box);
    }

    private static TextBlock Text(string style)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(StyleProperty, style);
        return text;
    }
}
