using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using RevitModelMcp.Core.Connect;
using RevitModelMcp.Core.Updates;
using RevitModelMcp.Ui.Kit;
using Grid = System.Windows.Controls.Grid;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Connect;

/// <summary>Small modal dialog listing the supported AI apps with an honest state and an Add or Remove button each.</summary>
internal sealed class ConnectAiWindow : Window
{
    private readonly McpServerSpec? _spec = McpServerSpec.Resolve(
        McpServerSpec.BundledCandidates(
            System.IO.Path.GetDirectoryName(typeof(ConnectAiWindow).Assembly.Location),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
        System.IO.File.Exists,
        RevitModelMcp.Policy.PolicyProvider.Channel == UpdateChannel.Store);
    private readonly McpClientConfigurator? _configurator;
    private readonly IReadOnlyList<McpClientTarget> _targets = McpClientLocator.Discover(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), McpClientLocator.CodexHome);
    private readonly StackPanel _rows = new();
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly CheckBox _installSkill = new()
    {
        Content = new TextBlock { Text = ConnectText.InstallSkill, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 },
        IsChecked = true,
        Margin = new Thickness(0, 10, 0, 0)
    };
    private readonly StackPanel _checkResults = new();
    private TextBox? _command;
    private Button? _showCommand;
    private UIElement? _claudeCodeRow;
    private readonly Border _claudeCodeHeading = new();
    private readonly Button _claudeCodeConnect = new() { Content = ConnectText.Add, MinWidth = 80, Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
    // A Codex network folder is contacted only after the user asks, and never on the Revit thread.
    private readonly Dictionary<McpClientTarget, McpClientStatus> _networkStatuses = [];
    private readonly CancellationTokenSource _checkLifetime = new();
    // Only the operation that started last may change the message and the focus.
    private int _operation;
    private readonly Button _check = new() { Content = "Check connection", Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left };

    public ConnectAiWindow()
    {
        _configurator = _spec is null ? null : new McpClientConfigurator(spec: _spec);
        Title = ConnectText.Title;
        Icon = RevitModelMcp.Control.AppDialog.LoadAppIcon();
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        KitTheme.Apply(this);

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(Header());
        root.Children.Add(_rows);
        root.Children.Add(_installSkill);
        root.Children.Add(_message);
        root.Children.Add(_check);
        root.Children.Add(new ScrollViewer { Content = _checkResults, MaxHeight = 230, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        _check.Click += CheckConnectionAsync;
        Closed += (_, _) => _checkLifetime.Cancel();
        var close = new Button { Content = ConnectText.Close, MinWidth = 80, Padding = new Thickness(12, 4, 12, 4), IsCancel = true, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        close.Click += (_, _) => Close();
        root.Children.Add(close);
        Content = root;
        Refresh();
        if (_spec is not null) Loaded += async (_, _) => await ProbeClaudeCodeAsync();
    }

    private async void CheckConnectionAsync(object sender, RoutedEventArgs eventArgs)
    {
        _check.IsEnabled = false;
        _rows.IsEnabled = false;
        _checkResults.Children.Clear();
        ShowCheck(ConnectionCheck.LocalChannel(RevitModelMcp.Application.LocalChannelListening));
        try
        {
            var results = await Task.Run(() =>
            {
                var checks = new List<ConnectionCheckResult>
                {
                    ConnectionCheck.Server(_spec, _spec is not null && File.Exists(_spec.Command))
                };
                checks.AddRange(ConnectionCheck.Clients(_targets, _spec));
                return checks;
            });
            foreach (var result in results) ShowCheck(result);
            ShowCheck(await ConnectionServerProbe.CheckAsync(_spec, RevitModelMcp.Application.AddinVersion, _checkLifetime.Token));
            var note = new TextBlock
            {
                Text = "Revit access: this modal command cannot serve Revit requests; close this window and ask your AI app to call revit_ping.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            _checkResults.Children.Add(note);
        }
        finally
        {
            _check.IsEnabled = true;
            _rows.IsEnabled = true;
        }
    }

    private void ShowCheck(ConnectionCheckResult result)
    {
        var message = new TextBlock
        {
            Text = result.ToString(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        message.SetResourceReference(TextBlock.ForegroundProperty, result.Level switch
        {
            ConnectionCheckLevel.Ok => "Success",
            ConnectionCheckLevel.Warning => "Warning",
            ConnectionCheckLevel.NotConnected => "Muted",
            _ => "Error"
        });
        _checkResults.Children.Add(message);
    }

    private void Refresh()
    {
        _rows.Children.Clear();
        if (_spec is null || _configurator is null) return;
        var statuses = _targets.Where(target => !IsNetwork(target)).Select(_configurator.Inspect).Concat(_networkStatuses.Values).ToList();
        foreach (var status in statuses.Where(status => status.State != McpClientState.NotInstalled)) _rows.Children.Add(Row(status));
        foreach (var target in _targets.Where(target => IsNetwork(target) && !_networkStatuses.ContainsKey(target))) _rows.Children.Add(NetworkRow(target));
        _rows.Children.Add(_claudeCodeRow ??= ClaudeCodeRow());
        foreach (var status in statuses.Where(status => status.State == McpClientState.NotInstalled)) _rows.Children.Add(Row(status));
    }

    private UIElement Header()
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var intro = new TextBlock { Text = _spec is null ? ConnectText.BundledServerMissing : ConnectText.Intro(_spec), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(intro);
        if (_spec is null) return grid;
        var details = new TextBlock { Text = ConnectText.Details(_spec), TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0), Visibility = WpfVisibility.Collapsed };
        details.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        Grid.SetRow(details, 1);
        Grid.SetColumnSpan(details, 2);
        var toggle = new Button { Content = ConnectText.DetailsShow, Margin = new Thickness(12, 0, 0, 0) };
        toggle.SetResourceReference(StyleProperty, "TextLinkButton");
        toggle.Click += (_, _) =>
        {
            var show = details.Visibility != WpfVisibility.Visible;
            details.Visibility = show ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            toggle.Content = show ? ConnectText.DetailsHide : ConnectText.DetailsShow;
        };
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);
        grid.Children.Add(details);
        return grid;
    }

    private static UIElement Heading(string iconKey, BimAccent accent, string name, string? badge, string? badgeStyle, bool muted)
    {
        // A long name wraps, so the badge and the buttons are never cut off.
        var panel = new Grid { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = BimIconKit.CreateWpfIcon(iconKey, accent, 20);
        icon.Margin = new Thickness(0, 0, 10, 0);
        if (muted) icon.Opacity = 0.4;
        panel.Children.Add(icon);
        var title = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, muted ? "Muted" : "TextHeading");
        Grid.SetColumn(title, 1);
        panel.Children.Add(title);
        if (badge is not null)
        {
            var text = new TextBlock { Text = badge, VerticalAlignment = VerticalAlignment.Center };
            var border = new Border { Child = text, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            border.SetResourceReference(StyleProperty, badgeStyle!);
            Grid.SetColumn(border, 2);
            panel.Children.Add(border);
        }
        return panel;
    }

    private static string ClientIconKey(string id) => id switch
    {
        "claude-desktop" or "claude" => "client-claude",
        "cursor" => "client-cursor",
        "vscode" => "client-vscode",
        "codex" => "client-codex",
        "opencode" => "client-opencode",
        _ => "client-claude"
    };

    private static BimAccent ClientIconAccent(McpClientState state) => state switch
    {
        McpClientState.Configured => BimAccent.Emerald,
        McpClientState.NotConfigured or McpClientState.ConfiguredDifferentCommand => BimAccent.Blue,
        McpClientState.NotInstalled => BimAccent.Slate,
        _ => BimAccent.Amber
    };

    private static string BadgeStyle(McpClientState state) => state switch
    {
        McpClientState.Configured => "BadgeSuccess",
        McpClientState.NotConfigured => "BadgeInfo",
        McpClientState.ConfiguredDifferentCommand => "BadgeWarning",
        McpClientState.Unreadable => "BadgeError",
        _ => "BadgeNeutral"
    };

    private static bool IsNetwork(McpClientTarget target) => McpClientLocator.IsNetworkCodex(target, McpClientLocator.CodexHome);

    private UIElement NetworkRow(McpClientTarget target)
    {
        var details = Heading(ClientIconKey(target.Id), BimAccent.Slate, target.DisplayName, ConnectText.NetworkFolder, "BadgeNeutral", false);
        var line = Line(details, CheckNetworkButton(target));
        ((FrameworkElement)line).ToolTip = target.ConfigPath;
        return line;
    }

    private Button CheckNetworkButton(McpClientTarget target)
    {
        var check = new Button { Content = ConnectText.CheckNetwork, MinWidth = 80, Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
        check.Click += async (_, _) => await CheckNetworkAsync(target);
        return check;
    }

    private async Task CheckNetworkAsync(McpClientTarget target)
    {
        var operation = ++_operation;
        _message.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
        _message.Text = ConnectText.Checking;
        _rows.IsEnabled = _check.IsEnabled = false;
        try { _networkStatuses[target] = await Task.Run(() => _configurator!.Inspect(target)); }
        finally { _rows.IsEnabled = _check.IsEnabled = true; }
        if (operation == _operation) _message.Text = string.Empty;
        Refresh();
    }

    private UIElement Row(McpClientStatus status)
    {
        var target = status.Target;
        var details = Heading(ClientIconKey(target.Id), ClientIconAccent(status.State), target.DisplayName,
            ConnectText.State(status.State), BadgeStyle(status.State), status.State == McpClientState.NotInstalled);
        // The share may only be offline, so the check can be repeated.
        if (status.State is McpClientState.NotInstalled or McpClientState.Unreadable && IsNetwork(target))
            return WithTip(Line(details, CheckNetworkButton(target)), status, target);
        var configured = status.State is McpClientState.Configured or McpClientState.ConfiguredDifferentCommand;
        var button = new Button
        {
            Content = configured ? ConnectText.Remove : ConnectText.Add,
            MinWidth = 80,
            Padding = new Thickness(10, 3, 10, 3),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = status.State is McpClientState.NotConfigured or McpClientState.Configured or McpClientState.ConfiguredDifferentCommand
        };
        button.Click += async (_, _) => await ApplyAsync(target, configured ? Change.Remove : Change.Add);
        if (status.State != McpClientState.ConfiguredDifferentCommand) return WithTip(Line(details, button), status, target);
        var update = new Button
        {
            Content = ConnectText.Update,
            MinWidth = 80,
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        update.Click += async (_, _) => await ApplyAsync(target, Change.Update);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(update);
        buttons.Children.Add(button);
        return WithTip(Line(details, buttons), status, target);
    }

    private static UIElement WithTip(UIElement line, McpClientStatus status, McpClientTarget target)
    {
        ((FrameworkElement)line).ToolTip = status.State == McpClientState.Unreadable && status.Detail is not null
            ? $"{target.ConfigPath}\n{status.Detail}"
            : target.ConfigPath;
        return line;
    }

    private UIElement ClaudeCodeRow()
    {
        ShowClaudeCodeState(null);
        _claudeCodeConnect.IsEnabled = false;
        _command = new TextBox
        {
            Text = _spec!.ClaudeCodeCommand,
            IsReadOnly = true,
            FontSize = 11.5,
            Margin = new Thickness(30, 0, 0, 10),
            TextWrapping = TextWrapping.Wrap,
            Visibility = WpfVisibility.Collapsed
        };
        _command.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont");
        var command = _command;
        _claudeCodeConnect.Click += async (_, _) => await ConnectClaudeCodeAsync();
        var copy = new Button { Content = ConnectText.CopyCommand, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        copy.SetResourceReference(StyleProperty, "TextLinkButton");
        copy.Click += async (_, _) => await CopyAsync(copy);
        var show = new Button { Content = ConnectText.ShowCommand, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        show.SetResourceReference(StyleProperty, "TextLinkButton");
        show.Click += (_, _) =>
        {
            var visible = command.Visibility != WpfVisibility.Visible;
            command.Visibility = visible ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            show.Content = visible ? ConnectText.HideCommand : ConnectText.ShowCommand;
        };
        _showCommand = show;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(show);
        buttons.Children.Add(copy);
        buttons.Children.Add(_claudeCodeConnect);
        var line = Line(_claudeCodeHeading, buttons);
        ((FrameworkElement)line).Margin = new Thickness(0, 0, 0, 4);
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 6), ToolTip = ConnectText.ClaudeCodeHint };
        panel.Children.Add(line);
        panel.Children.Add(command);
        return panel;
    }

    private void ShowClaudeCodeState(McpClientState? state) =>
        _claudeCodeHeading.Child = state is { } known
            ? Heading("client-claude-code", ClientIconAccent(known), ConnectText.ClaudeCode,
                ConnectText.ClaudeCodeState(known), BadgeStyle(known), known == McpClientState.NotInstalled)
            : Heading("client-claude-code", BimAccent.Slate, ConnectText.ClaudeCode, null, null, false);

    private InstallerConnect ClaudeCodeInstaller() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        _spec!, Environment.GetEnvironmentVariable("PATH"), codexHome: McpClientLocator.CodexHome);

    private async Task ProbeClaudeCodeAsync()
    {
        try
        {
            // PATH can contain many folders.
            var executable = await Task.Run(() => ClaudeCodeInstaller().ClaudeExecutable);
            ShowClaudeCodeState(executable is null ? McpClientState.NotInstalled : McpClientState.NotConfigured);
            _claudeCodeConnect.IsEnabled = executable is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The state stays unknown; Connect repeats the lookup and shows the reason.
            _claudeCodeConnect.IsEnabled = true;
            PluginLog.Warn($"Connect AI app: Claude Code lookup failed. {exception.GetType().Name}.");
        }
    }

    private async Task ConnectClaudeCodeAsync()
    {
        var operation = ++_operation;
        _claudeCodeConnect.IsEnabled = false;
        _message.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
        _message.Text = ConnectText.Connecting;
        string result;
        try
        {
            result = await Task.Run(() => ClaudeCodeInstaller().ConnectClaudeCode());
            if (!result.StartsWith("Failed", StringComparison.Ordinal))
            {
                ShowClaudeCodeState(McpClientState.Configured);
                if (_installSkill.IsChecked == true) result += SkillNote("claude");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            result = "Failed: " + exception.Message;
        }
        var failed = result.StartsWith("Failed", StringComparison.Ordinal);
        PluginLog.Info($"Connect AI app: Claude Code connect. Failed={failed}.");
        _claudeCodeConnect.IsEnabled = failed;
        if (operation != _operation) return;
        _message.SetResourceReference(TextBlock.ForegroundProperty, failed ? "Error" : "TextBody");
        _message.Text = result;
    }

    private static string SkillNote(string client)
    {
        var skill = new AgentSkillInstaller(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), McpClientLocator.CodexHome).Install(client);
        PluginLog.Info($"Connect AI app: agent skill for '{client}'. Status={skill.Status}.");
        return " " + AgentSkillInstaller.Describe(skill);
    }

    private static string? SkillClient(string targetId) => targetId switch
    {
        "cursor" => "cursor",
        "codex" => "codex",
        "vscode" => "vscode",
        _ => null
    };

    private static UIElement Line(UIElement details, UIElement button)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(button, 1);
        ((FrameworkElement)button).Margin = new Thickness(12, 0, 0, 0);
        grid.Children.Add(details);
        grid.Children.Add(button);
        return grid;
    }

    private enum Change { Add, Update, Remove }

    private async Task ApplyAsync(McpClientTarget target, Change kind)
    {
        if (_configurator is null) return;
        var operation = ++_operation;
        var skillClient = kind != Change.Remove && _installSkill.IsChecked == true ? SkillClient(target.Id) : null;
        string message;
        var failed = false;
        try
        {
            if (IsNetwork(target))
            {
                _message.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
                _message.Text = ConnectText.Checking;
                _rows.IsEnabled = _check.IsEnabled = false;
                try
                {
                    message = await Task.Run(() => Write(_configurator, target, kind, skillClient));
                    _networkStatuses[target] = await Task.Run(() => _configurator.Inspect(target));
                }
                finally { _rows.IsEnabled = _check.IsEnabled = true; }
            }
            else message = Write(_configurator, target, kind, skillClient);
        }
        catch (McpConfigException exception)
        {
            failed = true;
            message = ConnectText.Failed(target.DisplayName, exception.Message);
            PluginLog.Warn($"Connect AI app failed for '{target.Id}'.");
        }
        if (operation == _operation)
        {
            _message.SetResourceReference(TextBlock.ForegroundProperty, failed ? "Error" : "TextBody");
            _message.Text = message;
        }
        Refresh();
    }

    /// <summary>Changes the settings of one app and returns the message to show. Touches no controls, so it can run on any thread.</summary>
    private static string Write(McpClientConfigurator configurator, McpClientTarget target, Change kind, string? skillClient)
    {
        var change = kind switch
        {
            Change.Add => configurator.Add(target),
            Change.Update => configurator.Update(target),
            _ => configurator.Remove(target)
        };
        var message = !change.Changed
            ? ConnectText.Unchanged(target.DisplayName)
            : kind switch
            {
                Change.Add => ConnectText.Added(target.DisplayName, change.BackupPath),
                Change.Update => ConnectText.Updated(target.DisplayName, change.BackupPath),
                _ => ConnectText.Removed(target.DisplayName, change.BackupPath)
            };
        if (skillClient is not null) message += SkillNote(skillClient);
        PluginLog.Info($"Connect AI app: {kind.ToString().ToLowerInvariant()} for '{target.Id}'. Changed={change.Changed}.");
        return message;
    }

    /// <summary>Copies on its own STA thread because WPF blocks the calling thread for seconds while the clipboard is busy.</summary>
    private static Task<bool> SetClipboardAsync(string text)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Clipboard.SetText(text);
                completion.SetResult(true);
            }
            catch (Exception exception)
            {
                // An exception that leaves this thread would end the Revit process.
                PluginLog.Warn($"Connect AI app: copy failed. {exception.GetType().Name}.");
                completion.SetResult(false);
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private async Task CopyAsync(Button button)
    {
        var operation = ++_operation;
        button.IsEnabled = false;
        var copied = await SetClipboardAsync(_spec!.ClaudeCodeCommand);
        button.IsEnabled = true;
        if (operation != _operation) return;
        if (copied)
        {
            _message.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
            _message.Text = ConnectText.Copied;
            return;
        }
        if (_command is not null)
        {
            _command.Visibility = WpfVisibility.Visible;
            if (_showCommand is not null) _showCommand.Content = ConnectText.HideCommand;
            _command.Focus();
            _command.SelectAll();
        }
        _message.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        _message.Text = ConnectText.CopyFailed;
    }
}
