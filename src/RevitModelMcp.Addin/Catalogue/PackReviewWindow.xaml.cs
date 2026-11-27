using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Policy;
using RevitModelMcp.Ui.Kit;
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
    private Action? _defaultSource;
    private Action? _defaultDiff;
    private string _pageGlyph = "sheet-pack";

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
        ReviewTitle.ToolTip = fileName;
        KitTheme.ThemeChanged += RefreshGlyph;
        Closed += (_, _) => KitTheme.ThemeChanged -= RefreshGlyph;
        Render(review);
        if (review.Status == "update" && _defaultDiff is not null)
        {
            CodeTab.IsChecked = true;
            ChangePage(this, new RoutedEventArgs());
        }
    }

    private void RefreshGlyph() => PageGlyph.Content = BimIconKit.CreateWpfIcon(_pageGlyph, BimAccent.Blue, 25);

    private void Render(PackReview review)
    {
        var remove = review.Operation == "remove";
        var detail = review.Operation == "details";
        var update = !remove && review.Installed is not null;
        var title = remove ? "Remove pack" : update ? "Update pack" : detail ? "Pack details" : "Install pack";
        Title = title;
        _pageGlyph = update ? "batch-layers" : "sheet-pack";
        RefreshGlyph();
        ReviewTitle.Text = review.Manifest is null ? title : detail ? review.Manifest.Name : $"{(remove ? "Remove" : update ? "Update" : "Install")} {review.Manifest.Name}";
        _installButton.Content = title;
        InstallAction.Visibility = _apply is null ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        _allowed = _apply is not null && review.Status is ("install" or "update" or "remove") && review.SkippedCount == 0 && !review.Partial;
        CancelButton.Content = _apply is null ? "Close" : "Cancel";
        Members.Children.Clear();
        Sources.Children.Clear();
        CodeContent.Content = null;
        _defaultSource = null;
        _defaultDiff = null;
        Details.Children.Clear();
        ReviewExtras.Children.Clear();
        Warning.Visibility = detail || remove ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        _canReviewSource = PolicyProvider.Refusal("get-tool") is null;
        var pack = review.Manifest;
        if (pack is not null)
        {
            var facts = new StackPanel();
            facts.Children.Add(CatalogueChrome.Text(this, "Declared publisher", "Caption"));
            facts.Children.Add(CatalogueChrome.Text(this, pack.Publisher, "SectionHeading"));
            if (pack.RevitYears is { Length: > 0 } supported)
                facts.Children.Add(CatalogueChrome.Text(this, $"Revit {string.Join(", ", supported)}", "Caption"));
            Summary.Content = facts;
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
        VersionChange.Text = review.Installed is not null && review.Identity is not null && update
            ? $"{review.Installed.Version} → {review.Identity.Version}" : "";
        Versions.Content = pack is null || update ? null : CatalogueChrome.Text(this, $"Version {pack.Version}", "SectionHeading");
        Versions.Visibility = Versions.Content is null ? WpfVisibility.Collapsed : WpfVisibility.Visible;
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
                if (shown.Mode == "action") AddBadge("Edits model", "Warning", "WarningBg");
                if (shown.Form?.Any(block => block.Kind == "file" && block.Direction == "out") == true) AddBadge("Writes files");
            }
            if (member.LocallyModified) AddBadge("Locally modified", "Warning", "WarningBg");
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(labels);
            var name = shown?.Label ?? member.OriginalName;
            var label = CatalogueChrome.Name(this, name);
            label.FontWeight = FontWeights.SemiBold;
            labels.Children.Add(label);
            if (shown is not null) labels.Children.Add(CatalogueChrome.Text(this, shown.Description, "Caption"));
            if (!detail && (shown is null || member.FinalName != member.OriginalName || member.LocallyModified))
                labels.Children.Add(CatalogueChrome.Text(this, $"{member.FinalName} · {Caption(member.Disposition)}", "Caption"));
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
            if (before is not null && after is not null && update && before.Code != after.Code)
                AddSource(name, after, before);
            else if (after is not null) AddSource(name, after);
            else if (before is not null) AddSource(name, before);
            if (change?.ChangedFields.Length > 0 && _canReviewSource) AddMetadata("Details: " + name, before, after);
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
        CodeTab.Content = $"Code ({members.Length})";
        CodeTab.Visibility = Sources.Children.Count == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        if (CodeTab.Visibility == WpfVisibility.Collapsed) OverviewTab.IsChecked = true;
        ChangePage(this, new RoutedEventArgs());
        if (pack is not null && !remove && !update && !detail && review.Members.Length != 0)
            ReviewExtras.Children.Add(RibbonPreview(pack, review.Members));
        var blocking = review.Status is not ("install" or "update" or "remove" or "details") || review.Partial || review.SkippedCount != 0
            || (_apply is not null && !_allowed);
        SetError(string.Join("\n", messages), blocking);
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
                Source = ToolIcons.Load(new ToolPresentation { SmallPng = tool?.Icon16 ?? "", LargePng = tool?.Icon32 ?? "" }, size, toolName: member.OriginalName)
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

    private void ChangePage(object sender, RoutedEventArgs args)
    {
        var code = CodeTab.IsChecked == true;
        Overview.Visibility = code ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        CodePage.Visibility = code ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        if (code && CodeContent.Content is null) (_defaultDiff ?? _defaultSource)?.Invoke();
    }

    private void AddSource(string title, PackExchangeMember member, PackExchangeMember? before = null)
    {
        if (!_canReviewSource) return;
        AddReviewButton(title, () =>
        {
            CodeSource.ValidateDisplayText(member.Code);
            var viewer = new CodeDiffViewer();
            if (before is null) viewer.SetCSharpSource(member.Code);
            else
            {
                CodeSource.ValidateDisplayText(before.Code);
                viewer.ShowChanges(before.Code, member.Code);
            }
            CodeContent.Content = viewer;
        }, changed: before is not null);
    }

    private void AddMetadata<T>(string title, T? before, T? after) where T : class
    {
        AddReviewButton(title, () =>
        {
            var beforeText = before is PackExchangeMember current ? ToolJson.Serialize(current with { Code = "" }) : ToolJson.Serialize(before);
            var afterText = after is PackExchangeMember incoming ? ToolJson.Serialize(incoming with { Code = "" }) : ToolJson.Serialize(after);
            var viewer = new CodeDiffViewer();
            viewer.ShowChanges(beforeText, afterText);
            CodeContent.Content = viewer;
        }, metadata: true);
    }

    private void AddReviewButton(string title, Action action, bool metadata = false, bool changed = false)
    {
        var button = new Button { Content = CatalogueChrome.Text(this, title), Style = (Style)FindResource("HouseLinkButton") };
        button.Click += (_, _) => Show();
        Sources.Children.Add(button);
        if (!metadata) _defaultSource ??= Show;
        if (changed) _defaultDiff ??= Show;

        void Show()
        {
            if (PolicyProvider.Refusal("get-tool") is string refusal)
            {
                CodeContent.Content = null;
                SetError(refusal);
                return;
            }
            try { action(); }
            catch (Exception exception) when (exception is ArgumentException or InvalidDataException)
            {
                CodeContent.Content = null;
                SetError(exception.Message);
            }
        }
    }

    private void Replan()
    {
        try { if (_replan is not null) Render(_replan(_downgrade, _replacements)); }
        catch (Exception exception) { _allowed = false; UpdateApproval(); SetError(exception.Message); }
    }

    private void SetError(string message, bool blocking = true)
    {
        MemberWarning.Text = message;
        ReviewAlert.SetResourceReference(StyleProperty, blocking ? "AlertError" : "AlertInfo");
        MemberWarning.SetResourceReference(TextBlock.ForegroundProperty, blocking ? "Error" : "TextBody");
        ReviewAlert.Visibility = message.Length == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
    }

    internal static DockPanel PackHeading(Window window, PackManifest pack)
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
            RibbonHint.Text = "";
            UpdateApproval();
        }
    }
}
