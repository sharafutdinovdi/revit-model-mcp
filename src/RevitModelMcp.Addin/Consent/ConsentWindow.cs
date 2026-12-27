using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.Consent;

internal sealed class ConsentWindow : Window
{
    private readonly Stopwatch _foreground = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly PhysicalApprovalButton _approve;
    private readonly TextBlock _remaining;
    private readonly Button _deny;

    internal ConsentWindow(string heading, string details, string? source, string action, DateTimeOffset deadline,
        IntPtr ownerHandle, Window? owner = null, Action? poll = null)
    {
        Title = "Model MCP";
        Icon = AppDialog.LoadAppIcon();
        Width = 780;
        Height = source is null ? 420 : 590;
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
        title.Children.Add(KitTheme.Heading(Loc.Message(heading), 22));
        header.Children.Add(title);
        var warning = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 12, 0, 12),
            CornerRadius = new CornerRadius(4),
            Child = new TextBlock
            {
                Text = Loc.T("Code is not sandboxed. It runs with your Windows permissions. Revit rollback cannot undo file, process, network, or explicit save effects."),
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
            Content = Loc.Message(action),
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
        var body = new DockPanel();
        var facts = new ScrollViewer
        {
            MaxHeight = source is null ? 180 : 148,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = Loc.Message(details), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 8) }
        };
        DockPanel.SetDock(facts, Dock.Top);
        body.Children.Add(facts);
        if (source is not null)
        {
            CodeSource.ValidateDisplayText(source);
            var viewer = new CodeDiffViewer();
            viewer.SetCSharpSource(source);
            body.Children.Add(viewer);
        }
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
