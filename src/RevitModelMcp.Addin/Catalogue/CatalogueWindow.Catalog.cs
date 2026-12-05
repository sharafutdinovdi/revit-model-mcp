using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using RevitModelMcp.Core.Tools;
using Grid = System.Windows.Controls.Grid;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

public partial class CatalogueWindow
{
    private static string FailureText(Exception exception) => exception switch
    {
        HttpRequestException or IOException or TimeoutException or TaskCanceledException =>
            "The catalog could not be reached. Check your connection and try again. " + exception.Message,
        _ => exception.Message
    };

    private async Task LoadCatalogAsync()
    {
        _catalogState = CatalogState.Loading;
        _catalogError = null;
        Render();
        try
        {
            var bytes = await PackCatalog.FetchAsync(PackCatalog.ResolveUrl(), PackCatalog.MaxCatalogBytes, CancellationToken.None);
            var entries = PackCatalog.Parse(bytes);
            if (_closed) return;
            _catalog = entries;
            _catalogState = CatalogState.Loaded;
        }
        catch (Exception exception)
        {
            if (_closed) return;
            _catalogError = FailureText(exception);
            _catalogState = CatalogState.Failed;
        }
        Render();
    }

    private string? InstalledVersion(string id) =>
        _packs.FirstOrDefault(pack => pack.Exchange.Pack.Id == id)?.Exchange.Pack.Version;

    private void RenderCatalog()
    {
        CatalogList.Children.Clear();
        if (_catalogState is CatalogState.Idle or CatalogState.Loading)
        {
            CatalogList.Children.Add(Text("Checking catalog...", muted: true));
            return;
        }
        if (_catalogState == CatalogState.Failed)
        {
            CatalogList.Children.Add(Text(_catalogError ?? "The catalog could not be loaded.", muted: true));
            var retry = Button("Try again", () => _ = LoadCatalogAsync(), "MyTools.Catalog.Retry", "SecondaryButton");
            retry.HorizontalAlignment = HorizontalAlignment.Left;
            retry.Margin = new Thickness(0, 8, 0, 0);
            CatalogList.Children.Add(retry);
            return;
        }
        var query = Search.Text.Trim();
        var shown = _catalog!.Where(entry => entry.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
            entry.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
            entry.Publisher.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
            entry.Description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(entry => entry.Id, StringComparer.Ordinal).ToArray();
        if (shown.Length == 0)
            CatalogList.Children.Add(Text(_catalog!.Count == 0 ? "The catalog has no packs yet." : "No matching packs", muted: true));
        var installRefusal = PackCatalogueActions.InstallRefusal();
        foreach (var entry in shown)
        {
            var status = PackCatalog.Status(entry, InstalledVersion(entry.Id));
            var button = Button("Download & Review", () => _ = DownloadAsync(entry), $"Catalog.{entry.Id}.Download", "PrimaryButton");
            button.VerticalAlignment = VerticalAlignment.Center;
            button.Margin = new Thickness(12, 0, 0, 0);
            button.IsEnabled = installRefusal is null && status != PackCatalogStatus.Installed && _downloadingId is null;
            button.ToolTip = installRefusal ?? (status == PackCatalogStatus.Installed ? "This version is already installed." : null);
            ToolTipService.SetShowOnDisabled(button, true);
            var label = status switch
            {
                PackCatalogStatus.Installed => "Installed",
                PackCatalogStatus.UpdateAvailable => "Update available",
                _ => "Available"
            };
            var badge = CatalogueChrome.Badge(CatalogueChrome.Text(this, label, "Caption"),
                status == PackCatalogStatus.UpdateAvailable ? "Link" : "Muted", "SelectedTint");
            badge.Margin = new Thickness(8, 0, 0, 0);
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            var name = CatalogueChrome.Name(this, entry.Name);
            name.FontWeight = FontWeights.SemiBold;
            title.Children.Add(name);
            title.Children.Add(badge);
            var info = new StackPanel { Children = { title } };
            var installed = InstalledVersion(entry.Id);
            var version = installed is not null && status == PackCatalogStatus.UpdateAvailable ? $"v{entry.Version} (installed v{installed})" : $"v{entry.Version}";
            info.Children.Add(CatalogueChrome.Name(this, $"{entry.Publisher}  {version}  {CatalogueChrome.ToolCount(entry.ToolCount)}", "Caption"));
            info.Children.Add(CatalogueChrome.Text(this, entry.Description, "Caption"));
            info.Children.Add(CatalogueChrome.Text(this, "Can: " + string.Join(", ", entry.Capabilities), "Caption"));
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
            DockPanel.SetDock(button, Dock.Right);
            line.Children.Add(button);
            line.Children.Add(info);
            var card = new Border { Child = line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 0, 4, 0) };
            card.SetResourceReference(Border.BorderBrushProperty, "Border");
            CatalogList.Children.Add(card);
        }
    }

    private async Task DownloadAsync(PackCatalogIndexEntry entry)
    {
        if (_downloadingId is not null) return;
        _downloadingId = entry.Id;
        try
        {
            if (PackCatalogueActions.InstallRefusal() is string refusal) throw new InvalidOperationException(refusal);
            SetNotice($"Downloading {entry.Name} {entry.Version}...");
            Render();
            var bytes = await PackCatalog.FetchAsync(entry.DownloadUrl, PackCatalog.MaxPackBytes, CancellationToken.None);
            if (_closed) return;
            PackCatalog.VerifyPack(entry, bytes);
            var saved = PackCatalogueActions.SaveDownloaded(entry, bytes);
            SetNotice();
            var result = PackCatalogueActions.ReviewDownloaded(_application, this, Path.GetFileName(saved), bytes);
            if (result is null)
            {
                SetNotice($"Nothing was installed. The verified download is saved as {saved}.");
                return;
            }
            Refresh();
            SetNotice(result);
        }
        catch (Exception exception) when (!_closed) { SetNotice(FailureText(exception), true); }
        finally
        {
            _downloadingId = null;
            if (!_closed) Render();
        }
    }
}
