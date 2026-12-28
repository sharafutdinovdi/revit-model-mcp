using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Ui.Kit;
using TextElement = System.Windows.Documents.TextElement;

namespace RevitModelMcp.Consent;

internal sealed class ConsentWindow : Window
{
    private readonly Stopwatch _foreground = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly PhysicalApprovalButton _approve;
    private readonly TextBlock _remaining;
    private readonly Button _deny;

    internal ConsentWindow(ConsentReview review, DateTimeOffset deadline, IntPtr ownerHandle, Window? owner = null, Action? poll = null)
    {
        var hasCode = review.Source is not null || review.Changes.Count != 0;
        Title = review.Heading;
        Icon = AppDialog.LoadAppIcon();
        Width = 780;
        Height = hasCode ? 640 : 420;
        MinWidth = 520;
        MinHeight = 420;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (owner is not null) Owner = owner;
        else new WindowInteropHelper(this).Owner = ownerHandle;
        HouseTheme.Attach(this);

        var layout = new DockPanel { Margin = new Thickness(20, 12, 20, 8) };
        var header = new StackPanel();
        var title = new DockPanel();
        var iconHost = new ContentControl { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Focusable = false };
        void RefreshIcon() => iconHost.Content = BimIconKit.CreateWpfIcon("qa-shield", BimAccent.Amber, 25);
        RefreshIcon();
        KitTheme.ThemeChanged += RefreshIcon;
        title.Children.Add(iconHost);
        title.Children.Add(KitTheme.Heading(review.Heading, 22));
        header.Children.Add(title);
        if (review.ModelLine is not null)
            header.Children.Add(new TextBlock
            {
                Text = review.ModelLine,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
        var warning = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 12, 0, 12),
            CornerRadius = new CornerRadius(4),
            Child = new TextBlock
            {
                Text = review.Warning,
                TextWrapping = TextWrapping.Wrap
            }
        };
        warning.SetResourceReference(Border.BackgroundProperty, "WarningBg");
        ((FrameworkElement)warning.Child).SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        header.Children.Add(warning);
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
        _remaining = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        _remaining.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(_remaining, Dock.Left);
        footer.Children.Add(_remaining);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        _deny = new Button { Content = Loc.T("Deny"), IsDefault = true, MinWidth = 72, Style = (Style)FindResource("SecondaryButton") };
        _deny.Click += (_, _) => Close();
        _approve = new PhysicalApprovalButton
        {
            Content = review.Verb,
            IsEnabled = false,
            MinHeight = 32,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)FindResource("PrimaryButton")
        };
        _approve.Click += (_, _) =>
        {
            if (!CanApprove(deadline)) return;
            Approved = true;
            Close();
        };
        buttons.Children.Add(_deny);
        buttons.Children.Add(_approve);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        if (review.Remembered)
        {
            var remembered = new TextBlock
            {
                Text = Loc.T("Revit will not ask again for this version of the tool until you close Revit."),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 12, 0, 0)
            };
            DockPanel.SetDock(remembered, Dock.Bottom);
            layout.Children.Add(remembered);
        }
        var body = new DockPanel();
        var facts = new ScrollViewer
        {
            MaxHeight = hasCode ? 160 : 180,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = Facts(review.Facts)
        };
        DockPanel.SetDock(facts, Dock.Top);
        body.Children.Add(facts);
        if (review.Source is not null)
        {
            CodeSource.ValidateDisplayText(review.Source);
            var viewer = new CodeDiffViewer();
            viewer.SetCSharpSource(review.Source);
            body.Children.Add(viewer);
        }
        else if (review.Changes.Count != 0) AddChanges(body, review.Changes);
        layout.Children.Add(body);
        Content = layout;
        Loaded += (_, _) => _deny.Focus();
        Activated += (_, _) => _foreground.Restart();
        Deactivated += (_, _) => { _foreground.Reset(); _approve.IsEnabled = false; };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            Close();
        };
        var nextPoll = DateTimeOffset.UtcNow.AddSeconds(1);
        _timer.Tick += (_, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            if (poll is not null && now >= nextPoll)
            {
                nextPoll = now.AddSeconds(1);
                poll();
            }
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) { Expired = true; Close(); return; }
            _approve.IsEnabled = CanApprove(deadline);
            _remaining.Text = Loc.F("Time remaining: {0}", remaining.ToString(@"mm\:ss", CultureInfo.CurrentCulture));
        };
        Closed += (_, _) => { _timer.Stop(); KitTheme.ThemeChanged -= RefreshIcon; };
        _timer.Start();
    }

    internal bool Approved { get; private set; }
    internal bool Expired { get; private set; }

    private static StackPanel Facts(IReadOnlyList<ConsentFact> facts)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 8, 8) };
        foreach (var fact in facts)
        {
            var line = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            line.Inlines.Add(new Run(fact.Value is null || fact.IsBlock ? fact.Label : fact.Label + ": "));
            panel.Children.Add(line);
            if (fact.Value is null) continue;
            if (!fact.IsBlock)
            {
                line.Inlines.Add(Code(new Run(fact.Value)));
                continue;
            }
            // The indent keeps lines inside a value apart from the labels that Model MCP writes.
            panel.Children.Add(new TextBlock(Code(new Run(fact.Value)))
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16, 0, 0, 8)
            });
        }
        return panel;

        static Run Code(Run run)
        {
            run.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
            return run;
        }
    }

    private static void AddChanges(DockPanel body, IReadOnlyList<ConsentChange> changes)
    {
        foreach (var change in changes)
        {
            CodeSource.ValidateDisplayText(change.Before ?? "");
            CodeSource.ValidateDisplayText(change.After ?? "");
        }
        var viewer = new CodeDiffViewer();
        void Show(ConsentChange change)
        {
            if (change is { Before: null, After: not null }) viewer.SetCSharpSource(change.After);
            else viewer.ShowChanges(change.Before ?? "", change.After ?? "");
        }
        var picker = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var change in changes) picker.Items.Add(new ComboBoxItem { Content = change.Name });
        AutomationProperties.SetName(picker, Loc.F("Code ({0})", changes.Count));
        picker.SelectionChanged += (_, _) => Show(changes[picker.SelectedIndex]);
        picker.SelectedIndex = 0;
        DockPanel.SetDock(picker, Dock.Top);
        body.Children.Add(picker);
        body.Children.Add(viewer);
    }

    private bool CanApprove(DateTimeOffset deadline) => IsActive && _foreground.ElapsedMilliseconds >= 1500 && DateTimeOffset.UtcNow < deadline;
}

internal sealed class PhysicalApprovalButton : Button
{
    private bool _input;

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    protected override void OnClick()
    {
        if (_input) base.OnClick();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        _input = IsPressed;
        try { base.OnMouseLeftButtonUp(args); }
        finally { _input = false; }
    }

    protected override void OnKeyDown(KeyEventArgs args)
    {
        _input = IsKeyboardFocused && !args.IsRepeat && args.Key is Key.Enter or Key.Space;
        try { base.OnKeyDown(args); }
        finally { _input = false; }
    }

    protected override void OnKeyUp(KeyEventArgs args)
    {
        _input = IsKeyboardFocused && IsPressed && args.Key == Key.Space;
        try { base.OnKeyUp(args); }
        finally { _input = false; }
    }
}
