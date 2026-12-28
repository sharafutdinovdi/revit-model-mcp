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
        ChannelText.Text = Loc.F("Update channel: {0}", ChannelName(PolicyProvider.Channel));
        Loaded += async (_, _) => await ShowManifestWarningAsync();
        DocumentationLink.NavigateUri = new Uri(HelpLinks.Documentation);
        SourceLink.NavigateUri = new Uri(HelpLinks.Source);
        PrivacyLink.NavigateUri = new Uri(HelpLinks.Privacy);
        SupportLink.NavigateUri = new Uri(HelpLinks.Support);
    }

    private static string ChannelName(UpdateChannel channel) => channel switch
    {
        UpdateChannel.Release => Loc.T("release", "update channel"),
        UpdateChannel.Managed => Loc.T("managed", "update channel"),
        UpdateChannel.Store => Loc.T("store", "update channel"),
        _ => channel.ToString().ToLowerInvariant()
    };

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
        var caption = Loc.T("Delete local data");
        var inspection = LocalDataCleanup.Inspect();
        if (inspection.ExistingDirectories.Count == 0)
        {
            AppDialog.Show(caption, Loc.T("No local Model MCP data folders are present."), owner: this);
            return;
        }
        var folders = string.Join(Environment.NewLine, inspection.ExistingDirectories.Select(path => "  " + path));
        var question =
            Loc.T("This deletes the following folders and everything in them:") + Environment.NewLine + Environment.NewLine +
            folders + Environment.NewLine + Environment.NewLine +
            Loc.T("They hold activity logs, settings and the HTTP access key, saved tools and packs, and audit history.") + " " +
            // The English texts with a file count have one form. The plural call lets other languages have more.
            Loc.N("{0} files will be removed. This cannot be undone.", "{0} files will be removed. This cannot be undone.",
                inspection.FileCount) + Environment.NewLine + Environment.NewLine +
            Loc.T("While Revit is open, a few active lock, key and instance files are recreated until Revit closes. " +
                  "To remove both folders completely, close Revit and run \"revit-model-mcp clear-data --yes\".") + Environment.NewLine + Environment.NewLine +
            Loc.T("Delete local data?");
        if (!AppDialog.Show(caption, question, confirm: true, owner: this)) return;
        var result = LocalDataCleanup.Clear();
        if (result.BlockedMessage is not null)
        {
            AppDialog.Show(caption, Loc.Message(result.BlockedMessage), owner: this);
            return;
        }
        ActivityLog.SuppressFileWrites();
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
