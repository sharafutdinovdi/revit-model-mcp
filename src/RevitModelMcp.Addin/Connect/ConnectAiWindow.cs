using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using RevitModelMcp.Core.Connect;
using RevitModelMcp.Core.Updates;
using RevitModelMcp.Ui.Kit;
using Grid = System.Windows.Controls.Grid;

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
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    private readonly StackPanel _rows = new();
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly CheckBox _installSkill = new()
    {
        Content = new TextBlock { Text = ConnectText.InstallSkill, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 },
        IsChecked = true,
        Margin = new Thickness(0, 10, 0, 0)
    };
    private readonly StackPanel _checkResults = new();
    private readonly CancellationTokenSource _checkLifetime = new();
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
        root.Children.Add(new TextBlock { Text = _spec is null ? ConnectText.BundledServerMissing : ConnectText.Intro(_spec), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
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
            ShowCheck(new("Revit access", ConnectionCheckLevel.Warning,
                "This modal command cannot serve Revit requests; close this window and ask your AI app to call revit_ping."));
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
            _ => "Error"
        });
        _checkResults.Children.Add(message);
    }

    private void Refresh()
    {
        _rows.Children.Clear();
        if (_spec is null || _configurator is null) return;
        foreach (var target in _targets) _rows.Children.Add(Row(_configurator.Inspect(target)));
        _rows.Children.Add(ClaudeCodeRow());
    }

    private UIElement Row(McpClientStatus status)
    {
        var target = status.Target;
        var details = new StackPanel();
        var heading = new TextBlock { Text = target.DisplayName, FontWeight = FontWeights.SemiBold };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextHeading");
        details.Children.Add(heading);
        var state = new TextBlock { Text = ConnectText.State(status.State) };
        state.SetResourceReference(TextBlock.ForegroundProperty, StateToken(status.State));
        details.Children.Add(state);
        var path = new TextBlock
        {
            Text = status.State == McpClientState.Unreadable && status.Detail is not null ? status.Detail : target.ConfigPath,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = target.ConfigPath
        };
        path.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        details.Children.Add(path);
        var configured = status.State is McpClientState.Configured or McpClientState.ConfiguredDifferentCommand;
        var button = new Button
        {
            Content = configured ? ConnectText.Remove : ConnectText.Add,
            MinWidth = 92,
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = status.State is McpClientState.NotConfigured or McpClientState.Configured or McpClientState.ConfiguredDifferentCommand
        };
        button.Click += (_, _) => Apply(target, configured ? Change.Remove : Change.Add);
        if (status.State != McpClientState.ConfiguredDifferentCommand) return Line(details, button);
        var update = new Button
        {
            Content = ConnectText.Update,
            MinWidth = 92,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        update.Click += (_, _) => Apply(target, Change.Update);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(update);
        buttons.Children.Add(button);
        return Line(details, buttons);
    }

    private UIElement ClaudeCodeRow()
    {
        var details = new StackPanel();
        var heading = new TextBlock { Text = ConnectText.ClaudeCode, FontWeight = FontWeights.SemiBold };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextHeading");
        details.Children.Add(heading);
        var hint = new TextBlock { Text = ConnectText.ClaudeCodeHint, TextWrapping = TextWrapping.Wrap };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        details.Children.Add(hint);
        var command = new TextBox
        {
            Text = _spec!.ClaudeCodeCommand,
            IsReadOnly = true,
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        command.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont");
        details.Children.Add(command);
        var connect = new Button { Content = ConnectText.Add, MinWidth = 92, Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        connect.Click += async (_, _) => await ConnectClaudeCodeAsync(connect);
        var copy = new Button { Content = ConnectText.CopyCommand, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        copy.SetResourceReference(StyleProperty, "TextLinkButton");
        copy.Click += (_, _) => Copy();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(copy);
        buttons.Children.Add(connect);
        return Line(details, buttons);
    }

    private async Task ConnectClaudeCodeAsync(Button button)
    {
        button.IsEnabled = false;
        _message.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
        _message.Text = ConnectText.Connecting;
        string result;
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var path = Environment.GetEnvironmentVariable("PATH");
            result = await Task.Run(() => new InstallerConnect(appData, localAppData, home, _spec!, path).ConnectClaudeCode());
            if (!result.StartsWith("Failed", StringComparison.Ordinal)) result += SkillNote("claude");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            result = "Failed: " + exception.Message;
        }
        var failed = result.StartsWith("Failed", StringComparison.Ordinal);
        _message.SetResourceReference(TextBlock.ForegroundProperty, failed ? "Error" : "TextBody");
        _message.Text = result;
        PluginLog.Info($"Connect AI app: Claude Code connect. Failed={failed}.");
        button.IsEnabled = true;
    }

    private string SkillNote(string client)
    {
        if (_installSkill.IsChecked != true) return string.Empty;
        var skill = new AgentSkillInstaller(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Install(client);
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
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(button, 1);
        ((FrameworkElement)button).Margin = new Thickness(12, 0, 0, 0);
        grid.Children.Add(details);
        grid.Children.Add(button);
        return grid;
    }

    private enum Change { Add, Update, Remove }

    private void Apply(McpClientTarget target, Change kind)
    {
        if (_configurator is null) return;
        try
        {
            var change = kind switch
            {
                Change.Add => _configurator.Add(target),
                Change.Update => _configurator.Update(target),
                _ => _configurator.Remove(target)
            };
            _message.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
            _message.Text = !change.Changed
                ? ConnectText.Unchanged(target.DisplayName)
                : kind switch
                {
                    Change.Add => ConnectText.Added(target.DisplayName, change.BackupPath),
                    Change.Update => ConnectText.Updated(target.DisplayName, change.BackupPath),
                    _ => ConnectText.Removed(target.DisplayName, change.BackupPath)
                };
            if (kind != Change.Remove && SkillClient(target.Id) is { } skillClient) _message.Text += SkillNote(skillClient);
            PluginLog.Info($"Connect AI app: {kind.ToString().ToLowerInvariant()} for '{target.Id}'. Changed={change.Changed}.");
        }
        catch (McpConfigException exception)
        {
            _message.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            _message.Text = ConnectText.Failed(target.DisplayName, exception.Message);
            PluginLog.Warn($"Connect AI app failed for '{target.Id}'.");
        }
        Refresh();
    }

    private void Copy()
    {
        try
        {
            Clipboard.SetText(_spec!.ClaudeCodeCommand);
            _message.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
            _message.Text = ConnectText.Copied;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            _message.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            _message.Text = ConnectText.CopyFailed;
        }
    }

    private static string StateToken(McpClientState state) => state switch
    {
        McpClientState.Configured => "Success",
        McpClientState.ConfiguredDifferentCommand or McpClientState.NotConfigured => "Warning",
        McpClientState.Unreadable => "Error",
        _ => "Muted"
    };
}
