using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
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
        Icon = AppDialog.LoadAppIcon();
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
        if (review.Status == "update" && _defaultDiff is not null) CodeTab.IsChecked = true;
    }

    private void RefreshGlyph() => PageGlyph.Content = BimIconKit.CreateWpfIcon(_pageGlyph, BimAccent.Blue, 25);

    private void Render(PackReview review)
    {
        var remove = review.Operation == "remove";
        var detail = review.Operation == "details";
        var update = !remove && review.Installed is not null;
        var title = remove ? Loc.T("Remove pack") : update ? Loc.T("Update pack") : detail ? Loc.T("Pack details") : Loc.T("Install pack");
        Title = title;
        _pageGlyph = update ? "batch-layers" : "sheet-pack";
        RefreshGlyph();
        ReviewTitle.Text = review.Manifest is null ? title : detail ? review.Manifest.Name :
            remove ? Loc.F("Remove {0}", review.Manifest.Name) : update ? Loc.F("Update {0}", review.Manifest.Name) : Loc.F("Install {0}", review.Manifest.Name);
        _installButton.Content = title;
        InstallAction.Visibility = _apply is null ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        _allowed = _apply is not null && review.Status is ("install" or "update" or "remove") && review.SkippedCount == 0 && !review.Partial;
        CancelButton.Content = _apply is null ? Loc.T("Close") : Loc.T("Cancel");
        Members.Children.Clear();
        Sources.Children.Clear();
        CodeContent.Content = null;
        _defaultSource = null;
        _defaultDiff = null;
        Details.Children.Clear();
        ReviewExtras.Children.Clear();
        Warning.Visibility = detail || remove ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        _canReviewSource = ConsentSession.Refusal("get-tool", true) is null;
        var pack = review.Manifest;
        if (pack is not null)
        {
            var facts = new StackPanel();
            facts.Children.Add(CatalogueChrome.Text(this, Loc.T("Publisher named in the pack"), "Caption"));
            facts.Children.Add(CatalogueChrome.Text(this, DisplayText.Line(pack.Publisher), "SectionHeading"));
            if (pack.RevitYears is { Length: > 0 } supported)
                facts.Children.Add(CatalogueChrome.Text(this, $"Revit {DisplayText.Years(supported)}", "Caption"));
            Summary.Content = facts;
            var pinned = review.Identity is not null && FirstPartyPacks.IsPinned(review.Identity);
            TrustBadge.Content = CatalogueChrome.Badge(CatalogueChrome.Text(this, pinned ? Loc.T("From the Model MCP catalog") : Loc.T("Publisher not verified"), "Caption"),
                pinned ? "Success" : "Warning", pinned ? "SuccessBg" : "WarningBg");
            AddDetail(Loc.T("Pack ID"), pack.Id);
            AddDetail(Loc.T("Version"), pack.Version);
            AddDetail(Loc.T("Minimum product version"), pack.MinProductVersion);
            AddDetail(Loc.T("Supported Revit versions"), pack.RevitYears is { Length: > 0 } years ? DisplayText.Years(years) : Loc.T("Not specified"));
            AddDetail(Loc.T("Description"), pack.Description);
            AddDetail(Loc.T("Publisher URL"), pack.PublisherUrl);
            AddDetail(Loc.T("Homepage"), pack.Homepage);
            AddDetail(Loc.T("Support", "pack contact"), pack.Support);
            AddDetail(Loc.T("Licence"), pack.Licence);
            AddDetail(Loc.T("Pack author’s instructions (untrusted)"), pack.AiInstruction);
        }
        else Summary.Content = CatalogueChrome.Text(this, Loc.T("The selected file could not be reviewed."));
        AddDetail(Loc.T("Pack fingerprint (SHA-256)"), review.Identity?.Fingerprint);
        AddDetail(Loc.T("Current Revit"), review.RevitYear?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        VersionChange.Text = review.Installed is not null && review.Identity is not null && update
            ? $"{review.Installed.Version} → {review.Identity.Version}" : "";
        Versions.Content = pack is null || update ? null : CatalogueChrome.Text(this, Loc.F("Version {0}", pack.Version), "SectionHeading");
        Versions.Visibility = Versions.Content is null ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        var messages = new List<string>();
        switch (review.Status)
        {
            case "alreadyInstalled": messages.Add(Loc.T("This pack is already installed. No changes are needed.")); break;
            case "conflict": messages.Add(Loc.T("A different pack file with this version is already installed.")); break;
            case "install": case "update": case "remove": case "details": break;
            case "downgradeRequired": messages.Add(Loc.T("The selected file is older than the installed version.")); break;
            case "invalid": break;
            default: messages.Add(Loc.T("This pack cannot be applied.")); break;
        }
        messages.AddRange(review.Warnings.Select(warning => Loc.Message(warning)));
        if (review.Partial || review.SkippedCount != 0) messages.Add(Loc.T("The review is incomplete. No changes can be applied."));
        if (review.Downgrade == true && _replan is not null)
        {
            var acknowledge = Check(Loc.T("Allow installation of the older version"), _downgrade);
            acknowledge.Click += (_, _) => { _downgrade = acknowledge.IsChecked == true; Replan(); };
            ReviewExtras.Children.Add(acknowledge);
            if (!_downgrade) _allowed = false;
        }
        if (update)
        {
            var notice = CatalogueChrome.Text(this, Loc.T("Locally modified tools are kept by default. Changed execution definitions require fresh run approval."));
            notice.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            ReviewExtras.Children.Add(notice);
        }
        if (review.Diff is not null)
        {
            AddDetail(Loc.T("Changed pack metadata"), string.Join(", ", review.Diff.ChangedFields));
            if (_canReviewSource && review.Diff.ChangedFields.Length > 0)
                AddMetadata(Loc.T("Compare pack metadata"), review.Diff.BeforeManifest, review.Diff.AfterManifest);
        }
        var changes = review.Diff?.Members.ToDictionary(member => member.OriginalName, StringComparer.Ordinal);
        var reviewedNames = new HashSet<string>(review.Members.Select(member => member.OriginalName), StringComparer.Ordinal);
        var members = review.Diff is null ? review.Members : review.Members.Concat(review.Diff.Members
            .Where(member => !reviewedNames.Contains(member.OriginalName))
            .Select(member => new PackReviewMember(member.OriginalName, member.OriginalName, member.LocallyModified, Loc.T("Not yet planned"), member.Before, member.After))).ToArray();
        AddsHeading.Content = CatalogueChrome.Section(this, remove ? Loc.T("What will be removed") : update ? Loc.T("What will change") :
            detail ? Loc.T("Tools in this pack") : Loc.T("What this pack adds"), CatalogueChrome.ToolCount(members.Length));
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
            if (change is not null) AddBadge(Caption(ChangeText(change.Change)), change.Change == "removed" ? "Warning" : "Link", change.Change == "removed" ? "WarningBg" : "SelectedTint");
            if (shown is not null && !remove)
            {
                if (shown.Mode == "action") AddBadge(Loc.T("Edits model"), "Warning", "WarningBg");
                if (shown.Form?.Any(block => block.Kind == "file" && block.Direction == "out") == true) AddBadge(Loc.T("Writes files"));
            }
            if (member.LocallyModified) AddBadge(Loc.T("Locally modified"), "Warning", "WarningBg");
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(labels);
            var name = DisplayText.Line(shown?.Label ?? member.OriginalName);
            var label = CatalogueChrome.Name(this, name);
            label.FontWeight = FontWeights.SemiBold;
            labels.Children.Add(label);
            if (shown is not null) labels.Children.Add(CatalogueChrome.Text(this, DisplayText.Block(shown.Description), "Caption"));
            if (!detail && (shown is null || member.FinalName != member.OriginalName || member.LocallyModified))
                labels.Children.Add(CatalogueChrome.Text(this, $"{member.FinalName} · {Caption(DispositionText(member.Disposition))}", "Caption"));
            if (member.LocallyModified && after is not null && _replan is not null)
            {
                var replace = Check(Loc.F("Replace local changes to {0}", name), _replacements.Contains(member.OriginalName));
                replace.Click += (_, _) =>
                {
                    if (replace.IsChecked == true) _replacements.Add(member.OriginalName);
                    else _replacements.Remove(member.OriginalName);
                    Replan();
                };
                labels.Children.Add(replace);
            }
            if (change?.ChangedFields.Length > 0)
                labels.Children.Add(CatalogueChrome.Text(this, Loc.F("Changed: {0}", string.Join(", ", change.ChangedFields)), "Caption"));
            if (before is not null && after is not null && update && before.Code != after.Code)
                AddSource(name, after, before);
            else if (after is not null) AddSource(name, after);
            else if (before is not null) AddSource(name, before);
            if (change?.ChangedFields.Length > 0 && _canReviewSource) AddMetadata(Loc.F("Details: {0}", name), before, after);
            var separator = new Border { Child = row, BorderThickness = new Thickness(0, Members.Children.Count == 0 ? 0 : 1, 0, 0) };
            separator.SetResourceReference(Border.BorderBrushProperty, "Border");
            Members.Children.Add(separator);

            void AddBadge(string text, string foreground = "Link", string background = "SelectedTint") =>
                badges.Children.Add(CatalogueChrome.Badge(CatalogueChrome.Text(this, text, "Caption"), foreground, background));
        }
        if (!_canReviewSource && review.Members.Length != 0)
        {
            Sources.Children.Add(CatalogueChrome.Text(this, Loc.T("Workstation policy does not allow source review.")));
            if (!remove) _allowed = false;
        }
        CodeTab.Content = Loc.F("Code ({0})", members.Length);
        CodeTab.Visibility = Sources.Children.Count == 0 ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        if (CodeTab.Visibility == WpfVisibility.Collapsed) OverviewTab.IsChecked = true;
        ChangePage(this, new RoutedEventArgs());
        var blocking = review.Status is not ("install" or "update" or "remove" or "details") || review.Partial || review.SkippedCount != 0
            || (_apply is not null && !_allowed);
        SetError(string.Join("\n", messages), blocking);
        UpdateApproval();

        void AddDetail(string label, string? value)
        {
            if (!string.IsNullOrEmpty(value)) Details.Children.Add(CatalogueChrome.Text(this, $"{label}: {DisplayText.Block(value)}", "Caption"));
        }
    }

    private static string Caption(string value) => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value.Substring(1).Replace('_', ' ');

    private static string ChangeText(string change) => change switch
    {
        "added" => Loc.T("added"),
        "removed" => Loc.T("removed"),
        "changed" => Loc.T("changed"),
        "unchanged" => Loc.T("unchanged"),
        _ => change
    };

    /// <summary>What the change does with a tool, for example "install" or "preserve", in the interface language.</summary>
    internal static string DispositionText(string disposition) => disposition switch
    {
        "install" => Loc.T("install"),
        "replace" => Loc.T("replace"),
        "preserve" => Loc.T("preserve"),
        "unchanged" => Loc.T("unchanged"),
        "remove" => Loc.T("remove"),
        "detach" => Loc.T("detach"),
        "missing" => Loc.T("missing"),
        _ => disposition
    };

    private CheckBox Check(string content, bool selected)
    {
        var check = new CheckBox { Content = CatalogueChrome.Text(this, content), IsChecked = selected, Margin = new Thickness(0, 8, 0, 0) };
        check.SetResourceReference(FrameworkElement.FocusVisualStyleProperty, "HouseFocus");
        return check;
    }

    private void ChangePage(object sender, RoutedEventArgs args)
    {
        // The markup checks the first tab before the pages exist.
        if (!IsInitialized) return;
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
            if (ConsentSession.Refusal("get-tool", true) is string refusal)
            {
                CodeContent.Content = null;
                SetError(Loc.Message(refusal));
                return;
            }
            try { action(); }
            catch (Exception exception) when (exception is ArgumentException or InvalidDataException)
            {
                CodeContent.Content = null;
                SetError(Loc.Message(exception.Message));
            }
        }
    }

    private void Replan()
    {
        try { if (_replan is not null) Render(_replan(_downgrade, _replacements)); }
        catch (Exception exception) { _allowed = false; UpdateApproval(); SetError(Loc.Message(exception.Message)); }
    }

    private void SetError(string message, bool blocking = true)
    {
        MemberWarning.Text = message;
        MemberWarning.ToolTip = null;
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
        RibbonHint.Text = Loc.T("Stopping. The current check can finish.");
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
        CancelButton.Content = Loc.T("Stop");
        RibbonHint.Text = Loc.T("Checking and applying the reviewed pack…");
        try
        {
            Outcome = await _apply(cancellation.Token);
            _busy = false;
            DialogResult = true;
        }
        catch (OperationCanceledException) { SetError(Loc.T("Stopped. No pack changes were applied.")); }
        catch (Exception exception)
        {
            SetError(Loc.Message(exception.Message));
            _allowed = false;
            // The compiler lines are for the author of the pack, so they stay out of the message.
            if (exception is ArgumentException { InnerException: { } cause })
            {
                var details = Loc.Message(cause.Message);
                MemberWarning.ToolTip = details;
                Details.Children.Add(CatalogueChrome.Text(this, details, "Caption"));
            }
        }
        finally
        {
            _busy = false;
            _cancellation = null;
            CancelButton.IsEnabled = true;
            CancelButton.IsCancel = true;
            CancelButton.Content = Loc.T("Cancel");
            Members.IsEnabled = true;
            ReviewExtras.IsEnabled = true;
            RibbonHint.Text = "";
            UpdateApproval();
        }
    }
}
