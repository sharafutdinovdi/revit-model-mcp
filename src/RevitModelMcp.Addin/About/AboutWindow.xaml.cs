using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Navigation;
using RevitModelMcp.Activity;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Help;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Maintenance;
using RevitModelMcp.Core.Updates;
using RevitModelMcp.Policy;
using RevitModelMcp.Ui.Kit;

namespace RevitModelMcp.About;

public partial class AboutWindow : Window
{
    public AboutWindow(string revitYear)
    {
        InitializeComponent();
        KitTheme.Apply(this);
        Logo.Source = BimIconKit.CreateLogo();
        Icon = RevitModelMcp.Control.AppDialog.LoadAppIcon();
        var version = FileVersionInfo.GetVersionInfo(typeof(AboutWindow).Assembly.Location).ProductVersion ?? "0.0.0";
        VersionText.Text = Loc.F("Version: {0}", Core.Help.VersionText.Format(version));
        RevitText.Text = $"Revit: {revitYear}";
        Loaded += async (_, _) => await ShowUpdatesAsync();
        Loaded += async (_, _) => await ShowManifestWarningAsync();
        DocumentationLink.NavigateUri = new Uri(HelpLinks.Documentation);
        SourceLink.NavigateUri = new Uri(HelpLinks.Source);
        PrivacyLink.NavigateUri = new Uri(HelpLinks.Privacy);
        SupportLink.NavigateUri = new Uri(HelpLinks.Support);
    }

    private async Task ShowUpdatesAsync() => ChannelText.Text = PolicyProvider.Channel switch
    {
        UpdateChannel.Store => Loc.T("Updates: from the Autodesk App Store"),
        UpdateChannel.Managed => Loc.T("Updates: installed by your organization"),
        // The settings files can be on a slow network share.
        _ => await Task.Run(ChecksForUpdates) ? Loc.T("Updates: automatic check") : Loc.T("Updates: automatic check is off")
    };

    private static bool ChecksForUpdates()
    {
#if STORE_CHANNEL
        return false;
#else
        try { return Updates.UpdateService.Mode() != UpdateMode.Off; }
        catch (Exception exception)
        {
            // The update check stops on the same unreadable settings file.
            PluginLog.Warn($"The update mode could not be read. {exception.GetType().Name}.");
            return false;
        }
#endif
    }

    private async Task ShowManifestWarningAsync()
    {
        if (RevitModelMcp.Application.ManifestCheck is not { } check) return;
        try
        {
            // The scan can still run when AppData is on a slow network share.
            var report = await check;
            if (!IsLoaded || report.Warning is null) return;
            ManifestWarningText.Text = Loc.Message(report.Warning);
            ManifestWarningText.Visibility = System.Windows.Visibility.Visible;
        }
        catch (Exception exception) { PluginLog.Warn($"Could not check for a second copy of the plugin ({exception.GetType().Name})."); }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        Close();
    }

    private void OnDeleteLocalData(object sender, RoutedEventArgs args)
    {
        var caption = Loc.T("Delete Model MCP data");
        var readOnlyLock = ActionCommandExecutor.ReadOnlyLock;
        readOnlyLock.Refresh();
        if (readOnlyLock.IsLocked)
        {
            AppDialog.Show(caption, Loc.Message(PolicyProvider.ReadOnlyMessage), owner: this);
            return;
        }
        var inspection = LocalDataCleanup.Inspect();
        if (inspection.ExistingDirectories.Count == 0)
        {
            AppDialog.Show(caption, Loc.T("No local Model MCP data folders are present."), owner: this);
            return;
        }
        var warning = Loc.T("Exported files in these folders will be deleted too (PDF, DWG, IFC, images, reports):") +
            string.Concat(inspection.ExistingDirectories.Select(path => Environment.NewLine + path));
        if (inspection.RevitFileCount > 0)
            warning = Loc.N(
                "{0} Revit file in the locals and new folders will be deleted. Changes in it that you did not synchronize or save elsewhere will be lost.",
                "{0} Revit files in the locals and new folders will be deleted. Changes in them that you did not synchronize or save elsewhere will be lost.",
                inspection.RevitFileCount) + Environment.NewLine + Environment.NewLine + warning;
        var question =
            Loc.T("This deletes your saved tools, packs, settings, access key and history from this computer.") + " " +
            Loc.N("{0} file will be deleted. You cannot undo this.", "{0} files will be deleted. You cannot undo this.", inspection.FileCount) +
            Environment.NewLine + Environment.NewLine +
            Loc.T("While Revit is open, Model MCP creates a few small files again.");
        if (!KitDialog.Show(Loc.T("Delete Model MCP data?"), question, Loc.T("Delete data"), this, danger: true, warning: warning)) return;
        var result = LocalDataCleanup.Clear(readOnlyLock: readOnlyLock);
        if (result.BlockedMessage is not null)
        {
            AppDialog.Show(caption, Loc.Message(result.BlockedMessage), owner: this);
            return;
        }
        ActivityLog.SuppressFileWrites();
        // The English texts with a file count have one form. The plural call lets other languages have more.
        var summary = Loc.N("Removed {0} files and {1} folders.", "Removed {0} files and {1} folders.",
            result.DeletedFiles, result.DeletedDirectories);
        if (result.FailedPaths.Count > 0)
        {
            summary += Environment.NewLine + Environment.NewLine +
                Loc.N("{0} items are in use and were not removed. Close Revit, then run \"revit-model-mcp clear-data --yes\" to finish.",
                    "{0} items are in use and were not removed. Close Revit, then run \"revit-model-mcp clear-data --yes\" to finish.",
                    result.FailedPaths.Count);
        }
        AppDialog.Show(caption, summary, owner: this);
    }

    private void OnRequestNavigate(object sender, RequestNavigateEventArgs args)
    {
        Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true });
        args.Handled = true;
    }
}
