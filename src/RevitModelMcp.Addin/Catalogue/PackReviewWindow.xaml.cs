using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Policy;
using TextBox = System.Windows.Controls.TextBox;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Catalogue;

public partial class PackReviewWindow : Window
{
    private readonly Func<bool, IEnumerable<string>, PackReview>? _replan;
    private readonly Func<CancellationToken, Task<string>>? _apply;
    private readonly HashSet<string> _replacements = new(StringComparer.Ordinal);
    private bool _downgrade;
    private bool _canReviewSource;
    private bool _busy;
    private bool _allowed;
    private CancellationTokenSource? _cancellation;
    private readonly Button _installButton;
    private readonly Stopwatch? _foreground = null;

    internal string? Outcome { get; private set; }

    internal PackReviewWindow(PackReview review, string fileName,
        Func<bool, IEnumerable<string>, PackReview>? replan = null, Func<CancellationToken, Task<string>>? apply = null)
    {
        _replan = replan;
        _apply = apply;
        InitializeComponent();
        HouseTheme.Attach(this);
#if STORE_CHANNEL
        _installButton = review.Operation is ("install" or "update") && apply is not null ? new PhysicalApprovalButton() : new Button();
        if (_installButton is PhysicalApprovalButton)
        {
            var foreground = new Stopwatch();
            _foreground = foreground;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (_, _) => UpdateApproval();
            Activated += (_, _) => { foreground.Restart(); timer.Start(); UpdateApproval(); };
            Deactivated += (_, _) => { foreground.Reset(); timer.Stop(); UpdateApproval(); };
            Closed += (_, _) => timer.Stop();
        }
#else
        _installButton = new Button();
#endif
        _installButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _installButton.Click += InstallClick;
        InstallAction.Content = _installButton;
        CancelButton.Click += (_, _) => { if (_busy) RequestStop(); };
        Closing += (_, args) =>
        {
            if (!_busy) return;
            args.Cancel = true;
            RequestStop();
        };
        PageGlyph.Content = CatalogueChrome.Logo(32);
        ProductFooter.Content = CatalogueChrome.Footer(this);
        FileName.Text = fileName;
        FileName.ToolTip = fileName;
        Render(review);
    }

    private void Render(PackReview review)
    {
        var remove = review.Operation == "remove";
        var detail = review.Operation == "details";
        var update = !remove && review.Installed is not null;
        var title = remove ? "Remove pack" : update ? "Update pack" : detail ? "Pack details" : "Install pack";
        ReviewTitle.Text = title;
        _installButton.Content = title;
        InstallAction.Visibility = _apply is null ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        _allowed = _apply is not null && review.Status is ("install" or "update" or "remove") && review.SkippedCount == 0 && !review.Partial;
        CancelButton.Content = _apply is null ? "Close" : "Cancel";
        RibbonHint.Text = remove ? "Catalogue changes cannot be undone in Revit." : detail ? "" : "Tools are checked in this version of Revit before installation.";
        Members.Children.Clear();
        Sources.Children.Clear();
        Details.Children.Clear();
        ReviewExtras.Children.Clear();
        Warning.Visibility = detail || remove ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        _canReviewSource = PolicyProvider.Refusal("get-tool") is null;
        var pack = review.Manifest;
        if (pack is not null)
        {
            Summary.Content = PackHeading(this, pack, "Declared publisher: " + pack.Publisher);
            var pinned = review.PublisherTrust == "pinned";
            TrustBadge.Content = CatalogueChrome.Badge(CatalogueChrome.Text(this, pinned ? "Pinned first-party pack" : "Publisher not verified", "Caption"),
                pinned ? "Success" : "Warning", pinned ? "SuccessBg" : "WarningBg");
            AddDetail("Pack ID", pack.Id);
            AddDetail("Version", pack.Version);
            AddDetail("Minimum product version", pack.MinProductVersion);
            AddDetail("Tested in Revit", pack.RevitYears is { Length: > 0 } years ? string.Join(", ", years) : "Not specified");
            AddDetail("Description", pack.Description);
            AddDetail("Publisher URL", pack.PublisherUrl);
            AddDetail("Homepage", pack.Homepage);
            AddDetail("Support", pack.Support);
            AddDetail("Licence", pack.Licence);
            AddDetail("Pack author’s instructions (untrusted)", pack.AiInstruction);
        }
        else Summary.Content = CatalogueChrome.Text(this, "The selected file could not be reviewed.");
        AddDetail("Pack fingerprint (SHA-256)", review.Identity?.Fingerprint);
        AddDetail("Current Revit", review.RevitYear?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (review.Installed is not null && review.Identity is not null && update)
        {
            Versions.Content = CatalogueChrome.Text(this, $"Installed → selected file: {review.Installed.Version} → {review.Identity.Version}", "SummaryCount");
            Versions.Visibility = WpfVisibility.Visible;
        }
        else Versions.Visibility = WpfVisibility.Collapsed;
        var messages = new List<string>();
        switch (review.Status)
        {
            case "alreadyInstalled": messages.Add("This pack is already installed. No changes are needed."); break;
            case "conflict": messages.Add("A different pack file with this version is already installed."); break;
            case "install": case "update": case "remove": case "details": break;
            case "downgradeRequired": messages.Add("The selected file is older than the installed version."); break;
            case "invalid": break;
            default: messages.Add("This pack cannot be applied."); break;
        }
        messages.AddRange(review.Warnings);
        if (review.Partial || review.SkippedCount != 0) messages.Add("The review is incomplete. No changes can be applied.");
        SetError(string.Join("\n", messages));
        if (review.Downgrade == true && _replan is not null)
        {
            var acknowledge = Check("Allow installation of the older version", _downgrade);
            acknowledge.Click += (_, _) => { _downgrade = acknowledge.IsChecked == true; Replan(); };
            ReviewExtras.Children.Add(acknowledge);
            if (!_downgrade) _allowed = false;
        }
        if (update)
        {
            var notice = CatalogueChrome.Text(this, "Locally modified tools are kept by default. Changed execution definitions require fresh run approval.");
            notice.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            ReviewExtras.Children.Add(notice);
        }
        if (review.Diff is not null)
        {
            AddDetail("Changed pack metadata", string.Join(", ", review.Diff.ChangedFields));
            if (_canReviewSource && review.Diff.ChangedFields.Length > 0)
                AddMetadata("Compare pack metadata", review.Diff.BeforeManifest, review.Diff.AfterManifest);
        }
        var changes = review.Diff?.Members.ToDictionary(member => member.OriginalName, StringComparer.Ordinal);
        var reviewedNames = new HashSet<string>(review.Members.Select(member => member.OriginalName), StringComparer.Ordinal);
        var members = review.Diff is null ? review.Members : review.Members.Concat(review.Diff.Members
            .Where(member => !reviewedNames.Contains(member.OriginalName))
            .Select(member => new PackReviewMember(member.OriginalName, member.OriginalName, member.LocallyModified, "Not yet planned", member.Before, member.After))).ToArray();
        AddsHeading.Content = CatalogueChrome.Section(this, remove ? "What will be removed" : update ? "What will change" : detail ? "Tools in this pack" : "What this pack adds", CatalogueChrome.ToolCount(members.Length));
        SourcesExpander.Header = update ? "Review code and metadata differences" : "Review source code";
        foreach (var member in members)
        {
            var change = changes is not null && changes.TryGetValue(member.OriginalName, out var diff) ? diff : null;
            var after = change?.After ?? member.After;
            var before = change?.Before ?? member.Before;
            var shown = after ?? before;
            var row = new DockPanel { MinHeight = 44, Margin = new Thickness(0, 4, 0, 4) };
            var badges = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(badges, Dock.Right);
            row.Children.Add(badges);
            if (change is not null) AddBadge(Caption(change.Change), change.Change == "removed" ? "Warning" : "Link", change.Change == "removed" ? "WarningBg" : "SelectedTint");
            if (shown is not null && !remove)
            {
                AddBadge(shown.Mode == "action" ? "Changes model" : "No declared model changes");
                if (shown.Form?.Any(block => block.Kind == "file" && block.Direction == "out") == true) AddBadge("Writes a file");
            }
            if (member.LocallyModified) AddBadge("Locally modified", "Warning", "WarningBg");
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(labels);
            var name = shown?.Label ?? member.OriginalName;
            var label = CatalogueChrome.Name(this, name);
            label.FontWeight = FontWeights.SemiBold;
            labels.Children.Add(label);
            labels.Children.Add(CatalogueChrome.Text(this, member.FinalName + (detail ? "" : " · " + Caption(member.Disposition)), "Caption"));
            if (shown is not null) labels.Children.Add(CatalogueChrome.Text(this, shown.Description, "Caption"));
            if (member.LocallyModified && after is not null && _replan is not null)
            {
                var replace = Check("Replace local changes to " + name, _replacements.Contains(member.OriginalName));
                replace.Click += (_, _) =>
                {
                    if (replace.IsChecked == true) _replacements.Add(member.OriginalName);
                    else _replacements.Remove(member.OriginalName);
                    Replan();
                };
                labels.Children.Add(replace);
            }
            if (change?.ChangedFields.Length > 0)
                labels.Children.Add(CatalogueChrome.Text(this, "Changed: " + string.Join(", ", change.ChangedFields), "Caption"));
            if (before is not null && (update || remove || detail)) AddSource((detail ? "" : "Installed: ") + name, before);
            if (after is not null) AddSource((update ? "Selected file: " : "") + name, after);
            if (change?.ChangedFields.Length > 0 && _canReviewSource) AddMetadata("Compare details: " + name, before, after);
            var separator = new Border { Child = row, BorderThickness = new Thickness(0, Members.Children.Count == 0 ? 0 : 1, 0, 0) };
            separator.SetResourceReference(Border.BorderBrushProperty, "Border");
            Members.Children.Add(separator);

            void AddBadge(string text, string foreground = "Link", string background = "SelectedTint") =>
                badges.Children.Add(CatalogueChrome.Badge(CatalogueChrome.Text(this, text, "Caption"), foreground, background));
        }
        if (!_canReviewSource && review.Members.Length != 0)
        {
            Sources.Children.Add(CatalogueChrome.Text(this, "Workstation policy does not allow source review."));
            if (!remove) _allowed = false;
        }
        SourcesExpander.Visibility = Sources.Children.Count == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        if (pack is not null && !remove && !update && !detail && review.Members.Length != 0)
            ReviewExtras.Children.Add(RibbonPreview(pack, review.Members));
        UpdateApproval();

        void AddDetail(string label, string? value)
        {
            if (!string.IsNullOrEmpty(value)) Details.Children.Add(CatalogueChrome.Text(this, $"{label}: {value}", "Caption"));
        }
    }

    private Border RibbonPreview(PackManifest pack, PackReviewMember[] members)
    {
        var preview = new StackPanel();
        preview.Children.Add(CatalogueChrome.Section(this, "Ribbon preview", "New panel to the right of Model MCP"));
        var ribbon = new DockPanel();
        preview.Children.Add(ribbon);
        var main = new DockPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        var logo = CatalogueChrome.Logo(24);
        logo.Margin = new Thickness(0, 0, 6, 0);
        main.Children.Add(logo);
        main.Children.Add(CatalogueChrome.Text(this, "Model MCP", "Caption"));
        ribbon.Children.Add(main);
        var panel = new StackPanel();
        ribbon.Children.Add(panel);
        var layout = PackRibbonPlan.Position(members.Length);
        System.Windows.Controls.Panel buttons = layout == PackRibbonPlan.Placement.Small ? new StackPanel() : new WrapPanel();
        panel.Children.Add(buttons);
        var more = layout == PackRibbonPlan.Placement.Overflow;
        var small = layout == PackRibbonPlan.Placement.Small;
        foreach (var member in members.Take(more ? 1 : members.Length))
        {
            var tool = member.After;
            var label = tool?.Label ?? member.OriginalName;
            var button = new DockPanel { Margin = new Thickness(4), MaxWidth = small ? 300 : 128 };
            var size = small ? 16 : 32;
            var icon = new Image
            {
                Width = size,
                Height = size,
                Margin = new Thickness(0, 0, small ? 6 : 0, small ? 0 : 4),
                Source = ToolIcons.Load(new ToolPresentation { SmallPng = tool?.Icon16 ?? "", LargePng = tool?.Icon32 ?? "" }, size, HouseTheme.IsDark(this))
            };
            DockPanel.SetDock(icon, small ? Dock.Left : Dock.Top);
            button.Children.Add(icon);
            var caption = CatalogueChrome.Text(this, label + (more ? $"\nMore tools ({members.Length})" : ""), "Caption");
            if (!small) caption.TextAlignment = TextAlignment.Center;
            button.Children.Add(caption);
            buttons.Children.Add(button);
        }
        panel.Children.Add(CatalogueChrome.Badge(CatalogueChrome.Name(this, pack.Name, "Caption")));
        return new Border { Child = preview, Style = (Style)FindResource("Card"), Margin = new Thickness(0, 8, 0, 0) };
    }

    private static string Caption(string value) => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value.Substring(1).Replace('_', ' ');

    private CheckBox Check(string content, bool selected)
    {
        var check = new CheckBox { Content = CatalogueChrome.Text(this, content), IsChecked = selected, Margin = new Thickness(0, 8, 0, 0) };
        check.SetResourceReference(FrameworkElement.FocusVisualStyleProperty, "HouseFocus");
        return check;
    }

    private void AddSource(string title, PackExchangeMember member)
    {
        if (!_canReviewSource) return;
        AddReviewButton(title, () =>
        {
            if (PolicyProvider.Refusal("get-tool") is string refusal) { SetError(refusal); return; }
            var tool = ToolShare.FromMember(member).ToDefinition(member.Name, "", "", "");
            new ToolCodeWindow(tool, title) { Owner = this }.ShowDialog();
        });
    }

    private void AddMetadata<T>(string title, T? before, T? after) where T : class
    {
        AddReviewButton(title, () =>
        {
            if (PolicyProvider.Refusal("get-tool") is string refusal) { SetError(refusal); return; }
            var beforeText = before is PackExchangeMember current ? ToolJson.Serialize(current with { Code = "" }) : ToolJson.Serialize(before);
            var afterText = after is PackExchangeMember incoming ? ToolJson.Serialize(incoming with { Code = "" }) : ToolJson.Serialize(after);
            var details = new Window { Owner = this, Title = "Pack differences", Width = 720, Height = 600, MinWidth = 520, MinHeight = 420, ShowInTaskbar = false };
            HouseTheme.Attach(details);
            var layout = new DockPanel();
            details.Content = layout;
            var heading = CatalogueChrome.Header(details, title, "Installed and selected file");
            DockPanel.SetDock(heading, Dock.Top);
            layout.Children.Add(heading);
            var footer = CatalogueChrome.Footer(details);
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(footer);
            var content = new StackPanel { Margin = new Thickness(20, 8, 20, 16) };
            AddValue("Installed", beforeText);
            AddValue("Selected file", afterText);
            layout.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content });
            details.ShowDialog();

            void AddValue(string section, string value)
            {
                content.Children.Add(CatalogueChrome.Section(details, section));
                var field = new TextBox { Text = value, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Style = (Style)details.FindResource("HouseTextField") };
                System.Windows.Automation.AutomationProperties.SetName(field, section);
                content.Children.Add(field);
            }
        });
    }

    private void AddReviewButton(string title, Action action)
    {
        var button = new Button { Content = CatalogueChrome.Text(this, title), Style = (Style)FindResource("HouseLinkButton") };
        button.Click += (_, _) => action();
        Sources.Children.Add(button);
    }

    private void Replan()
    {
        try { if (_replan is not null) Render(_replan(_downgrade, _replacements)); }
        catch (Exception exception) { _allowed = false; UpdateApproval(); SetError(exception.Message); }
    }

    private void SetError(string message)
    {
        MemberWarning.Text = message;
        MemberWarning.Visibility = message.Length == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
    }

    internal static DockPanel PackHeading(Window window, PackManifest pack, string summary)
    {
        var panel = new DockPanel();
        var glyph = CatalogueChrome.Briefcase(20);
        if (pack.Icon32 is not null)
        {
            try { glyph.Source = ToolIcons.Decode(pack.Icon32, 32); }
            catch (Exception exception) when (exception is ArgumentException or FormatException or System.IO.IOException or NotSupportedException or InvalidOperationException) { }
        }
        var tile = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(4), Child = glyph, Margin = new Thickness(0, 0, 8, 0) };
        tile.SetResourceReference(Border.BackgroundProperty, "SelectedTint");
        panel.Children.Add(tile);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = CatalogueChrome.Name(window, pack.Name, tooltip: $"{pack.Name} {pack.Version}");
        title.FontWeight = FontWeights.SemiBold;
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var version = new Run(" " + pack.Version) { FontSize = 11 };
        version.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Muted");
        title.Inlines.Add(version);
        labels.Children.Add(title);
        labels.Children.Add(CatalogueChrome.Name(window, summary, "Caption"));
        panel.Children.Add(labels);
        return panel;
    }

    private void UpdateApproval() =>
        _installButton.IsEnabled = _allowed && !_busy && (_foreground is null || IsActive && _foreground.ElapsedMilliseconds >= 1500);

    private void RequestStop()
    {
        _cancellation?.Cancel();
        CancelButton.IsEnabled = false;
        RibbonHint.Text = "Stopping. The current compile can finish.";
    }

    private async void InstallClick(object sender, RoutedEventArgs args)
    {
        if (_apply is null || !_installButton.IsEnabled || _busy) return;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _busy = true;
        UpdateApproval();
        ReviewExtras.IsEnabled = false;
        Members.IsEnabled = false;
        CancelButton.IsCancel = false;
        CancelButton.Content = "Stop";
        RibbonHint.Text = "Checking and applying the reviewed pack…";
        try
        {
            Outcome = await _apply(cancellation.Token);
            _busy = false;
            DialogResult = true;
        }
        catch (OperationCanceledException) { SetError("Stopped. No pack changes were applied."); }
        catch (Exception exception) { SetError(exception.Message); _allowed = false; }
        finally
        {
            _busy = false;
            _cancellation = null;
            CancelButton.IsEnabled = true;
            CancelButton.IsCancel = true;
            CancelButton.Content = "Cancel";
            Members.IsEnabled = true;
            ReviewExtras.IsEnabled = true;
            RibbonHint.Text = "Installation does not run tools.";
            UpdateApproval();
        }
    }
}
