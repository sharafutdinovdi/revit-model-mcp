using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Autodesk.Windows;
using RevitModelMcp.Activity;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Control;

internal sealed class ReadOnlyRibbon : ICommand, IDisposable
{
    private readonly RibbonToggleButton _button;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    internal ReadOnlyRibbon()
    {
        _button = new RibbonToggleButton
        {
            Id = "ModelMcpReadOnly",
            ShowText = true,
            ShowImage = true,
            ShowToolTipOnDisabled = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            CommandHandler = this
        };
        var tab = ComponentManager.Ribbon.Tabs.First(tab => tab.Title == RibbonText.TabName);
        var panel = tab.Panels.First(panel => panel.Source.Title == RibbonText.TabName);
        var activityIndex = panel.Source.Items.ToList().FindIndex(item => item.Text == PaneText.RibbonButton);
        panel.Source.Items.Insert(activityIndex >= 0 ? activityIndex + 1 : panel.Source.Items.Count, _button);
        ActionCommandExecutor.ReadOnlyLock.Changed += OnChanged;
        PaneTheme.Changed += OnThemeChanged;
        Update(ActionCommandExecutor.ReadOnlyLock.State);
    }

    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter) => ActionCommandExecutor.ReadOnlyLock.Source is not ("policy" or "unavailable");

    public void Execute(object? parameter)
    {
        try
        {
            var enabled = !ActionCommandExecutor.ReadOnlyLock.IsLocked;
            ActionCommandExecutor.ReadOnlyLock.Set(enabled, "ribbon");
            ActivityRecorder.RecordSystemNotice(enabled
                ? Loc.Source("Read-only turned on for this Windows user from the ribbon.")
                : Loc.Source("Read-only turned off for this Windows user from the ribbon."));
        }
        catch (Exception exception)
        {
            ActivityRecorder.RecordSystemNotice(exception.Message, failed: true);
        }
        Update(ActionCommandExecutor.ReadOnlyLock.State);
    }

    private void OnChanged(ReadOnlyLockState state) => _dispatcher.BeginInvoke(new Action(() => Update(ActionCommandExecutor.ReadOnlyLock.State)));
    private void OnThemeChanged() => Update(ActionCommandExecutor.ReadOnlyLock.State);

    private void Update(ReadOnlyLockState state)
    {
        _button.IsChecked = state.IsLocked;
        _button.Text = state.IsLocked ? Loc.T("Read-only:\non") : Loc.T("Read-only:\noff");
        _button.IsEnabled = state.Source is not ("policy" or "unavailable");
        var shortText = state.Source == "unavailable" ? Loc.Message(state.Refusal)
            : state.Source == "policy" ? Loc.T("Read-only is on. Your company locked it, so you cannot turn it off here.")
            : state.IsLocked ? Loc.T("Read-only is on. Click to allow changes.") : Loc.T("Read-only is off. Click to block changes.");
        var suffix = PaneTheme.IsDark ? "-dark" : string.Empty;
        _button.ToolTip = new RibbonToolTip
        {
            Title = Loc.T("Read-only"),
            Content = shortText,
            ExpandedContent = Loc.T("Read-only blocks model changes by AI apps and saved tools in every open Revit of this Windows user. " +
                                    "AI apps can still read models. " +
                                    "If an AI app wants to turn off Read-only, it needs your confirmation. " +
                                    "If your company locked it, only your administrator can turn it off."),
            // The picture contains English words.
            ExpandedImage = Loc.Language == "en"
                ? new BitmapImage(new Uri($"pack://application:,,,/RevitModelMcp;component/Resources/Icons/ReadOnlyTooltip{suffix}.png")) : null
        };
        var icon = state.IsLocked ? "Locked" : "Unlocked";
        _button.Image = new BitmapImage(new Uri($"pack://application:,,,/RevitModelMcp;component/Resources/Icons/{icon}16{suffix}.png"));
        _button.LargeImage = new BitmapImage(new Uri($"pack://application:,,,/RevitModelMcp;component/Resources/Icons/{icon}32{suffix}.png"));
    }

    public void Dispose()
    {
        ActionCommandExecutor.ReadOnlyLock.Changed -= OnChanged;
        PaneTheme.Changed -= OnThemeChanged;
    }
}
