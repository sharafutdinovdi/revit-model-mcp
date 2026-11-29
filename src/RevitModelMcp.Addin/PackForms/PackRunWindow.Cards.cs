using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using RevitModelMcp.Catalogue;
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
        var locked = (_entryRefusal ?? _error)?.IndexOf("read-only", StringComparison.OrdinalIgnoreCase) >= 0;
        var status = locked ? "Read-only lock" : _entryRefusal is not null ? "Refused" :
            _tool.Mode == "action" ? "Edits model" : _fields.Any(field => field.Block.Direction == "out") ? "Writes files" : "Read only";
        StatusLabel.Text = status;
        StatusBadge.Visibility = finished ? Visibility.Collapsed : Visibility.Visible;
        var warning = locked || _tool.Mode == "action";
        StatusLabel.SetResourceReference(ForegroundProperty, warning ? "Warning" : _entryRefusal is not null ? "Error" : "Link");
        StatusBadge.SetResourceReference(Border.BackgroundProperty, warning ? "WarningBg" : _entryRefusal is not null ? "ErrorBg" : "SelectedTint");
        InputRail.Visibility = !finished && !locked && _fields.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        var inputOnly = !_needsPreview && !finished && !busy && string.IsNullOrEmpty(_error);
        Body.Visibility = inputOnly ? Visibility.Collapsed : Visibility.Visible;
        if (!_needsPreview) InputRail.BorderThickness = new Thickness(0, 0, 0, inputOnly ? 0 : 1);
        if (InputRail.Visibility == Visibility.Visible) RenderInputs(canInteract && !busy);
        Announce(StatusLabel);
        Primary.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        Primary.Content = finished ? "Done" : _needsPreview && _preview is null ? "Preview changes" : _preview?.Action ?? _presentation.Label;
        Primary.IsEnabled = finished || canInteract && !locked && CanRun && (_tool.Mode != "action" || _preview?.Applied != 0);
        Secondary.Content = busy ? stopping ? "Stopping…" : "Stop" : finished ? "Run again" : locked ? "Close" : "Cancel";
        Secondary.IsEnabled = !_selecting && !stopping && (!finished || !locked);
        ActionMessage.Text = finished && _receipt!.CanUndo ? (_receipt.Files.Count == 0 ? "Undo in Revit reverts model edits." :
            "Undo in Revit reverts model edits, not written files.") : busy ? "Stop takes effect at the next safe point." :
            _preview is not null && !finished ? "Preview only. No model changes yet." : "";
        Announce(ActionMessage);

        var error = _entryRefusal ?? _error;
        if (error is not null)
        {
            var message = Text(locked ? "Read-only is on. Saved tools cannot run, even for preview. No model changes were made." : error);
            message.SetResourceReference(ForegroundProperty, "Error");
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Assertive);
            var card = Alert(message, "AlertError");
            Add(card);
            Announce(message);
        }

        if (busy) RenderProgress(stopping);
        else if (finished) RenderReceipt(_receipt!);
        else if (locked) Add(Card(Text("If permitted, turn off Read-only on the Model MCP ribbon, then reopen this tool.")));
        else if (_needsPreview) RenderPreview(canInteract);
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
                panel.Children.Add(Text(CanRun ? "Preview to review changes before running." : "Choose a file to preview changes.", "Caption"));
            Add(panel);
            return;
        }

        var preview = _preview;
        var table = RowTable(preview.Rows, preview.Columns);
        var tabs = new WrapPanel();
        var previewButton = MakeButton("Preview again", "TextLinkButton");
        previewButton.IsEnabled = enabled && CanRun;
        previewButton.Click += async (_, _) => await RunAsync(true);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var highlight = MakeButton("Highlight in Revit", "TextLinkButton");
        highlight.IsEnabled = enabled && preview.Rows.Any(row => TryElementId(row, out _));
        highlight.Click += async (_, _) => await HighlightAsync((IReadOnlyList<PackRunRow>)table.ItemsSource);
        AddTab($"All {preview.Checked:N0}", preview.Rows, true);
        if (_tool.Mode == "action")
            AddTab($"Ready {preview.Applied:N0}", preview.Rows.Where(row => row.Status is "Accepted" or "Ready").ToArray());
        AddTab($"Skipped {preview.Skipped:N0}", preview.Rows.Where(row => row.Status == "Skipped").ToArray());
        actions.Children.Add(previewButton);
        actions.Children.Add(highlight);
        panel.Children.Add(EndAction(tabs, actions));
        if (preview.Rows.Count != 0) panel.Children.Add(table);
        if (preview.Applied == 0 && _tool.Mode == "action") panel.Children.Add(Text("No changes are ready to apply.", "Caption"));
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

    private StackPanel FileField(PackField field, bool enabled)
    {
        var output = field.Block.Direction == "out";
        var panel = NamedField(field);
        var fullPath = output ? _outputRoot ?? PackRunArguments.RunRoot : field.InputPath;
        var name = CatalogueChrome.Name(this, output ? _outputRoot is null ? "Default folder" : Path.GetFileName(_outputRoot) :
            field.RejectedName ?? (fullPath is null ? "Drop a spreadsheet here" : Path.GetFileName(fullPath)), tooltip: fullPath);
        name.FontWeight = FontWeights.SemiBold;
        var path = new Border { Child = name, Focusable = fullPath is not null, ToolTip = fullPath, Padding = new Thickness(6), Margin = new Thickness(0, 4, 0, 0) };
        path.SetResourceReference(Border.BackgroundProperty, "Elevated");
        panel.Children.Add(path);
        AutomationProperties.SetName(path, $"{field.Block.Label}: {name.Text}");
        var button = MakeButton(output ? "Folder…" : fullPath is null ? "Choose file…" : "Change…", "TextLinkButton");
        button.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(button, output ? $"Change {field.Block.Label} folder" : $"Choose {field.Block.Label}");
        button.IsEnabled = enabled;
        button.Click += async (_, _) =>
        {
            if (output) ChooseOutput(field);
            else await ChooseFileAsync(field);
        };
        panel.Children.Add(button);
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
            var clear = MakeButton("Continue without this file");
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
        panel.Children.Add(Text(field.Summary, "Caption"));
        var actions = new WrapPanel();
        var pick = MakeButton("Pick…", "TextLinkButton");
        pick.Margin = new Thickness(0, 4, 12, 0);
        pick.IsEnabled = enabled;
        AutomationProperties.SetName(pick, $"Pick {field.Block.Label}");
        pick.Click += async (_, _) => await SelectElementsAsync(field, true);
        actions.Children.Add(pick);
        var current = MakeButton("Use current selection", "TextLinkButton");
        current.Margin = new Thickness(0, 4, 12, 0);
        current.IsEnabled = enabled;
        current.Click += async (_, _) => await SelectElementsAsync(field, false);
        actions.Children.Add(current);
        if (field.Elements is not null)
        {
            var clear = MakeButton("Use all", "TextLinkButton");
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
            var toggle = new ToggleButton { IsChecked = boolean, Content = boolean ? "On" : "Off", IsEnabled = enabled };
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
                ActionMessage.Text = _needsPreview ? "Inputs changed. Preview again before running." : "";
            };
            input.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(new Action(Render));
            panel.Children.Add(input);
        }
        return panel;
    }

    private void RenderProgress(bool stopping)
    {
        var panel = new StackPanel();
        var heading = Text(stopping ? "Stopping at the next safe point…" : _phase!, "SectionHeading");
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
        var outcome = receipt.CountsAvailable
            ? $"{receipt.Applied:N0} {(receipt.Committed ? "rows updated" : "rows processed")}" : receipt.Heading;
        heading.Inlines.Add(new Run(outcome));
        if (receipt.CountsAvailable)
        {
            var counts = new Run($"  ·  {receipt.Skipped:N0} skipped  ·  {receipt.Checked:N0} checked") { FontWeight = FontWeights.Normal };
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
            var open = MakeButton("Open", "TextLinkButton");
            open.Click += (_, _) =>
            {
                if (File.Exists(path)) Open(path);
                else { _error = "The output file is no longer available."; Render(); }
            };
            var folder = MakeButton("Folder", "TextLinkButton");
            folder.Click += (_, _) => Open(Path.GetDirectoryName(path)!);
            actions.Children.Add(open);
            actions.Children.Add(folder);
            Add(Rule(EndAction(name, actions)));
        }
        if (receipt.OutputError is not null)
        {
            var warning = Text(receipt.OutputError);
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
                reasons.Children.Add(Text($"The tool returned {skipped.Length:N0} of {receipt.Skipped:N0} skip reasons.", "Caption"));
            var label = Text($"Skipped ({receipt.Skipped:N0})", "SectionHeading");
            var ids = RowIds(skipped);
            if (ids.Length == 0) reasons.Children.Insert(0, label);
            else
            {
                var actions = new StackPanel { Orientation = Orientation.Horizontal };
                var select = MakeButton("Select in Revit", "TextLinkButton");
                select.Click += async (_, _) => await HighlightAsync(skipped);
                var copy = MakeButton("Copy IDs", "TextLinkButton");
                copy.Click += (_, _) =>
                {
                    try { Clipboard.SetText(string.Join(Environment.NewLine, ids)); }
                    catch (System.Runtime.InteropServices.ExternalException) { _error = "The clipboard is busy. Try again."; Render(); }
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
            table.Columns.Add(Column("Source row", nameof(PackRunRow.Row), 96, true));
            table.Columns.Add(Column("Element ID", nameof(PackRunRow.Element), 102, true));
            table.Columns.Add(Column("Status", nameof(PackRunRow.Status), 104, false));
            table.Columns.Add(Column("Change or reason", nameof(PackRunRow.Detail), new DataGridLength(1, DataGridLengthUnitType.Star), false));
        }
        else
            for (var index = 0; index < columns.Count; index++)
                table.Columns.Add(Column(columns[index], $"{nameof(PackRunRow.Cells)}[{index}]",
                    index == columns.Count - 1 ? new DataGridLength(1, DataGridLengthUnitType.Star) : 110, false));
        AutomationProperties.SetName(table, "Row details");
        return table;

        static DataGridTextColumn Column(string header, string property, DataGridLength width, bool number)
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
            return new DataGridTextColumn { Header = header, Binding = new Binding(property), Width = width, MinWidth = 96, ElementStyle = style };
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
        var button = new Button { Content = content, VerticalAlignment = VerticalAlignment.Center };
        button.SetResourceReference(StyleProperty, style);
        return button;
    }
}
