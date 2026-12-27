using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Navigation;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Help;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.Localization;

/// <summary>Chooses the interface language: the one of Revit or a fixed one.</summary>
internal partial class LanguageWindow : Window
{
    private readonly LanguageStore _store = new(LanguageStore.DefaultPath);

    /// <param name="revitLanguage">The name of Revit's <c>LanguageType</c>.</param>
    internal LanguageWindow(string revitLanguage)
    {
        InitializeComponent();
        KitTheme.Apply(this);
        Icon = AppDialog.LoadAppIcon();
        SuggestLink.NavigateUri = new Uri(HelpLinks.Languages);

        var automatic = Loc.Resolve(null, revitLanguage);
        Choice.Items.Add(new ComboBoxItem { Content = Loc.F("Same as Revit ({0})", Loc.Languages.First(language => language.Code == automatic).Name) });
        foreach (var language in Loc.Languages) Choice.Items.Add(new ComboBoxItem { Content = language.Name, Tag = language.Code });
        var chosen = _store.Load(out _);
        Choice.SelectedItem = Choice.Items.Cast<ComboBoxItem>().First(item => (string?)item.Tag == chosen);
        Loaded += (_, _) => Choice.Focus();
    }

    private void SaveClick(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            _store.Save((string?)((ComboBoxItem)Choice.SelectedItem).Tag);
            DialogResult = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warn($"The interface language could not be saved. {exception.GetType().Name}.");
            ErrorText.Text = Loc.F("The language could not be saved. {0}", exception.Message);
            ErrorText.Visibility = System.Windows.Visibility.Visible;
            UIElementAutomationPeer.CreatePeerForElement(ErrorText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void OpenLink(object sender, RequestNavigateEventArgs eventArgs)
    {
        eventArgs.Handled = true;
        var address = eventArgs.Uri.AbsoluteUri;
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Win32Exception)
        {
            AppDialog.Show(Loc.T("Could not open link"), Loc.F("Open this address in your browser: {0}", address), owner: this);
        }
    }
}
