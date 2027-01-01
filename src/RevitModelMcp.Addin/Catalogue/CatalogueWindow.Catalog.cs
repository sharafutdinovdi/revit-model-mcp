#if !STORE_CHANNEL
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;
using Grid = System.Windows.Controls.Grid;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

public partial class CatalogueWindow
{
    private IReadOnlyList<PackCatalogIndexEntry>? _catalog;
    private CatalogState _catalogState;
    private string? _catalogError;
    private string? _downloadingId;
    private enum CatalogState { Idle, Loading, Loaded, Failed }

    /// <summary>Loads the catalog when its page is open for the first time.</summary>
    partial void StartCatalog()
    {
        if (CatalogTab.IsChecked == true && _catalogState == CatalogState.Idle) _ = LoadCatalogAsync();
    }

    private static string FailureText(Exception exception) => exception switch
    {
        HttpRequestException or IOException or TimeoutException or TaskCanceledException =>
            Loc.F("The catalog could not be reached. Check your connection and try again. {0}", Loc.Message(exception.Message)),
        _ => Loc.Message(exception.Message)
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

    partial void RenderCatalog()
    {
        CatalogList.Children.Clear();
        if (_catalogState is CatalogState.Idle or CatalogState.Loading)
        {
            CatalogList.Children.Add(Text(Loc.T("Checking catalog..."), muted: true));
            return;
        }
        if (_catalogState == CatalogState.Failed)
        {
            CatalogList.Children.Add(Text(_catalogError ?? Loc.T("The catalog could not be loaded."), muted: true));
            var retry = Button(Loc.T("Try again"), () => _ = LoadCatalogAsync(), "MyTools.Catalog.Retry", "SecondaryButton");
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
            CatalogList.Children.Add(Text(_catalog!.Count == 0 ? Loc.T("The catalog has no packs yet.") : Loc.T("No matching packs"), muted: true));
        var installRefusal = Loc.Message(PackCatalogueActions.InstallRefusal());
        foreach (var official in new[] { true, false })
        {
            var group = shown.Where(entry => PackCatalog.IsOfficial(entry) == official).ToArray();
            if (group.Length == 0) continue;
            var heading = CatalogueChrome.Text(this, official ? Loc.T("Official") : Loc.T("Community"), "Caption");
            heading.FontWeight = FontWeights.SemiBold;
            heading.Margin = new Thickness(12, CatalogList.Children.Count == 0 ? 0 : 16, 0, 4);
            CatalogList.Children.Add(heading);
            foreach (var entry in group) CatalogList.Children.Add(BuildCatalogCard(entry, installRefusal));
        }
    }

    private Border BuildCatalogCard(PackCatalogIndexEntry entry, string? installRefusal)
    {
        var status = PackCatalog.Status(entry, InstalledVersion(entry.Id));
        Button button;
        if (status == PackCatalogStatus.Installed)
        {
            var removeRefusal = Loc.Message(EditRefusal("delete-tool"));
            button = Button(Loc.T("Remove"), () => RemoveCatalogPack(entry.Id), $"Catalog.{entry.Id}.Remove", "SecondaryButton");
            button.IsEnabled = removeRefusal is null && _downloadingId is null;
            button.ToolTip = removeRefusal;
        }
        else
        {
            var update = status == PackCatalogStatus.UpdateAvailable;
            button = Button(update ? Loc.T("Review update…") : Loc.T("Review and install…"), () => _ = DownloadAsync(entry), $"Catalog.{entry.Id}.Download", "SecondaryButton");
            button.IsEnabled = installRefusal is null && _downloadingId is null;
            button.ToolTip = installRefusal;
        }
        button.VerticalAlignment = VerticalAlignment.Center;
        button.Margin = new Thickness(12, 0, 0, 0);
        ToolTipService.SetShowOnDisabled(button, true);
        var title = new WrapPanel();
        var name = CatalogueChrome.Name(this, entry.Name);
        name.FontWeight = FontWeights.SemiBold;
        name.Margin = new Thickness(0, 0, 8, 0);
        name.VerticalAlignment = VerticalAlignment.Center;
        title.Children.Add(name);
        foreach (var effect in PackCatalog.Effects(entry.Capabilities)) AddBadge(effect, "Muted");
        if (status == PackCatalogStatus.Installed) AddBadge(Loc.T("Installed"), "Muted");
        else if (status == PackCatalogStatus.UpdateAvailable) AddBadge(Loc.T("Update available"), "Link");
        var info = new StackPanel { Children = { title } };
        var installed = InstalledVersion(entry.Id);
        var compatibility = Loc.Message(PackCatalog.CompatibilitySummary(entry));
        if (installed is not null && status == PackCatalogStatus.UpdateAvailable) compatibility += " " + Loc.F("(installed v{0})", installed);
        var author = new TextBlock();
        author.SetResourceReference(TextBlock.StyleProperty, "Caption");
        author.Inlines.Add(new Run(string.Format(CultureInfo.CurrentCulture, Loc.T("By {0}", "author"), entry.Publisher)));
        if (SourceLink(entry) is { } link)
        {
            author.Inlines.Add(new Run("  "));
            author.Inlines.Add(link);
        }
        var description = CatalogueChrome.Text(this, entry.Description);
        description.Margin = new Thickness(0, 2, 0, 4);
        info.Children.Add(description);
        info.Children.Add(CatalogueChrome.Text(this, compatibility, "Caption"));
        info.Children.Add(author);
        var line = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
        DockPanel.SetDock(button, Dock.Right);
        line.Children.Add(button);
        line.Children.Add(info);
        var card = new Border { Child = line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 0, 4, 0) };
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        return card;

        void AddBadge(string text, string color)
        {
            var badge = CatalogueChrome.Badge(CatalogueChrome.Text(this, text, "Caption"), color);
            badge.Margin = new Thickness(0, 0, 6, 0);
            title.Children.Add(badge);
        }
    }

    private Hyperlink? SourceLink(PackCatalogIndexEntry entry)
    {
        var url = entry.Source?.Repository;
        if (url is null) return null;
        try { PackCatalog.ValidateDownloadUrl(url); }
        catch (ArgumentException) { return null; }
        var link = new Hyperlink(new Run(Loc.T("Source", "link to the source code"))) { NavigateUri = new Uri(url) };
        link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Link");
        link.RequestNavigate += (_, args) =>
        {
            args.Handled = true;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { SetNotice(Loc.F("Open this address in your browser: {0}", url), true); }
        };
        return link;
    }

    private void RemoveCatalogPack(string id)
    {
        var manifest = _packs.FirstOrDefault(pack => pack.Exchange.Pack.Id == id)?.Exchange.Pack;
        if (manifest is null) return;
        var result = PackCatalogueActions.Remove(_application, this, manifest);
        if (result is null) return;
        Refresh();
        SetNotice(Loc.Message(result));
    }

    private async Task DownloadAsync(PackCatalogIndexEntry entry)
    {
        if (_downloadingId is not null) return;
        _downloadingId = entry.Id;
        try
        {
            if (PackCatalogueActions.InstallRefusal() is string refusal) throw new InvalidOperationException(refusal);
            SetNotice(Loc.F("Downloading {0} {1}...", entry.Name, entry.Version));
            Render();
            var bytes = await PackCatalog.FetchAsync(entry.DownloadUrl, PackCatalog.MaxPackBytes, CancellationToken.None);
            if (_closed) return;
            PackCatalog.VerifyPack(entry, bytes);
            var saved = PackCatalogueActions.SaveDownloaded(entry, bytes);
            SetNotice();
            var result = PackCatalogueActions.ReviewDownloaded(_application, this, Path.GetFileName(saved), bytes);
            if (result is null)
            {
                SetNotice(Loc.F("Nothing was installed. The verified download is saved as {0}.", saved));
                return;
            }
            Refresh();
            SetNotice(Loc.Message(result));
        }
        catch (Exception exception) when (!_closed) { SetNotice(FailureText(exception), true); }
        finally
        {
            _downloadingId = null;
            if (!_closed) Render();
        }
    }
}
#endif
