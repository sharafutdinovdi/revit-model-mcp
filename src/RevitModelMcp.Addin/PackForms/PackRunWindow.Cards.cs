using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Localization;
using Binding = System.Windows.Data.Binding;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;
using TextElement = System.Windows.Documents.TextElement;
using Visibility = System.Windows.Visibility;

namespace RevitModelMcp.PackForms;

internal sealed partial class PackRunWindow
{
    private void Render()
    {
        Body.Children.Clear();
        InputFields.Children.Clear();
        var busy = _phase is not null;
        var finished = _receipt is not null;
        var canInteract = _entryRefusal is null && !_selecting;
        var stopping = _cancellation?.IsCancellationRequested == true;
        // A tool error can name a read-only parameter, so an error counts as the lock only while the lock is on.
        var locked = (_entryRefusal ?? (ActionCommandExecutor.ReadOnlyLock.IsLocked ? _error : null))?.IndexOf("read-only", StringComparison.OrdinalIgnoreCase) >= 0;
        var lockedOnly = locked && !finished;
        var writesFiles = _fields.Any(field => field.Block.Direction == "out");
        var warning = _tool.Mode == "action" && _entryRefusal is null;
        StatusLabel.Text = _entryRefusal is not null ? Loc.T("Refused") : warning ? Loc.T("Edits model") : Loc.T("Read-only");
        FilesLabel.Text = Loc.T("Writes files");
        var showStatus = !finished && !locked;
        StatusBadge.Visibility = showStatus && (_entryRefusal is not null || warning || !writesFiles) ? Visibility.Visible : Visibility.Collapsed;
        FilesBadge.Visibility = showStatus && _entryRefusal is null && writesFiles ? Visibility.Visible : Visibility.Collapsed;
        if (lockedOnly)
        {
            MinWidth = 480;
            MinHeight = 0;
            Width = 560;
            SizeToContent = SizeToContent.Height;
        }
        StatusLabel.SetResourceReference(ForegroundProperty, warning ? "Warning" : _entryRefusal is not null ? "Error" : "Link");
        StatusBadge.SetResourceReference(Border.BackgroundProperty, warning ? "WarningBg" : _entryRefusal is not null ? "ErrorBg" : "SelectedTint");
        InputRail.Visibility = !finished && !locked && _fields.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        var inputOnly = !_needsPreview && !finished && !busy && !_changesMayRemain && _entryRefusal is null && string.IsNullOrEmpty(_error) &&
                        !_fields.Any(field => field.Error is not null);
        Body.Visibility = inputOnly ? Visibility.Collapsed : Visibility.Visible;
        if (!_needsPreview) InputRail.BorderThickness = new Thickness(0, 0, 0, inputOnly ? 0 : 1);
        if (InputRail.Visibility == Visibility.Visible) RenderInputs(canInteract && !busy);
        Announce(StatusLabel);
        Primary.Visibility = busy || lockedOnly ? Visibility.Collapsed : Visibility.Visible;
        Primary.Content = finished ? Loc.T("Close") : _needsPreview && _preview is null ? Loc.T("Preview changes") : _preview?.Action ?? _presentation.Label;
        Primary.IsEnabled = finished || canInteract && !locked && CanRun && (_tool.Mode != "action" || _preview?.Applied != 0);
        Secondary.Content = busy ? stopping ? Loc.T("Stopping…") : Loc.T("Stop") :
            finished ? Loc.T("Run again") : locked ? Loc.T("Close") : Loc.T("Cancel");
        Secondary.IsEnabled = !_selecting && !stopping && (!finished || !locked);
        ActionMessage.Text = finished && _receipt!.CanUndo ? (_receipt.Files.Count == 0 ? Loc.T("Undo in Revit reverts model edits.") :
            Loc.T("Undo in Revit reverts model edits, not written files.")) : busy ? Loc.T("Stop takes effect at the next safe point.") :
            _preview is null || finished || _changesMayRemain ? "" : Loc.T("Preview only. No model changes yet.");
        Announce(ActionMessage);

        var error = _entryRefusal ?? _error;
        if (error is not null)
        {
            var message = Text(locked
                ? Loc.T("Read-only is on, so this tool cannot run or preview. Turn off Read-only on the Model MCP tab and open the tool again. If your company locked it, ask your administrator.")
                : Loc.Message(error));
            message.SetResourceReference(ForegroundProperty, locked ? "Text" : "Error");
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Assertive);
            var card = Alert(message, locked ? "AlertWarning" : "AlertError");
            Add(card);
            Announce(message);
            if (_buildErrors is not null && error == BuildRefusal)
                Add(new System.Windows.Controls.Expander { Header = Loc.T("Details and log"), Content = Text(_buildErrors, "Caption"), Margin = new Thickness(0, 0, 0, 8) });
        }
        if (_changesMayRemain)
        {
            var message = Text(Loc.T("Changes may remain in the model. Check the model before you save it."));
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Assertive);
            Add(Alert(message, "AlertWarning"));
            Announce(message);
        }

        if (busy) RenderProgress(stopping);
        else if (finished) RenderReceipt(_receipt!);
        else if (_needsPreview && _entryRefusal is null && !locked) RenderPreview(canInteract);
    }

    private void RenderInputs(bool enabled)
    {
        foreach (var field in _fields)
        {
            var input = field.Block.Kind switch
            {
                "file" => FileField(field, enabled),
                "elements" => ElementsField(field, enabled),
                _ => OptionField(field, enabled)
            };
            InputFields.Children.Add(Rule(input));
        }
    }

    private void RenderPreview(bool enabled)
    {
        var panel = new StackPanel();
        if (_preview is null)
        {
            if (!_fields.Any(field => field.Error is not null))
                panel.Children.Add(Text(CanRun ? Loc.T("Preview to review changes before running.") : Loc.T("Choose a file on the left to preview the changes.")));
            Add(panel);
            return;
        }

        var preview = _preview;
        var table = RowTable(preview.Rows, preview.Columns);
        var tabs = new WrapPanel();
        var previewButton = MakeButton(Loc.T("Preview again"), "TextLinkButton");
        previewButton.IsEnabled = enabled && CanRun;
        previewButton.Click += async (_, _) => await RunAsync(true);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var highlight = MakeButton(Loc.T("Highlight in Revit"), "TextLinkButton");
        highlight.IsEnabled = enabled && preview.Rows.Any(row => TryElementId(row, out _));
        highlight.Click += async (_, _) => await HighlightAsync((IReadOnlyList<PackRunRow>)table.ItemsSource);
        AddTab(Loc.F("All {0:N0}", preview.Checked), preview.Rows, true);
        if (_tool.Mode == "action")
            AddTab(Loc.F("Ready {0:N0}", preview.Applied), preview.Rows.Where(row => row.Status is "Accepted" or "Ready").ToArray());
        AddTab(Loc.F("Skipped {0:N0}", preview.Skipped), preview.Rows.Where(row => row.Status == "Skipped").ToArray());
        actions.Children.Add(previewButton);
        actions.Children.Add(highlight);
        panel.Children.Add(EndAction(tabs, actions));
        if (preview.Rows.Count != 0) panel.Children.Add(table);
        if (preview.Applied == 0 && _tool.Mode == "action") panel.Children.Add(Text(Loc.T("No changes are ready to apply."), "Caption"));
        if (preview.Detail is not null) panel.Children.Add(Text(preview.Detail, "Caption"));
        Add(panel);

        void AddTab(string label, IReadOnlyList<PackRunRow> rows, bool selected = false)
        {
            var tab = new RadioButton { Content = label, IsChecked = selected, GroupName = "PreviewRows" };
            tab.SetResourceReference(StyleProperty, "KitTab");
            tab.Click += (_, _) =>
            {
                table.ItemsSource = rows;
                highlight.IsEnabled = enabled && rows.Any(row => TryElementId(row, out _));
            };
            tabs.Children.Add(tab);
        }
    }

    private static string DropHint(string[] extensions) => extensions.Length > 1 ? Loc.T("Drop an Excel or CSV file here")
        : extensions.Contains(".csv") ? Loc.T("Drop a CSV file here") : Loc.T("Drop an Excel file here");

    private StackPanel FileField(PackField field, bool enabled)
    {
        var output = field.Block.Direction == "out";
        var panel = NamedField(field);
        var fullPath = output ? _outputRoot ?? PackRunArguments.RunRoot : field.InputPath;
        var empty = fullPath is null && field.RejectedName is null;
        var name = CatalogueChrome.Name(this, output ? _outputRoot is null ? Loc.T("Default folder") : Path.GetFileName(_outputRoot) :
            field.RejectedName ?? (fullPath is null ? DropHint(PackField.ExtensionsFor(field.Block)) : Path.GetFileName(fullPath)), tooltip: fullPath);
        if (empty) (name.TextWrapping, name.TextTrimming) = (TextWrapping.Wrap, TextTrimming.None);
        else name.FontWeight = FontWeights.SemiBold;
        var path = new Border { Focusable = fullPath is not null, ToolTip = fullPath, Padding = new Thickness(6), Margin = new Thickness(0, 4, 0, 0) };
        path.SetResourceReference(Border.BackgroundProperty, "Elevated");
        panel.Children.Add(path);
        AutomationProperties.SetName(path, $"{field.Block.Label}: {name.Text}");
        var button = MakeButton(output ? Loc.T("Folder…") : fullPath is null ? Loc.T("Choose file…") : Loc.T("Change…"), empty ? "SecondaryButton" : "TextLinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(button, output ? Loc.F("Change {0} folder", field.Block.Label) : Loc.F("Choose {0}", field.Block.Label));
        button.IsEnabled = enabled;
        button.Click += async (_, _) =>
        {
            if (output) ChooseOutput(field);
            else await ChooseFileAsync(field);
        };
        if (empty)
        {
            name.Margin = new Thickness(0, 6, 0, 0);
            path.Child = new StackPanel { Children = { button, name } };
        }
        else
        {
            path.Child = name;
            panel.Children.Add(button);
        }
        if (output) return panel;

        path.AllowDrop = enabled;
        path.DragOver += (_, args) =>
        {
            args.Effects = DropFile(args.Data) is null ? DragDropEffects.None : DragDropEffects.Copy;
            if (args.Effects == DragDropEffects.Copy) path.SetResourceReference(Border.BackgroundProperty, "SelectedTint");
            args.Handled = true;
        };
        path.DragLeave += (_, _) => path.SetResourceReference(Border.BackgroundProperty, "Elevated");
        path.Drop += async (_, args) =>
        {
            args.Handled = true;
            path.SetResourceReference(Border.BackgroundProperty, "Elevated");
            if (DropFile(args.Data) is string file) await LoadFileAsync(field, file);
        };
        if (field.Input is null) panel.Children.Add(Text(string.Join(", ", PackField.ExtensionsFor(field.Block)), "Caption"));
        if (field.Error is not null)
        {
            var message = Text(field.RejectedName is null ? field.Error : $"{field.RejectedName}: {field.Error}");
            message.SetResourceReference(ForegroundProperty, "Error");
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Assertive);
            Add(Alert(message, "AlertError"));
            Announce(message);
        }
        if (field.Block.Required == false && (field.Input is not null || field.Error is not null))
        {
            var clear = MakeButton(Loc.T("Continue without this file"));
            clear.IsEnabled = enabled;
            clear.Click += (_, _) => ClearOptionalFile(field);
            panel.Children.Add(clear);
        }
        return panel;

        string? DropFile(System.Windows.IDataObject data) =>
            data.GetData(System.Windows.DataFormats.FileDrop, false) is string[] { Length: 1 } files &&
            PackField.ExtensionsFor(field.Block).Contains(Path.GetExtension(files[0]), StringComparer.OrdinalIgnoreCase) ? files[0] : null;
    }

    private StackPanel ElementsField(PackField field, bool enabled)
    {
        var panel = NamedField(field);
        panel.Children.Add(Text(field.Summary));
        var actions = new WrapPanel();
        var pick = MakeButton(Loc.T("Pick in Revit…"), "TextLinkButton");
        pick.Margin = new Thickness(0, 4, 12, 0);
        pick.IsEnabled = enabled;
        AutomationProperties.SetName(pick, Loc.F("Pick {0}", field.Block.Label));
        pick.Click += async (_, _) => await SelectElementsAsync(field, true);
        actions.Children.Add(pick);
        var current = MakeButton(Loc.T("Use selected elements"), "TextLinkButton");
        current.Margin = new Thickness(0, 4, 12, 0);
        current.IsEnabled = enabled;
        current.Click += async (_, _) => await SelectElementsAsync(field, false);
        actions.Children.Add(current);
        if (field.Elements is not null)
        {
            var clear = MakeButton(Loc.T("Use all"), "TextLinkButton");
            clear.Margin = new Thickness(0, 4, 12, 0);
            clear.IsEnabled = enabled;
            clear.Click += (_, _) =>
            {
                field.Elements = null;
                WorkflowChanged();
                Render();
            };
            actions.Children.Add(clear);
        }
        panel.Children.Add(actions);
        return panel;
    }

    private StackPanel OptionField(PackField field, bool enabled)
    {
        var panel = NamedField(field);
        if (field.Option is bool boolean)
        {
            var toggle = new ToggleButton { IsChecked = boolean, Content = boolean ? Loc.T("On") : Loc.T("Off"), IsEnabled = enabled };
            toggle.SetResourceReference(StyleProperty, "HouseSwitch");
            AutomationProperties.SetName(toggle, field.Block.Label);
            toggle.Click += (_, _) =>
            {
                field.Option = toggle.IsChecked == true;
                WorkflowChanged();
                Render();
            };
            panel.Children.Add(toggle);
        }
        else if (field.Block.Choices is { Length: > 0 } choices)
        {
            var picker = new ComboBox
            {
                ItemsSource = choices,
                SelectedItem = field.Option,
                IsEnabled = enabled,
                ItemTemplate = (DataTemplate)FindResource("HouseStringChoice")
            };
            picker.SetResourceReference(StyleProperty, "HouseSelect");
            AutomationProperties.SetName(picker, field.Block.Label);
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not object value || Equals(value, field.Option)) return;
                field.Option = value;
                WorkflowChanged();
                Dispatcher.BeginInvoke(new Action(Render));
            };
            panel.Children.Add(picker);
        }
        else
        {
            var input = new TextBox { Text = field.Summary, IsEnabled = enabled };
            input.SetResourceReference(StyleProperty, "HouseTextField");
            AutomationProperties.SetName(input, field.Block.Label);
            input.TextChanged += (_, _) =>
            {
                field.Option = input.Text;
                WorkflowChanged();
                Primary.IsEnabled = !_needsPreview && CanRun;
                ActionMessage.Text = _needsPreview ? Loc.T("Inputs changed. Preview again before running.") : "";
            };
            input.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(new Action(Render));
            panel.Children.Add(input);
        }
        return panel;
    }

    private void RenderProgress(bool stopping)
    {
        var panel = new StackPanel();
        var heading = Text(stopping ? Loc.T("Stopping at the next safe point…") : _phase!, "SectionHeading");
        panel.Children.Add(heading);
        var progress = new ProgressBar { IsIndeterminate = true, Height = 6, Margin = new Thickness(0, 12, 0, 12) };
        progress.SetResourceReference(ProgressBar.ForegroundProperty, "ProgressGradientBrush");
        progress.SetResourceReference(ProgressBar.BackgroundProperty, "Border");
        AutomationProperties.SetName(progress, heading.Text);
        panel.Children.Add(progress);
        Add(panel);
    }

    private void RenderReceipt(PackRunReceipt receipt)
    {
        var summary = new StackPanel();
        var heading = Text("", "SectionHeading");
        var dot = new Run("●  ");
        dot.SetResourceReference(TextElement.ForegroundProperty, receipt.Skipped + (long)receipt.Omitted == 0 ? "Success" : "Warning");
        heading.Inlines.Add(dot);
        var outcome = !receipt.CountsAvailable ? receipt.Heading : receipt.Committed
            ? Loc.N("{0:N0} rows updated", "{0:N0} rows updated", receipt.Applied)
            : Loc.N("{0:N0} rows processed", "{0:N0} rows processed", receipt.Applied);
        heading.Inlines.Add(new Run(outcome));
        if (receipt.CountsAvailable)
        {
            var skippedCount = Loc.N("{0:N0} skipped", "{0:N0} skipped", receipt.Skipped);
            var checkedCount = Loc.N("{0:N0} checked", "{0:N0} checked", receipt.Checked);
            var counts = new Run($"  ·  {skippedCount}  ·  {checkedCount}") { FontWeight = FontWeights.Normal };
            counts.SetResourceReference(TextElement.ForegroundProperty, "Muted");
            heading.Inlines.Add(counts);
            heading.ToolTip = receipt.Heading;
        }
        summary.Children.Add(heading);
        if (receipt.Detail is not null) summary.Children.Add(Text(receipt.Detail, "Caption"));
        Add(Rule(summary));

        foreach (var artifact in receipt.Files)
        {
            var path = artifact.Path;
            var name = CatalogueChrome.Name(this, artifact.Name, "SectionHeading", $"{path}{Environment.NewLine}SHA-256: {artifact.Sha256}");
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            var open = MakeButton(Loc.T("Open"), "TextLinkButton");
            open.Click += (_, _) =>
            {
                if (File.Exists(path)) Open(path);
                else { _error = Loc.Source("The output file is no longer available."); Render(); }
            };
            var folder = MakeButton(Loc.T("Folder"), "TextLinkButton");
            folder.Click += (_, _) => Open(Path.GetDirectoryName(path)!);
            actions.Children.Add(open);
            actions.Children.Add(folder);
            Add(Rule(EndAction(name, actions)));
        }
        if (receipt.OutputError is not null)
        {
            var warning = Text(Loc.Message(receipt.OutputError));
            warning.SetResourceReference(ForegroundProperty, "Warning");
            var card = Card(warning);
            card.SetResourceReference(Border.BackgroundProperty, "WarningBg");
            Add(card);
        }
        if (receipt.Skipped != 0)
        {
            var skipped = receipt.Rows.Where(row => row.Status == "Skipped").ToArray();
            var reasons = new StackPanel();
            if (skipped.Length != 0) reasons.Children.Add(RowTable(skipped, receipt.Columns));
            if (skipped.Length != receipt.Skipped)
                reasons.Children.Add(Text(Loc.N("The tool returned {1:N0} of {0:N0} skip reasons.",
                    "The tool returned {1:N0} of {0:N0} skip reasons.", receipt.Skipped, skipped.Length), "Caption"));
            var label = Text(Loc.F("Skipped ({0:N0})", receipt.Skipped), "SectionHeading");
            var ids = RowIds(skipped);
            if (ids.Length == 0) reasons.Children.Insert(0, label);
            else
            {
                var actions = new StackPanel { Orientation = Orientation.Horizontal };
                var select = MakeButton(Loc.T("Select in Revit"), "TextLinkButton");
                select.Click += async (_, _) => await HighlightAsync(skipped);
                var copy = MakeButton(Loc.T("Copy IDs"), "TextLinkButton");
                copy.Click += (_, _) =>
                {
                    try { Clipboard.SetText(string.Join(Environment.NewLine, ids)); }
                    catch (System.Runtime.InteropServices.ExternalException) { _error = Loc.Source("The clipboard is busy. Try again."); Render(); }
                };
                actions.Children.Add(select);
                actions.Children.Add(copy);
                reasons.Children.Insert(0, EndAction(label, actions));
            }
            Add(Rule(reasons));
        }
    }

    private static long[] RowIds(IEnumerable<PackRunRow> rows)
    {
        var ids = new HashSet<long>();
        foreach (var row in rows)
            if (TryElementId(row, out var id))
                ids.Add(id);
        return ids.ToArray();
    }

    private static bool TryElementId(PackRunRow row, out long id) =>
        long.TryParse(row.Element, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    private async Task HighlightAsync(IReadOnlyList<PackRunRow> rows)
    {
        if (_selecting || _cancellation is not null || !CheckRunAccess()) return;
        _selecting = true;
        try { await _host.HighlightAsync(RowIds(rows)); }
        catch (Exception exception) { _error = exception.Message; }
        finally { _selecting = false; }
        if (_error is not null) Render();
    }

    private DataGrid RowTable(IReadOnlyList<PackRunRow> rows, IReadOnlyList<string>? columns = null)
    {
        var table = new DataGrid
        {
            ItemsSource = rows,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            CanUserReorderColumns = false,
            CanUserSortColumns = false,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            RowHeight = 28,
            MaxHeight = 370,
            BorderThickness = new Thickness(0),
            SelectionMode = DataGridSelectionMode.Single,
            EnableRowVirtualization = true,
            EnableColumnVirtualization = true,
            Margin = new Thickness(0, 8, 0, 4),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        table.SetResourceReference(DataGrid.BackgroundProperty, "Raised");
        table.SetResourceReference(DataGrid.ForegroundProperty, "Text");
        table.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "Border");
        table.SetResourceReference(DataGrid.RowBackgroundProperty, "Raised");
        table.ColumnHeaderStyle = (Style)FindResource("KitTableHeading");
        if (columns is null)
        {
            table.Columns.Add(Column(Loc.T("Source row"), nameof(PackRunRow.Row), DataGridLength.SizeToHeader, 96, true));
            table.Columns.Add(Column(Loc.T("Element ID"), nameof(PackRunRow.Element), DataGridLength.SizeToHeader, 102, true));
            table.Columns.Add(Column(Loc.T("Status"), nameof(PackRunRow.StatusText), DataGridLength.SizeToHeader, 104, false));
            table.Columns.Add(Column(Loc.T("Change or reason"), nameof(PackRunRow.Detail), new DataGridLength(1, DataGridLengthUnitType.Star), 96, false));
        }
        else
            for (var index = 0; index < columns.Count; index++)
            {
                var header = columns[index];
                var known = header.Equals("Status", StringComparison.OrdinalIgnoreCase) || header.Equals("Element ID", StringComparison.OrdinalIgnoreCase);
                var last = index == columns.Count - 1;
                table.Columns.Add(Column(known ? Loc.Message(header) : header,
                    $"{nameof(PackRunRow.Cells)}[{index}]",
                    last ? new DataGridLength(1, DataGridLengthUnitType.Star) : known ? DataGridLength.SizeToHeader : 110,
                    known && !last ? 110 : 96, false));
            }
        AutomationProperties.SetName(table, Loc.T("Row details"));
        return table;

        static DataGridTextColumn Column(string header, string property, DataGridLength width, double minWidth, bool number)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(8, 4, 8, 4)));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(TextBlock.ToolTipProperty, new Binding(property)));
            if (number)
            {
                style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
                style.Setters.Add(new Setter(Typography.NumeralAlignmentProperty, FontNumeralAlignment.Tabular));
            }
            return new DataGridTextColumn { Header = header, Binding = new Binding(property), Width = width, MinWidth = minWidth, ElementStyle = style };
        }
    }

    private static Border Alert(UIElement child, string style)
    {
        var border = new Border { Child = child, Margin = new Thickness(0, 0, 0, 8) };
        border.SetResourceReference(StyleProperty, style);
        return border;
    }

    private static Border Rule(UIElement child)
    {
        var line = new Border { Child = child, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 4, 0, 8), Margin = new Thickness(0, 0, 0, 4) };
        line.SetResourceReference(Border.BorderBrushProperty, "Border");
        return line;
    }

    private void Add(FrameworkElement card) => Body.Children.Add(card);

    private static StackPanel NamedField(PackField field)
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(field.Block.Label, "SectionHeading"));
        return panel;
    }

    private static DockPanel EndAction(UIElement content, FrameworkElement action)
    {
        var panel = new DockPanel();
        DockPanel.SetDock(action, Dock.Right);
        panel.Children.Add(action);
        panel.Children.Add(content);
        return panel;
    }

    private static Border Card(UIElement child)
    {
        var border = new Border { Child = child, Margin = new Thickness(0, 0, 0, 12) };
        border.SetResourceReference(StyleProperty, "Card");
        return border;
    }

    private static TextBlock Text(string value, string style = "BodyText")
    {
        var label = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(StyleProperty, style);
        return label;
    }

    private static Button MakeButton(string content, string style = "SecondaryButton")
    {
        var button = new Button
        {
            Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap, TextAlignment = style == "TextLinkButton" ? TextAlignment.Left : TextAlignment.Center },
            VerticalAlignment = VerticalAlignment.Center
        };
        button.SetResourceReference(StyleProperty, style);
        return button;
    }
}
