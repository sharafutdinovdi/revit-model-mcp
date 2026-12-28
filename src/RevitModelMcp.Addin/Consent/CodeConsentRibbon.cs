using System.Windows.Input;
using Autodesk.Windows;
using RevitModelMcp.Activity;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Updates;
using RevitModelMcp.Policy;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.Consent;

internal sealed class CodeConsentRibbon : ICommand
{
    private readonly Func<ControlChannel?> _channel;
    private readonly Func<bool> _isJournalPlaying;
    private readonly Action _wake;
    private readonly RibbonToggleButton _button;

    private CodeConsentRibbon(Func<ControlChannel?> channel, Func<bool> isJournalPlaying, Action wake)
    {
        _channel = channel;
        _isJournalPlaying = isJournalPlaying;
        _wake = wake;
        _button = new RibbonToggleButton
        {
            Id = "ModelMcpCodeConsent",
            Text = Loc.T("Code"),
            ShowText = true,
            ShowImage = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            ShowToolTipOnDisabled = true,
            CommandHandler = this
        };
        _button.ToolTip = new RibbonToolTip { Title = Loc.T("Code"), Content = Loc.T("Allow requests for code approval in this Revit session.") };
    }

    internal static void Add(Autodesk.Revit.UI.RibbonPanel panel, Func<ControlChannel?> channel, Func<bool> isJournalPlaying, Action wake)
    {
        if (PolicyProvider.Channel != UpdateChannel.Store) return;
        var nativePanel = ComponentManager.Ribbon.Tabs.First(tab => tab.Title == RibbonText.TabName)
            .Panels.First(item => item.Source.Title == panel.Name);
        var toggle = new CodeConsentRibbon(channel, isJournalPlaying, wake);
        var readOnlyIndex = nativePanel.Source.Items.ToList().FindIndex(item => item.Id == "ModelMcpReadOnly");
        nativePanel.Source.Items.Insert(readOnlyIndex >= 0 ? readOnlyIndex + 1 : nativePanel.Source.Items.Count, toggle._button);
        var control = channel();
        if (control is not null)
        {
            control.ConsentRibbonRefresh = toggle.Refresh;
            control.RequestExecution = wake;
        }
        toggle.Refresh();
        PaneTheme.Changed += toggle.Refresh;
    }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => _channel()?.Consent.SwitchRefusal() is null && !_isJournalPlaying();

    public void Execute(object? parameter)
    {
        var channel = _channel();
        if (channel is null || !CanExecute(parameter)) { Refresh(); return; }
        if (channel.Consent.Enabled)
        {
            channel.Consent.SetEnabled(false);
            channel.Consent.DismissWindow();
        }
        else
        {
            var review = new ConsentReview(Loc.T("Allow code requests?"), null,
                [new(Loc.T("Each request still needs approval in Revit. The switch turns off when Revit closes."))],
                null, Loc.T("Turn on for this session"), "")
            {
                Warning = Loc.T("C# code from an AI app can change your model and files, run programs and send data with your Windows account.")
            };
            var window = new ConsentWindow(review, DateTimeOffset.UtcNow + CodeConsent.Lifetime, ComponentManager.ApplicationWindow);
            window.ShowDialog();
            if (window.Approved && CanExecute(parameter)) channel.Consent.SetEnabled(true);
        }
        Refresh();
        _wake();
    }

    private void Refresh()
    {
        var channel = _channel();
        var (accent, dark) = (channel?.Consent.Enabled == true ? BimAccent.Emerald : BimAccent.Amber, KitTheme.IsDark);
        _button.Image = BimIconKit.RenderRibbonBitmap("qa-shield", accent, 16, dark);
        _button.LargeImage = BimIconKit.RenderRibbonBitmap("qa-shield", accent, 32, dark);
        if (channel is null) return;
        var pending = channel.Scheduler.ActiveJobs().Count(job => job.State == JobState.WaitingApproval);
        var count = pending == 0 ? Loc.T("Code") : Loc.F("Code ({0})", pending);
        if (_button.Text != count) _button.Text = count;
        var refusal = channel.Consent.SwitchRefusal();
        var enabled = refusal is null;
        if (_button.IsEnabled != enabled)
        {
            _button.IsEnabled = enabled;
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
        _button.IsChecked = channel.Consent.Enabled;
        ((RibbonToolTip)_button.ToolTip).Content = refusal is not null ? Loc.Message(refusal)
            : channel.Consent.Enabled ? Loc.T("Code requests can ask for approval in Revit.") : Loc.T("Code is off for this Revit session.");
    }
}
