using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using RevitModelMcp.Activity;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Consent;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Policy;
using RevitModelMcp.Ui.Kit;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;
using Visibility = System.Windows.Visibility;

namespace RevitModelMcp.Control;

internal static class ToolShareDialogs
{
    private static Window Dialog(Window owner, string title, double width, double height)
    {
        var dialog = new Window
        {
            Owner = owner,
            Title = title,
            Icon = AppDialog.LoadAppIcon(),
            Width = width,
            Height = height,
            MinWidth = Math.Min(width, 500),
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        HouseTheme.Attach(dialog);
        return dialog;
    }

    private static void Identify(DependencyObject control, string id, string name)
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, name);
    }

    private static TextBlock Text(string text, bool muted = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        block.SetResourceReference(TextBlock.ForegroundProperty, muted ? "Muted" : "TextBody");
        return block;
    }

    private static DockPanel SelectionHeader(CheckBox selectAll, TextBlock count)
    {
        var header = new DockPanel { Margin = new Thickness(0, 12, 0, 8) };
        DockPanel.SetDock(count, Dock.Right); header.Children.Add(count); header.Children.Add(selectAll);
        return header;
    }

    private static StackPanel Footer(Window dialog, DockPanel root, Button cancel, Button action, string? warning = null, string? hint = null)
    {
        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        if (warning is not null) footer.Children.Add(Warning(dialog, warning));
        if (hint is not null) footer.Children.Add(Text(hint, true));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        action.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(cancel); buttons.Children.Add(action); footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        return footer;
    }

    private static Border Warning(Window dialog, string text)
    {
        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new System.Windows.Shapes.Path
        {
            Data = (Geometry)dialog.FindResource("Icon.Warning"),
            Style = (Style)dialog.FindResource("KitGlyph"),
            VerticalAlignment = VerticalAlignment.Top
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "Warning");
        line.Children.Add(icon);
        var message = Text(text);
        Grid.SetColumn(message, 1); line.Children.Add(message);
        var alert = new Border { Child = line };
        alert.SetResourceReference(FrameworkElement.StyleProperty, "AlertWarning");
        return alert;
    }

    private static string FieldName(string field) => field switch
    {
        "name" => Loc.T("name", "tool field"),
        "label" => Loc.T("label", "tool field"),
        "description" => Loc.T("description", "tool field"),
        "parameters" => Loc.T("parameters", "tool field"),
        "code" => Loc.T("code", "tool field"),
        "tests" => Loc.T("tests", "tool field"),
        _ => field
    };

    internal static string Export(UIApplication application, Window owner, string? name = null, PackManifest? pack = null)
    {
        if (ConsentSession.Refusal("get-tool", true) is string refusal) throw new InvalidOperationException(refusal);
        var shares = MyTools.Store.List()
            .Select(tool => ToolShare.From(tool, MyTools.Presentation.Get(tool.Name, ToolArguments.Title(tool.Parameters))))
            .OrderBy(share => share.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var dialog = Dialog(owner, Loc.T("Export tools"), 560, 560);
        var root = new DockPanel { Margin = new Thickness(20) };
        var action = new Button { Style = (Style)dialog.FindResource("PrimaryButton"), IsDefault = true };
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true };
        Identify(action, "Export.Confirm", Loc.T("Export tools")); Identify(cancel, "Export.Cancel", Loc.T("Cancel"));
        Footer(dialog, root, cancel, action, hint: Loc.T("Remembered inputs, ribbon order, author, dates, history and approval data are never in the file."));
        var all = new CheckBox { Content = Loc.T("Select all"), IsThreeState = false };
        Identify(all, "Export.SelectAll", Loc.T("Select all"));
        var count = Text("", true);
        var header = SelectionHeader(all, count); DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var rows = new StackPanel();
        var checks = new List<(ToolShare Share, CheckBox Check)>();
        var updating = false;
        var mixed = false;
        void Update()
        {
            if (updating) return;
            updating = true;
            var selected = checks.Count(entry => entry.Check.IsChecked == true);
            mixed = selected > 0 && selected < checks.Count;
            all.IsChecked = selected == 0 ? false : selected == checks.Count ? true : null;
            count.Text = Loc.F("{0} selected", selected);
            action.Content = Loc.N("Export tool…", "Export {0} tools…", selected); action.IsEnabled = selected != 0;
            AutomationProperties.SetName(action, action.Content.ToString());
            updating = false;
        }
        foreach (var share in shares)
        {
            var line = new Grid { Height = 36 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            var check = new CheckBox
            {
                IsChecked = name is null || name == share.Name,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            Identify(check, $"Export.Row.{share.Name}.Check", Loc.F("Export {0}", share.Label));
            line.Children.Add(check);
            var label = Text(share.Label); label.FontSize = 13; label.FontWeight = FontWeights.SemiBold; label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(label, 1); line.Children.Add(label);
            var description = Text(share.Description, true);
            description.TextWrapping = TextWrapping.NoWrap; description.TextTrimming = TextTrimming.CharacterEllipsis;
            description.Margin = new Thickness(8, 0, 8, 0);
            Grid.SetColumn(description, 2); line.Children.Add(description);
            checks.Add((share, check));
            check.Checked += (_, _) => Update();
            check.Unchecked += (_, _) => Update();
            rows.Children.Add(new Border { Style = (Style)dialog.FindResource("RowHover"), Child = line, ToolTip = share.Name });
        }
        void SelectAllChanged(object sender, RoutedEventArgs args)
        {
            if (updating) return;
            var selected = all.IsChecked == true || mixed;
            updating = true;
            try
            {
                foreach (var entry in checks) entry.Check.IsChecked = selected;
            }
            finally { updating = false; }
            Update();
        }
        all.Checked += SelectAllChanged;
        all.Unchecked += SelectAllChanged;
        action.Click += (_, _) => dialog.DialogResult = true;
        root.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = root; Update();
        if (dialog.ShowDialog() != true) return Loc.T("Export canceled.");
        if (ConsentSession.Refusal("get-tool", true) is string exportRefusal) throw new InvalidOperationException(exportRefusal);
        var selectedShares = checks.Where(entry => entry.Check.IsChecked == true).Select(entry => entry.Share).ToArray();
        var findings = ToolShare.FindPrivateDataBatch(selectedShares, LocalTerms(application));
        if (findings.Any(result => result.Incomplete || result.Data?.TotalCount > 0) && !ConfirmExport(owner, findings)) return Loc.T("Export canceled.");
        var single = pack is null && selectedShares.Length == 1;
        var picker = new SaveFileDialog
        {
            FileName = single ? selectedShares[0].Name + ".mcptool.json" : "model-mcp-tools.mcptools.json",
            Filter = single ? Loc.T("Model MCP tool") + " (*.mcptool.json)|*.mcptool.json" : Loc.T("Model MCP tools") + " (*.mcptools.json)|*.mcptools.json",
            OverwritePrompt = true
        };
        if (picker.ShowDialog(owner) != true) return Loc.T("Export canceled.");
        if (ConsentSession.Refusal("get-tool", true) is string writeRefusal) throw new InvalidOperationException(writeRefusal);
        var text = pack is not null ? ToolShare.ToPackText(ToolShare.CreatePack(pack, selectedShares))
            : single ? selectedShares[0].ToFileText() : ToolShare.ToPackText(selectedShares);
        ToolStore.AtomicWrite(picker.FileName, text);
        ActivityRecorder.RecordSystemNotice(single
            ? Loc.Source("Exported saved tool {0}.", selectedShares[0].Label)
            : Loc.SourceN("Exported {0} saved tools.", "Exported {0} saved tools.", selectedShares.Length));
        var fileName = Path.GetFileName(picker.FileName);
        return single
            ? Loc.F("Exported 1 tool to {0}.", fileName)
            : Loc.N("Exported {0} tools to {1}.", "Exported {0} tools to {1}.", selectedShares.Length, fileName);
    }

    internal static string ExportInstalledPack(UIApplication application, Window owner, string packId)
    {
        if (ConsentSession.Refusal("get-tool", true) is string refusal) throw new InvalidOperationException(refusal);
        var store = new PackStore(MyTools.Store);
        var exchange = store.Get(packId).Exchange;
        var manifest = exchange.Pack;
        var sources = exchange.Tools.Select(member => ToolShare.FromMember(member)).Append(new ToolShare
        {
            Name = manifest.Id,
            Label = manifest.Name,
            Description = string.Join("\n", manifest.Description, manifest.Publisher, manifest.PublisherUrl, manifest.Homepage, manifest.Support, manifest.AiInstruction)
        }).ToArray();
        var findings = ToolShare.FindPrivateDataBatch(sources, LocalTerms(application));
        if (findings.Any(result => result.Incomplete || result.Data?.TotalCount > 0) && !ConfirmExport(owner, findings)) return Loc.T("Export canceled.");
        var picker = new SaveFileDialog { FileName = packId + ".mcptools.json", Filter = Loc.T("Model MCP pack") + " (*.mcptools.json)|*.mcptools.json", OverwritePrompt = true };
        if (picker.ShowDialog(owner) != true) return Loc.T("Export canceled.");
        if (ConsentSession.Refusal("get-tool", true) is string writeRefusal) throw new InvalidOperationException(writeRefusal);
        if (store.Get(packId).Exchange.Fingerprint != exchange.Fingerprint)
            throw new InvalidOperationException(Loc.Source("This pack changed during export review. Open the pack again."));
        ToolStore.AtomicWrite(picker.FileName, ToolShare.ToPackText(exchange));
        return Loc.F("Exported {0} {1} to {2}.", manifest.Name, manifest.Version, Path.GetFileName(picker.FileName));
    }

    private static List<(string Kind, string Term)> LocalTerms(UIApplication application)
    {
        var personal = Loc.Source("user or computer name");
        var project = Loc.Source("model or project name");
        var terms = new List<(string Kind, string Term)>
        {
            (personal, Environment.UserName), (personal, Environment.MachineName),
            (personal, application.Application.Username ?? "")
        };
        foreach (Document document in application.Application.Documents)
        {
            terms.Add((project, document.Title ?? ""));
            terms.Add((project, Path.GetFileNameWithoutExtension(document.PathName) ?? ""));
            if (!document.IsFamilyDocument && document.ProjectInformation is ProjectInfo information)
            {
                terms.Add((project, information.Name ?? ""));
                terms.Add((project, information.Number ?? ""));
            }
        }
        return terms;
    }

    private static bool ConfirmExport(Window owner, IReadOnlyList<ToolShare.BatchPrivateData> results)
    {
        var dialog = Dialog(owner, Loc.T("Check before sharing"), 600, 520);
        var root = new DockPanel { Margin = new Thickness(20) };
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true, IsDefault = true };
        var export = new Button { Content = Loc.T("Export anyway"), Style = (Style)dialog.FindResource("PrimaryButton") };
        Identify(cancel, "Share.Cancel", Loc.T("Cancel")); Identify(export, "Share.ExportAnyway", Loc.T("Export anyway"));
        Footer(dialog, root, cancel, export);
        var content = new StackPanel();
        var found = results.Where(result => result.Data?.TotalCount > 0).ToArray();
        var incomplete = results.Count(result => result.Incomplete);
        var summary = Loc.N("{0} references in {1} tools may contain private data.", "{0} references in {1} tools may contain private data.",
            found.Sum(result => result.Data!.TotalCount), found.Length);
        if (incomplete != 0) summary += " " + Loc.N("{0} tools were not scanned. Read their text yourself.", "{0} tools were not scanned. Read their text yourself.", incomplete);
        content.Children.Add(Warning(dialog, summary));
        foreach (var result in results.Where(result => result.Incomplete || result.Data?.TotalCount > 0))
        {
            content.Children.Add(new TextBlock { Text = result.Share.Label, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 4) });
            if (result.Data is ToolShare.PrivateData data)
            {
                foreach (var finding in data.Findings)
                    content.Children.Add(Text($"{Loc.Message(finding.Kind)} · {FieldName(finding.Field)} · {finding.Excerpt}", true));
                if (data.TotalCount > data.Findings.Count) content.Children.Add(Text(Loc.F("and {0} more", data.TotalCount - data.Findings.Count), true));
            }
            if (result.Incomplete) content.Children.Add(Text(Loc.T("Not scanned completely. Read the tool text yourself."), true));
        }
        var hint = Text(Loc.T("The scan is a heuristic. Read the tool text before sharing."), true); hint.Margin = new Thickness(0, 16, 0, 0); content.Children.Add(hint);
        export.Click += (_, _) => dialog.DialogResult = true;
        root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = root; dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
    }

    private static void ImportGate()
    {
        ActionCommandExecutor.ReadOnlyLock.Refresh();
        if (ActionCommandExecutor.ReadOnlyMode) throw new InvalidOperationException(PolicyProvider.ReadOnlyMessage);
        if (ConsentSession.Refusal("save-tool", true) is string refusal) throw new InvalidOperationException(refusal);
    }

    private static ToolDefinition? Installed(string name)
    {
        try { return MyTools.Store.Get(name); }
        catch (InvalidOperationException) { return null; }
    }

    private sealed class ImportRow(ToolShare? share, string name, string? refusal, string? shownName = null)
    {
        internal ToolShare? Share { get; } = share;
        internal string Name { get; set; } = name;
        internal string Id { get; } = name.Replace("entry ", "entry-");
        internal string ShownName { get; } = share?.Label ?? shownName ?? name;
        internal string? Refusal { get; } = refusal;
        internal string? Error { get; set; }
        internal string State { get; set; } = "";
        internal string? ReviewedRevision { get; set; }
        internal PackIdentity? ReviewedOwner { get; set; }
        internal CheckBox Check { get; } = new();
        internal TextBlock Status { get; } = Text("");
        internal TextBlock DetailError { get; } = Text("");
        internal StackPanel Details { get; } = new() { Margin = new Thickness(28, 4, 0, 12), Visibility = Visibility.Collapsed };
        internal TextBox? NameInput { get; set; }
        internal bool Eligible => Refusal is null && Error is null && State is "New" or "Replaces existing";
    }

    internal static (string? Name, string Status, bool Error) Import(UIApplication application, Window owner)
    {
        ImportGate();
        var picker = new OpenFileDialog { Multiselect = true, Filter = Loc.T("Model MCP tools") + " (*.mcptool.json;*.mcptools.json;*.json)|*.mcptool.json;*.mcptools.json;*.json" };
        if (picker.ShowDialog(owner) != true) return (null, Loc.T("Import canceled."), false);
        var entries = new List<ImportRow>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in picker.FileNames)
        {
            try
            {
                if (new FileInfo(file).Length > ToolShare.MaxPackBytes) throw new ArgumentException(Loc.Source("Tool file exceeds 16 MB."));
                var bytes = File.ReadAllBytes(file);
                var parsed = ToolShare.ParseFile(bytes).ToArray();
                for (var index = 0; index < parsed.Length; index++)
                {
                    var entry = parsed[index];
                    if (entry.Share is ToolShare share && entry.Refusal is null && share.Icon16.Length != 0)
                    {
                        try { ToolIcons.Decode(share.Icon16, 16); ToolIcons.Decode(share.Icon32, 32); }
                        catch (Exception exception) { parsed[index] = entry with { Refusal = exception.Message }; }
                    }
                }
                foreach (var entry in parsed)
                {
                    var reason = entry.Refusal;
                    if (!names.Add(entry.Name)) reason = Loc.Source("Duplicate of another selected tool.");
                    entries.Add(new ImportRow(entry.Share, entry.Name, reason, entry.ShownName));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                entries.Add(new ImportRow(null, Path.GetFileName(file), exception.Message));
            }
            var countRefusal = ToolShare.ImportCountRefusal(entries.Count);
            if (countRefusal is not null) return (null, Loc.Message(countRefusal), true);
        }
        if (entries.All(entry => entry.Share is null))
            return (null, Loc.T("No tools were imported. Check the selected file and try again.") + " " +
                string.Join(" ", entries.Select(entry => $"{entry.ShownName}: {Loc.Message(entry.Refusal)}")), true);
        var dialog = Dialog(owner, Loc.T("Import tools"), 720, 620);
        var root = new DockPanel { Margin = new Thickness(20) };
        var action = new Button { Style = (Style)dialog.FindResource("PrimaryButton"), IsDefault = true };
        var cancel = new Button { Content = Loc.T("Cancel") };
        Identify(action, "Import.Confirm", Loc.T("Import tools")); Identify(cancel, "Import.Cancel", Loc.T("Cancel"));
        var footer = Footer(dialog, root, cancel, action, warning: Loc.T("C# tools can access files, the network and your Revit model. Import only code you have read or that comes from an author you trust."));
        var replacementWarning = Text("");
        replacementWarning.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        replacementWarning.Margin = new Thickness(0, 8, 0, 0);
        replacementWarning.Visibility = Visibility.Collapsed;
        footer.Children.Insert(footer.Children.Count - 1, replacementWarning);
        var title = Text(picker.FileNames.Length == 1
            ? Loc.N("{0} tool from {1}", "{0} tools from {1}", entries.Count, Path.GetFileName(picker.FileName))
            : Loc.N("{0} tool from {1} files", "{0} tools from {1} files", entries.Count, picker.FileNames.Length));
        DockPanel.SetDock(title, Dock.Top); root.Children.Add(title);
        var all = new CheckBox { Content = Loc.T("Select all"), IsThreeState = false };
        Identify(all, "Import.SelectAll", Loc.T("Select all"));
        var count = Text("", true);
        var header = SelectionHeader(all, count); DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var rows = new StackPanel();
        var busy = false;
        var finished = false;
        var stopping = false;
        var updating = false;
        var mixed = false;
        var imported = new List<(ImportRow Row, ToolDefinition Tool)>();
        var overflowCount = 0;
        void UpdateHeader()
        {
            if (updating) return;
            updating = true;
            var eligible = entries.Where(entry => entry.Eligible).ToArray();
            var selected = eligible.Count(entry => entry.Check.IsChecked == true);
            mixed = selected > 0 && selected < eligible.Length;
            all.IsChecked = selected == 0 ? false : selected == eligible.Length ? true : null;
            all.IsEnabled = !busy && !finished && eligible.Length != 0;
            count.Text = Loc.F("{0} selected", selected);
            var replacements = eligible.Count(entry => entry.Check.IsChecked == true && entry.State == "Replaces existing");
            replacementWarning.Text = Loc.N("{0} selected tool replaces an installed tool.", "{0} selected tools replace installed tools.", replacements);
            replacementWarning.Visibility = replacements == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (!busy && !finished) { action.Content = Loc.N("Import tool", "Import {0} tools", selected); action.IsEnabled = selected != 0; }
            AutomationProperties.SetName(action, action.Content?.ToString() ?? Loc.T("Import tools"));
            updating = false;
        }
        void UpdateState(ImportRow entry, bool defaults, HashSet<string> invalidNames)
        {
            var oldState = entry.State;
            entry.Error = entry.Refusal;
            entry.ReviewedRevision = null;
            entry.ReviewedOwner = null;
            if (entry.Refusal is null && entry.Share is ToolShare share)
            {
                try
                {
                    ToolStore.ValidateName(entry.Name);
                    if (entries.Any(other => other != entry && other.Refusal is null && other.Name == entry.Name))
                        throw new ArgumentException(Loc.Source("Duplicate of another selected tool."));
                    var previous = Installed(entry.Name);
                    entry.ReviewedRevision = previous?.Revision;
                    entry.State = (share with { Name = entry.Name }).ImportState(previous,
                        previous is null ? null : MyTools.Presentation.Get(previous.Name, ToolArguments.Title(previous.Parameters)),
                        invalidNames.Contains(entry.Name));
                    if (entry.State == "Replaces existing") entry.ReviewedOwner = new PackStore(MyTools.Store).Owner(entry.Name);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { entry.Error = exception.Message; }
            }
            if (entry.Error is not null) entry.State = Loc.Source("Cannot import");
            var owner = entry.ReviewedOwner?.Id;
            entry.Status.Text = owner is null ? Loc.Message(entry.State) : Loc.F("Replaces a member of {0}", owner);
            entry.Status.SetResourceReference(TextBlock.ForegroundProperty, entry.State == "Cannot import" ? "Error" : entry.State == "Replaces existing" ? "Warning" : "Muted");
            entry.DetailError.Text = Loc.Message(entry.Error ?? "");
            entry.DetailError.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            entry.Check.IsEnabled = entry.Eligible && !busy && !finished;
            if (!entry.Eligible) entry.Check.IsChecked = false;
            else if (defaults || entry.State != oldState) entry.Check.IsChecked = entry.State == "New";
        }
        void UpdateStates(bool defaults = false)
        {
            updating = true;
            try
            {
                MyTools.Store.List(out var invalid);
                var invalidNames = new HashSet<string>(invalid.Select(tool => tool.Name), StringComparer.Ordinal);
                foreach (var entry in entries) UpdateState(entry, defaults, invalidNames);
            }
            finally { updating = false; }
            UpdateHeader();
        }
        foreach (var entry in entries)
        {
            var body = new StackPanel();
            var shownName = entry.ShownName;
            var line = new Grid { MinHeight = 36 };
            foreach (var width in new[] { new GridLength(28), new GridLength(240), new GridLength(1, GridUnitType.Star), new GridLength(130) })
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            entry.Check.VerticalAlignment = VerticalAlignment.Center;
            entry.Check.HorizontalAlignment = HorizontalAlignment.Left;
            Identify(entry.Check, $"Import.Row.{entry.Id}.Check", Loc.F("Import {0}", shownName));
            entry.Check.Checked += (_, _) => UpdateHeader();
            entry.Check.Unchecked += (_, _) => UpdateHeader();
            line.Children.Add(entry.Check);
            var label = Text(shownName);
            label.FontSize = 13; label.FontWeight = FontWeights.SemiBold; label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis;
            var expand = new Button { Content = label, Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0), Style = (Style)dialog.FindResource("QuietButton") };
            Identify(expand, $"Import.Row.{entry.Id}", Loc.F("Review {0}", shownName));
            void ToggleDetails()
            {
                var show = entry.Details.Visibility != Visibility.Visible;
                foreach (var other in entries) other.Details.Visibility = Visibility.Collapsed;
                entry.Details.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
            expand.Click += (_, _) => ToggleDetails();
            line.Background = Brushes.Transparent;
            line.MouseLeftButtonUp += (_, _) => ToggleDetails();
            Grid.SetColumn(expand, 1); line.Children.Add(expand);
            var description = Text(entry.Share?.Description ?? "", true); description.TextWrapping = TextWrapping.NoWrap; description.TextTrimming = TextTrimming.CharacterEllipsis; description.Margin = new Thickness(8, 0, 8, 0);
            Grid.SetColumn(description, 2); line.Children.Add(description);
            entry.Status.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(entry.Status, 3); line.Children.Add(entry.Status);
            body.Children.Add(new Border { Style = (Style)dialog.FindResource("RowHover"), Child = line });
            entry.Details.Children.Add(entry.DetailError);
            if (entry.Refusal is null && entry.Share is ToolShare share)
            {
                entry.Details.Children.Add(Text(Loc.T("Tool name"), true));
                var input = new TextBox { Text = entry.Name, MaxLength = 48 };
                input.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont");
                entry.NameInput = input; Identify(input, $"Import.Row.{entry.Id}.NameBox", Loc.T("Tool name"));
                input.TextChanged += (_, _) => { entry.Name = input.Text; UpdateStates(); };
                entry.Details.Children.Add(input);
                entry.Details.Children.Add(Text(share.Description));
                var meta = (share.Mode == "read" ? Loc.T("Read-only") : Loc.T("Edits model")) + " · " +
                    Loc.F("Tested in Revit {0}", string.Join(", ", share.TestedRevitYears));
                if (share.Transaction == "group") meta += " · " + Loc.T("This tool manages its own model changes");
                entry.Details.Children.Add(Text(meta, true));
                foreach (var field in new ToolParameterForm(share.Parameters).Fields)
                {
                    var parameter = Text("");
                    parameter.Inlines.Add(new Run(field.Label));
                    var descriptionSuffix = string.IsNullOrWhiteSpace(field.Description) ? "" : " · " + field.Description;
                    var requirement = new Run($" {(field.Required ? Loc.T("required") : Loc.T("optional"))}{descriptionSuffix}");
                    requirement.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Muted");
                    parameter.Inlines.Add(requirement);
                    entry.Details.Children.Add(parameter);
                }
                var source = new TextBox { Text = share.Code, IsReadOnly = true, AcceptsReturn = true, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 8) };
                source.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont");
                AutomationProperties.SetName(source, Loc.T("C# source")); entry.Details.Children.Add(source);
                if (share.Tests is not null)
                {
                    entry.Details.Children.Add(Text(Loc.F("Test cases: {0}", ToolTestCases.Count(share.Tests)), true));
                    var tests = new TextBox { Text = share.Tests, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 8) };
                    tests.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont");
                    AutomationProperties.SetName(tests, Loc.T("Test cases")); entry.Details.Children.Add(tests);
                }
                var fingerprint = share.Fingerprint();
                var fingerprintRow = new DockPanel();
                var copy = new Button { Content = Loc.T("Copy"), Style = (Style)dialog.FindResource("QuietButton") };
                AutomationProperties.SetName(copy, Loc.T("Copy fingerprint"));
                copy.Click += (_, _) => { try { Clipboard.SetText(fingerprint); } catch (Exception exception) { entry.DetailError.Text = Loc.Message(exception.Message); } };
                DockPanel.SetDock(copy, Dock.Right); fingerprintRow.Children.Add(copy);
                var hash = Text(string.Join(" ", Enumerable.Range(0, fingerprint.Length / 4).Select(index => fingerprint.Substring(index * 4, 4))), true);
                hash.Style = (Style)dialog.FindResource("MonoText"); fingerprintRow.Children.Add(hash); entry.Details.Children.Add(fingerprintRow);
            }
            body.Children.Add(entry.Details);
            var rowBorder = new Border { Child = body, BorderThickness = new Thickness(0, 0, 0, 1) };
            rowBorder.SetResourceReference(Border.BorderBrushProperty, "Border");
            rows.Children.Add(rowBorder);
        }
        if (entries.Count == 1) entries[0].Details.Visibility = Visibility.Visible;
        void SelectAllChanged(object sender, RoutedEventArgs args)
        {
            if (updating) return;
            var selected = all.IsChecked == true || mixed;
            updating = true;
            try
            {
                foreach (var entry in entries.Where(entry => entry.Eligible)) entry.Check.IsChecked = selected;
            }
            finally { updating = false; }
            UpdateHeader();
        }
        all.Checked += SelectAllChanged;
        all.Unchecked += SelectAllChanged;
        cancel.Click += (_, _) => { if (busy) { stopping = true; cancel.IsEnabled = false; } else dialog.Close(); };
        dialog.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            if (busy) { stopping = true; cancel.IsEnabled = false; } else dialog.Close();
            args.Handled = true;
        };
        dialog.Closing += (_, args) => { if (busy) { stopping = true; args.Cancel = true; } };
        action.Click += async (_, _) =>
        {
            if (finished) { dialog.Close(); return; }
            var selected = entries.Where(entry => entry.Eligible && entry.Check.IsChecked == true).ToArray();
            if (selected.Length == 0 || busy) return;
            busy = true; stopping = false;
            action.IsEnabled = false; cancel.Content = Loc.T("Stop");
            foreach (var entry in entries) { entry.Check.IsEnabled = false; if (entry.NameInput is not null) entry.NameInput.IsEnabled = false; }
            UpdateHeader();
            var failed = false;
            for (var index = 0; index < selected.Length; index++)
            {
                if (stopping) break;
                var entry = selected[index];
                action.Content = Loc.F("Importing {0} of {1}…", index + 1, selected.Length);
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (stopping) break;
                try
                {
                    var definition = ImportOne(application, entry, out var listOnly);
                    if (listOnly) overflowCount++;
                    imported.Add((entry, definition));
                    entry.State = "Imported"; entry.Status.Text = Loc.T("Imported"); entry.Status.SetResourceReference(TextBlock.ForegroundProperty, "Success");
                }
                catch (Exception exception)
                {
                    failed = true; entry.State = "Failed"; entry.Status.Text = Loc.T("Failed"); entry.Status.SetResourceReference(TextBlock.ForegroundProperty, "Error");
                    foreach (var other in entries) other.Details.Visibility = Visibility.Collapsed;
                    entry.DetailError.Text = Loc.Message(exception.Message); entry.Details.Visibility = Visibility.Visible;
                }
                UpdateHeader();
            }
            MyToolsRibbon.Refresh();
            if (imported.Count == 1) ActivityRecorder.RecordSystemNotice(Loc.Source("Imported saved tool {0} ({1}).", imported[0].Row.Share!.Label, imported[0].Tool.Revision[..12]));
            else if (imported.Count > 1) ActivityRecorder.RecordSystemNotice(Loc.SourceN("Imported {0} saved tools.", "Imported {0} saved tools.", imported.Count));
            busy = false; finished = true;
            if (!failed && !stopping) { dialog.DialogResult = true; return; }
            action.Content = Loc.T("Close"); AutomationProperties.SetName(action, Loc.T("Close")); action.IsEnabled = true;
            cancel.Content = Loc.T("Cancel"); cancel.IsEnabled = true;
        };
        root.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = root; UpdateStates(defaults: true);
        dialog.ShowDialog();
        if (imported.Count == 0) return (null, finished ? Loc.T("No tools were imported.") : Loc.T("Import canceled."), finished);
        var overflowNotice = overflowCount > 0 ? " " + Loc.Message(RibbonPlan.ImportOverflowNotice(overflowCount)) : "";
        var outcome = imported.Count == 1
            ? Loc.F("Imported {0} ({1}). The first run asks for review.", imported[0].Row.Share!.Label, imported[0].Tool.Revision[..12])
            : Loc.N("Imported {0} tools. The first run of each tool asks for review.", "Imported {0} tools. The first run of each tool asks for review.", imported.Count);
        return (imported[0].Tool.Name, outcome + overflowNotice, false);
    }

    private static ToolDefinition ImportOne(UIApplication application, ImportRow entry, out bool listOnly)
    {
        listOnly = false;
        ImportGate();
        ToolStore.ValidateName(entry.Name);
        var share = entry.Share ?? throw new InvalidOperationException(Loc.Source("Missing tool content."));
        var previous = Installed(entry.Name);
        if (previous?.Revision != entry.ReviewedRevision) throw new InvalidOperationException(Loc.Source("The installed tool changed during review."));
        if (share.Icon16.Length != 0) { ToolIcons.Decode(share.Icon16, 16); ToolIcons.Decode(share.Icon32, 32); }
        var definition = share.ToDefinition(entry.Name, "import", DateTimeOffset.UtcNow.ToString("O"), previous?.Revision ?? "");
        var job = ActionJobParser.Parse("save-tool", new ControlJobContract { Name = entry.Name, Code = definition.Code, Transaction = share.Transaction });
        var action = job.Action ?? throw new InvalidOperationException(Loc.Source("Missing tool arguments."));
        action.Code = definition.Code; action.ToolRevision = definition.Revision;
        var compilation = CodeExecution.Execute(application, null, null, action, new ActionCommandExecutor.ActionFailures(), "import", job.JobId, compileOnly: true);
        if (compilation.CodeError is not null)
            throw new ArgumentException(compilation.CodeError + "\n" + string.Join("\n", compilation.Diagnostics?.Select(diagnostic => Loc.Source("Line {0}: {1}", diagnostic.Line, diagnostic.Message)) ?? []));
        using var storeLock = MyTools.Store.AcquireStoreLock();
        ImportGate();
        if (Installed(entry.Name)?.Revision != entry.ReviewedRevision || new PackStore(MyTools.Store).Owner(entry.Name) != entry.ReviewedOwner)
            throw new InvalidOperationException(Loc.Source("The installed tool or owning pack changed during review."));
        var presentation = share.ApplyTo(MyTools.Presentation.Get(entry.Name, ToolArguments.Title(share.Parameters)));
        if (previous is null)
        {
            var snapshot = ToolStoreSnapshot.Read(MyTools.Store);
            listOnly = !MyToolsRibbon.Plan(snapshot).HasRoomFor(entry.Name);
            presentation = presentation with
            {
                Hidden = listOnly,
                Order = snapshot.Tools.Select(tool => snapshot[tool.Name].Presentation.Order).DefaultIfEmpty(-1).Max() + 1
            };
        }
        MyTools.Store.Save(definition);
        MyTools.Presentation.Save(entry.Name, presentation);
        return definition;
    }
}
