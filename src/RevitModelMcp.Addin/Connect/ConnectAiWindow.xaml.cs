using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Connect;
using RevitModelMcp.Core.Updates;
using Grid = System.Windows.Controls.Grid;
using Point = System.Windows.Point;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Connect;

/// <summary>Modal window with one card per AI app found on this computer and one button to connect it.</summary>
internal partial class ConnectAiWindow : Window
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private readonly McpServerSpec? _spec = McpServerSpec.Resolve(
        McpServerSpec.BundledCandidates(
            Path.GetDirectoryName(typeof(ConnectAiWindow).Assembly.Location),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
        File.Exists,
        Policy.PolicyProvider.Channel == UpdateChannel.Store);
    private readonly ConnectQueue _queue = new();
    private readonly CopyFallback? _commandFallback;
    private AppConnector? _connector;
    private IReadOnlyList<ConnectApp> _apps = [];
    private bool _testing;

    public ConnectAiWindow()
    {
        InitializeComponent();
        Icon = AppDialog.LoadAppIcon();
        HouseTheme.Attach(this);
        Title = ConnectText.Title;
        Lead.Text = _spec is null ? ConnectText.BundledServerMissing : ConnectText.Lead;
        Status.Text = ConnectText.Looking;
        Advanced.Header = ConnectText.Advanced;
        InstallSkillText.Text = ConnectText.InstallSkill;
        Test.Content = ConnectText.CheckSetup;
        CloseButton.Content = ConnectText.Close;
        if (_spec is null)
        {
            InstallSkill.Visibility = ServerTools.Visibility = WpfVisibility.Collapsed;
        }
        else
        {
            ClaudeCodeLogo.Content = AppLogo.CreateClaudeCode();
            CopyCommand.Content = ConnectText.CopyCommand;
            CommandCopied.Text = ConnectText.CommandCopied;
            CommandFallback.Content = _commandFallback = new CopyFallback(_spec.ClaudeCodeCommand);
            ServerPathLabel.Text = ConnectText.ServerPath;
            ServerPath.Content = CopyFallback.ReadOnlyBox(_spec.Display, ConnectText.ServerPath);
            UvNote.Text = ConnectText.UvNeeded;
            UvNote.Visibility = _spec == McpServerSpec.Uvx ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            OpenBackups.Content = ConnectText.OpenBackups;
        }

        SourceInitialized += (_, _) => FitWorkArea();
        SizeChanged += (_, _) => FitWorkArea();
        Loaded += LoadAppsAsync;
        Closed += (_, _) => _queue.Close();
    }

    private async void LoadAppsAsync(object sender, RoutedEventArgs eventArgs)
    {
        List<ConnectAppSnapshot> snapshots;
        try
        {
            // PATH can contain many folders and the settings of Claude Code can be large.
            (_connector, _apps, snapshots) = await _queue.RunAsync(Discover);
        }
        catch (OperationCanceledException) { return; }
        if (_queue.IsClosed) return;
        var height = ActualHeight;
        Status.Visibility = WpfVisibility.Collapsed;
        if (_connector is null) return;

        foreach (var snapshot in snapshots.Where(snapshot => snapshot.IsListed))
        {
            var row = new ConnectAppRow(snapshot.App);
            row.ChangeRequested += ChangeAsync;
            row.CheckRequested += CheckNetworkAsync;
            row.OpenRequested += OpenFile;
            row.RevealRequested += Reveal;
            row.Show(snapshot, ConnectRow.For(snapshot), false);
            Rows.Children.Add(row);
        }
        var others = snapshots.Where(snapshot => !snapshot.IsListed).ToList();
        foreach (var other in others) OtherRows.Children.Add(OtherApp(other.App));
        OtherApps.Header = ConnectText.OtherApps(others.Count);
        OtherApps.Visibility = others.Count == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        if (Rows.Children.Count == 0)
        {
            OtherApps.IsExpanded = true;
            Status.Text = ConnectText.NothingFound;
            Status.Visibility = WpfVisibility.Visible;
        }
        ShowBackups();
        // The window was centred while it was still empty.
        UpdateLayout();
        Top -= (ActualHeight - height) / 2;
        FitWorkArea();
    }

    private (AppConnector? Connector, IReadOnlyList<ConnectApp> Apps, List<ConnectAppSnapshot> Snapshots) Discover()
    {
        string? claude = null;
        try
        {
            claude = InstallerConnect.FindClaude(Environment.GetEnvironmentVariable("PATH"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            PluginLog.Warn($"Connect AI app: Claude Code lookup failed. {exception.GetType().Name}.");
        }
        var targets = McpClientLocator.Discover(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Home, McpClientLocator.CodexHome);
        var apps = ConnectApp.Group(targets, claude is null ? null : McpClientLocator.ClaudeCode(claude, Home, McpClientLocator.ClaudeConfigFolder));
        if (_spec is null) return (null, apps, []);
        var connector = new AppConnector(_spec, claude, McpClientLocator.CodexHome, McpClientLocator.ClaudeConfigFolder);
        return (connector, apps, apps.Select(app => connector.Inspect(app)).ToList());
    }

    private async void ChangeAsync(ConnectAppRow row, ConnectChange change, IReadOnlyList<McpClientTarget> parts)
    {
        var connect = change != ConnectChange.Disconnect;
        var app = row.Snapshot.App;
        if (connect) row.ShowBusy(ConnectText.Connecting, ConnectText.ConnectingName(app.Name));
        else row.ShowBusy(ConnectText.Disconnecting, ConnectText.DisconnectingName(app.Name));
        var skills = connect && InstallSkill.IsChecked == true ? new AgentSkillInstaller(Home, McpClientLocator.CodexHome) : null;
        IReadOnlyList<ConnectPartResult> results;
        ConnectAppSnapshot snapshot;
        try
        {
            (results, snapshot) = await _queue.RunAsync(() => (_connector!.Apply(change, parts, skills), _connector.Inspect(app, true)));
        }
        // The window was closed before this change started, so nothing was changed.
        catch (OperationCanceledException) { return; }
        foreach (var result in results)
        {
            var state = connect ? "connected" : "disconnected";
            var skill = result.Skill is null ? string.Empty : $" Skills: {result.Skill.Status}.";
            if (result.Failure is not null) PluginLog.Warn($"AI app {result.Part.Id} could not be {state}: {result.Failure}.");
            else PluginLog.Info($"AI app {result.Part.Id} {(result.Changed ? state : $"was already {state}")}.{skill}");
        }
        if (_queue.IsClosed) return;
        row.Show(snapshot, ConnectRow.After(snapshot, change, results), true);
        ShowBackups();
    }

    private async void CheckNetworkAsync(ConnectAppRow row)
    {
        var app = row.Snapshot.App;
        row.ShowBusy(ConnectText.Checking, ConnectText.CheckingName(app.Name));
        ConnectAppSnapshot snapshot;
        try { snapshot = await _queue.RunAsync(() => _connector!.Inspect(app, true)); }
        catch (OperationCanceledException) { return; }
        if (_queue.IsClosed) return;
        row.Show(snapshot, ConnectRow.AfterCheck(snapshot), true);
        ShowBackups();
    }

    private UIElement OtherApp(ConnectApp app)
    {
        var name = new TextBlock { Text = app.Name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 12, 0) };
        name.SetResourceReference(StyleProperty, "SectionHeading");
        var link = new Button { Content = ConnectText.GetApp, ToolTip = app.DownloadUrl, VerticalAlignment = VerticalAlignment.Center };
        link.SetResourceReference(StyleProperty, "TextLinkButton");
        AutomationProperties.SetName(link, ConnectText.GetAppName(app.Name));
        link.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(app.DownloadUrl) { UseShellExecute = true }); }
            catch (Win32Exception) { AppDialog.Show(ConnectText.CannotOpenLink, ConnectText.OpenAddress(app.DownloadUrl), owner: this); }
        };
        var row = new Grid { Margin = new Thickness(16, 4, 14, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(AppLogo.Create(app.Id));
        Grid.SetColumn(name, 1);
        row.Children.Add(name);
        Grid.SetColumn(link, 2);
        row.Children.Add(link);
        return row;
    }

    private async void TestConnectionAsync(object sender, RoutedEventArgs eventArgs)
    {
        // The button stays enabled during the test, because a disabled one loses the keyboard focus.
        if (_testing) return;
        _testing = true;
        Test.Content = ConnectText.Checking;
        Test.Opacity = 0.55;
        CheckResults.Children.Clear();
        ShowCheck(ConnectionCheck.LocalChannel(RevitModelMcp.Application.LocalChannelListening));
        try
        {
            var results = await _queue.RunAsync(() => new List<ConnectionCheckResult>
            {
                ConnectionCheck.Server(_spec, _spec is not null && File.Exists(_spec.Command))
            }.Concat(ConnectionCheck.Clients(_apps.SelectMany(app => app.Parts), _spec, McpClientLocator.ClaudeConfigFolder)).ToList());
            foreach (var result in results) ShowCheck(result);
            ShowCheck(await ConnectionServerProbe.CheckAsync(_spec, RevitModelMcp.Application.AddinVersion, _queue.Closed));
            ShowCheck(ConnectText.CheckRevit(ConnectRow.Question), "Muted");
        }
        catch (OperationCanceledException) { }
        finally
        {
            _testing = false;
            Test.Content = ConnectText.CheckSetup;
            Test.Opacity = 1;
        }
    }

    private void ShowCheck(ConnectionCheckResult result) => ShowCheck(result.ToString(), result.Level switch
    {
        ConnectionCheckLevel.Ok => "Success",
        ConnectionCheckLevel.Warning => "Warning",
        ConnectionCheckLevel.NotConnected => "Muted",
        _ => "Error"
    });

    private void ShowCheck(string text, string brush)
    {
        var message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        message.SetResourceReference(TextBlock.ForegroundProperty, brush);
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        CheckResults.Children.Add(message);
        UIElementAutomationPeer.CreatePeerForElement(message)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private async void CopyCommandAsync(object sender, RoutedEventArgs eventArgs)
    {
        CommandCopied.Visibility = WpfVisibility.Collapsed;
        if (!await _commandFallback!.CopyAsync(CopyCommand)) return;
        CommandCopied.Visibility = WpfVisibility.Visible;
        UIElementAutomationPeer.CreatePeerForElement(CommandCopied)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private McpConfigBackup? LatestBackup() => Rows.Children.OfType<ConnectAppRow>().Select(row => row.Snapshot.Backup)
        .Where(backup => backup is not null).OrderByDescending(backup => backup!.Stamp, StringComparer.Ordinal).FirstOrDefault();

    private void ShowBackups() => OpenBackups.IsEnabled = LatestBackup() is not null;

    private void OpenBackupsClick(object sender, RoutedEventArgs eventArgs)
    {
        if (LatestBackup() is { } backup) Reveal(backup.Path);
    }

    private void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception exception) when (exception is Win32Exception or FileNotFoundException) { Reveal(path); }
    }

    private void Reveal(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Win32Exception) { AppDialog.Show(ConnectText.CannotOpenFolder, ConnectText.OpenFile(path), owner: this); }
    }

    private void CloseClick(object sender, RoutedEventArgs eventArgs) => Close();

    // The window grows when a section opens, so it is kept inside the work area of its own monitor.
    private void FitWorkArea()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor)) return;
        var area = new Rect(
            target.TransformFromDevice.Transform(new Point(monitor.Work.Left, monitor.Work.Top)),
            target.TransformFromDevice.Transform(new Point(monitor.Work.Right, monitor.Work.Bottom)));
        MaxHeight = area.Height;
        // Before the first layout there is no position to correct.
        if (!IsLoaded) return;
        Top = Math.Max(area.Top, Math.Min(Top, area.Bottom - ActualHeight));
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }
}
