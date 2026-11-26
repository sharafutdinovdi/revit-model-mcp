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
using Visibility = System.Windows.Visibility;

namespace RevitModelMcp.PackForms;

internal sealed partial class PackRunWindow
{
    private void Render()
    {
        Body.Children.Clear();
        var busy = _phase is not null;
        var finished = _receipt is not null;
        var canInteract = _entryRefusal is null && !_selecting;
        var stopping = _cancellation?.IsCancellationRequested == true;
        var locked = (_entryRefusal ?? _error)?.IndexOf("read-only", StringComparison.OrdinalIgnoreCase) >= 0;
        var status = busy ? stopping ? "Stopping…" : "Running" : finished ? _receipt!.Skipped + (long)_receipt.Omitted > 0
            ? "Finished with skips" : "Finished" : locked ? "Read-only lock" : _entryRefusal is not null ? "Refused" :
            _tool.Mode == "action" ? "Changes model" : _fields.Any(field => field.Block.Direction == "out") ? "Writes a file" : "Read only";
        StatusLabel.Text = status;
        var warning = locked || finished && _receipt!.Skipped + (long)_receipt.Omitted > 0;
        StatusLabel.SetResourceReference(ForegroundProperty, warning ? "Warning" : finished ? "Success" : _entryRefusal is not null ? "Error" : "Link");
        StatusBadge.SetResourceReference(Border.BackgroundProperty, warning ? "WarningBg" : finished ? "SuccessBg" : _entryRefusal is not null ? "ErrorBg" : "SelectedTint");
        Announce(StatusLabel);
        Primary.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        Primary.Content = finished ? "Close" : _needsPreview && _preview is null ? "Preview changes" : _preview?.Action ?? _presentation.Label;
        Primary.IsEnabled = finished || canInteract && !locked && CanRun && (_tool.Mode != "action" || _preview?.Applied != 0);
        Secondary.Content = busy ? stopping ? "Stopping…" : "Stop" : locked ? "Close" : "Cancel";
        Secondary.Visibility = finished ? Visibility.Collapsed : Visibility.Visible;
        Secondary.IsEnabled = !_selecting && !stopping;
        ActionMessage.Text = busy ? "Stop takes effect at the next safe point." :
            locked ? "The read-only lock applies to Model MCP tools on this workstation." :
            _preview is not null && !finished ? "Preview only. No model changes yet." :
            _fields.Any(field => field.Error is not null) ? "The file was checked when selected. No model changes." : "";
        Announce(ActionMessage);

        var error = _entryRefusal ?? _error;
        if (error is not null)
        {
            var message = Text(locked ? "Read-only is on. Saved tools cannot run, even for preview. No model changes were made." : error);
            message.SetResourceReference(ForegroundProperty, "Error");
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Assertive);
            var card = Card(message);
            card.SetResourceReference(Border.BackgroundProperty, "ErrorBg");
            Add(card);
            Announce(message);
        }

        if (busy) RenderProgress(stopping);
        else if (finished) RenderReceipt(_receipt!);
        else if (locked) Add(Card(Text("If permitted, turn off Read-only on the Model MCP ribbon, then reopen this tool.")));
        else RenderInputs(canInteract);
    }

    private void RenderInputs(bool enabled)
    {
        foreach (var field in _fields.Where(field => field.Block.Kind == "file" && field.Block.Direction != "out"))
            Add(Card(FileField(field, enabled)));

        var outputs = _fields.Where(field => field.Block is { Kind: "file", Direction: "out" }).ToArray();
        var groupDestination = _fields.Any(field => field.Block.Kind == "file" && field.Block.Direction != "out");

        var scope = _fields.Where(field => field.Block.Kind is "elements" or "options").ToArray();
        if (scope.Length != 0 || groupDestination && outputs.Length != 0)
        {
            var fields = new WrapPanel();
            foreach (var field in scope)
            {
                var content = field.Block.Kind == "elements" ? ElementsField(field, enabled) : OptionField(field, enabled);
                content.Margin = new Thickness(0, 0, 16, 0);
                content.MinWidth = 200;
                fields.Children.Add(content);
            }
            var scopePanel = new StackPanel();
            scopePanel.Children.Add(fields);
            if (groupDestination)
                foreach (var output in outputs)
                {
                    var destination = FileField(output, enabled);
                    destination.Margin = new Thickness(0, 8, 0, 0);
                    scopePanel.Children.Add(destination);
                }
            Add(Card(scopePanel));
        }

        if (!groupDestination)
            foreach (var output in outputs) Add(Card(FileField(output, enabled)));

        if (!_needsPreview) return;
        var panel = new StackPanel();
        var title = Text("What will change", "SectionHeading");
        if (_preview is not null)
        {
            var previewButton = MakeButton("Preview again");
            previewButton.IsEnabled = enabled && CanRun;
            previewButton.Click += async (_, _) => await RunAsync(true);
            panel.Children.Add(EndAction(title, previewButton));
        }
        else panel.Children.Add(title);
        if (_preview is null)
        {
            panel.Children.Add(Text(CanRun ? "No preview yet" : "No preview yet. Choose a valid file to continue.", "Caption"));
        }
        else
        {
            var counts = new WrapPanel();
            counts.Children.Add(Badge($"{_preview.Checked:N0} rows checked", "Link", "SelectedTint"));
            counts.Children.Add(Badge($"{_preview.Applied:N0} ready", "Success", "SuccessBg"));
            counts.Children.Add(Badge($"{_preview.Skipped:N0} skipped", "Warning", "WarningBg"));
            panel.Children.Add(counts);
            if (_preview.Rows.Count != 0) panel.Children.Add(RowTable(_preview.Rows));
            if (_preview.Applied == 0 && _tool.Mode == "action") panel.Children.Add(Text("No changes are ready to apply.", "Caption"));
            foreach (var input in _previewArguments!.Inputs.Hashes)
                panel.Children.Add(Text($"{input.Key} SHA-256: {input.Value}", "Caption"));
            if (_preview.Detail is not null) panel.Children.Add(Text(_preview.Detail, "Caption"));
        }
        Add(Card(panel));
    }

    private StackPanel FileField(PackField field, bool enabled)
    {
        var output = field.Block.Direction == "out";
        var panel = NamedField(field);
        var fullPath = output ? _outputRoot ?? PackRunArguments.RunRoot : field.InputPath;
        var name = CatalogueChrome.Name(this, output ? "A new folder for each run" :
            field.RejectedName ?? (fullPath is null ? "No file selected" : Path.GetFileName(fullPath)), tooltip: fullPath);
        var path = new Border { Child = name, Focusable = fullPath is not null, ToolTip = fullPath, Margin = new Thickness(0, 0, 8, 0) };
        path.SetResourceReference(StyleProperty, "HousePathField");
        if (field.Error is not null) path.SetResourceReference(Border.BorderBrushProperty, "Error");
        AutomationProperties.SetName(path, $"{field.Block.Label}: {name.Text}");
        AutomationProperties.SetHelpText(path, fullPath ?? "No file selected");
        var button = MakeButton(output ? "Change…" : "Choose file…");
        if (output) AutomationProperties.SetName(button, $"Change {field.Block.Label} folder");
        button.IsEnabled = enabled;
        button.Click += async (_, _) =>
        {
            if (output) ChooseOutput(field);
            else await ChooseFileAsync(field);
        };
        panel.Children.Add(EndAction(path, button));
        if (output)
        {
            panel.Children.Add(CatalogueChrome.Name(this, $"Folder: {fullPath}", "Caption", fullPath));
            return panel;
        }
        var columns = _tool.Form!.Where(block => block.Kind == "table" && block.File == field.Block.Name)
            .SelectMany(block => block.Columns!).Where(column => column.Required).Select(column => column.Name).Distinct().ToArray();
        var summary = field.Input is null ? string.Join(", ", PackField.ExtensionsFor(field.Block)) :
            $"{field.Input.Bytes / 1_000_000d:0.###} MB · File checked";
        if (columns.Length != 0) summary += $" · Requires {string.Join(", ", columns)}";
        panel.Children.Add(Text(summary, "Caption"));
        if (field.Error is not null)
        {
            var message = Text(field.Error);
            message.SetResourceReference(ForegroundProperty, "Error");
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Assertive);
            var error = Card(message);
            error.Margin = new Thickness(0, 8, 0, 0);
            error.SetResourceReference(Border.BackgroundProperty, "ErrorBg");
            panel.Children.Add(error);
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
    }

    private StackPanel ElementsField(PackField field, bool enabled)
    {
        var panel = NamedField(field);
        panel.Children.Add(Text(field.Summary, "Caption"));
        var actions = new WrapPanel();
        var pick = MakeButton("Pick…");
        pick.Margin = new Thickness(0, 0, 8, 0);
        pick.IsEnabled = enabled;
        AutomationProperties.SetName(pick, $"Pick {field.Block.Label}");
        pick.Click += async (_, _) => await SelectElementsAsync(field, true);
        actions.Children.Add(pick);
        var current = MakeButton("Use current selection");
        current.IsEnabled = enabled;
        current.Click += async (_, _) => await SelectElementsAsync(field, false);
        actions.Children.Add(current);
        if (field.Elements is not null)
        {
            var clear = MakeButton("Use all");
            clear.Margin = new Thickness(8, 0, 0, 0);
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
        var heading = Text(stopping ? "Stopping…" : _phase!, "SectionHeading");
        panel.Children.Add(heading);
        var progress = new ProgressBar { IsIndeterminate = true, Height = 8, Margin = new Thickness(0, 12, 0, 12) };
        progress.SetResourceReference(ProgressBar.ForegroundProperty, "Accent");
        progress.SetResourceReference(ProgressBar.BackgroundProperty, "Border");
        AutomationProperties.SetName(progress, heading.Text);
        panel.Children.Add(progress);
        panel.Children.Add(Text("Counts appear after Revit finishes.", "Caption"));
        Add(Card(panel));
        var input = new StackPanel();
        input.Children.Add(Text("Inputs for this run", "SectionHeading"));
        foreach (var field in _fields)
        {
            var label = Text(field.Block.Label);
            label.FontWeight = FontWeights.SemiBold;
            label.Margin = new Thickness(0, 8, 0, 0);
            input.Children.Add(label);
            var path = field.Block.Direction == "out" ? _outputRoot ?? PackRunArguments.RunRoot : field.InputPath;
            input.Children.Add(CatalogueChrome.Name(this, field.Block.Direction == "out" ? "A new folder for this run" : field.Summary, "Caption", path));
        }
        Add(Card(input));
    }

    private void RenderReceipt(PackRunReceipt receipt)
    {
        var summary = new StackPanel();
        var heading = Text(receipt.Heading, "SectionHeading");
        summary.Children.Add(heading);
        if (receipt.CountsAvailable)
        {
            var counters = new UniformGrid { Columns = 4, Margin = new Thickness(0, 8, 0, 0) };
            counters.Children.Add(Counter(receipt.Checked, "Rows checked", first: true));
            counters.Children.Add(Counter(receipt.Applied, receipt.Committed ? "Rows updated" : "Rows processed"));
            counters.Children.Add(Counter(receipt.Skipped, "Rows skipped"));
            counters.Children.Add(Counter(receipt.Omitted, "Omitted details"));
            summary.Children.Add(counters);
        }
        else if (receipt.Omitted > 0) summary.Children.Add(Counter(receipt.Omitted, "Omitted details or files"));
        if (receipt.Detail is not null) summary.Children.Add(Text(receipt.Detail, "Caption"));
        if (receipt.CanUndo)
        {
            var undo = Text(receipt.Files.Count == 0 ? "Undo in Revit reverts the model changes." :
                "Undo in Revit reverts the model changes. It does not delete the written file.", "Caption");
            undo.Margin = new Thickness(0, 8, 0, 0);
            summary.Children.Add(undo);
        }
        Add(Card(summary));

        foreach (var artifact in receipt.Files)
        {
            var path = artifact.Path;
            var name = CatalogueChrome.Name(this, artifact.Name, tooltip: path);
            name.FontWeight = FontWeights.SemiBold;
            var file = new StackPanel();
            file.Children.Add(Text(Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ? "Excel report" : "CSV report", "SectionHeading"));
            var open = MakeButton("Open file");
            open.Click += (_, _) =>
            {
                if (File.Exists(path)) Open(path);
                else { _error = "The output file is no longer available."; Render(); }
            };
            file.Children.Add(EndAction(name, open));
            var folder = Path.GetDirectoryName(path)!;
            file.Children.Add(CatalogueChrome.Name(this, $"Folder: {folder}", "Caption", path));
            file.Children.Add(Text($"{artifact.Bytes:N0} bytes · SHA-256: {artifact.Sha256}", "Caption"));
            Add(Card(file));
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
            if (skipped.Length != 0) reasons.Children.Add(RowTable(skipped));
            if (skipped.Length != receipt.Skipped)
                reasons.Children.Add(Text($"The tool returned {skipped.Length:N0} of {receipt.Skipped:N0} skip reasons.", "Caption"));
            var expander = new Expander { Header = "Skipped rows", Content = reasons, FontWeight = FontWeights.SemiBold };
            expander.SetResourceReference(ForegroundProperty, "Text");
            Add(Card(expander));
        }
    }

    private DataGrid RowTable(IReadOnlyList<PackRunRow> rows)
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
            MaxHeight = 172,
            BorderThickness = new Thickness(0),
            SelectionMode = DataGridSelectionMode.Single,
            EnableRowVirtualization = true,
            EnableColumnVirtualization = true,
            Margin = new Thickness(0, 8, 0, 4),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        table.SetResourceReference(DataGrid.BackgroundProperty, "Raised");
        table.SetResourceReference(DataGrid.ForegroundProperty, "Text");
        table.HorizontalGridLinesBrush = ApplicationBrush("Border");
        table.RowBackground = ApplicationBrush("Raised");
        table.ColumnHeaderStyle = new Style(typeof(DataGridColumnHeader));
        table.ColumnHeaderStyle.Setters.Add(new Setter(DataGridColumnHeader.BackgroundProperty, ApplicationBrush("Surface")));
        table.ColumnHeaderStyle.Setters.Add(new Setter(DataGridColumnHeader.ForegroundProperty, ApplicationBrush("Muted")));
        table.ColumnHeaderStyle.Setters.Add(new Setter(DataGridColumnHeader.FontWeightProperty, FontWeights.SemiBold));
        table.ColumnHeaderStyle.Setters.Add(new Setter(DataGridColumnHeader.PaddingProperty, new Thickness(8, 4, 8, 4)));
        table.Columns.Add(Column("Source row", nameof(PackRunRow.Row), 96, true));
        table.Columns.Add(Column("Element ID", nameof(PackRunRow.Element), 102, true));
        table.Columns.Add(Column("Status", nameof(PackRunRow.Status), 104, false));
        table.Columns.Add(Column("Change or reason", nameof(PackRunRow.Detail), new DataGridLength(1, DataGridLengthUnitType.Star), false));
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

    private static Border Counter(int value, string label, bool first = false)
    {
        var panel = new StackPanel();
        var count = Text(value.ToString("N0"), "SummaryCount");
        count.SetResourceReference(ForegroundProperty, "Text");
        panel.Children.Add(count);
        panel.Children.Add(Text(label, "Caption"));
        var border = new Border { BorderThickness = new Thickness(first ? 0 : 1, 0, 0, 0), Padding = new Thickness(first ? 0 : 12, 0, 8, 0), Child = panel };
        border.SetResourceReference(Border.BorderBrushProperty, "Border");
        return border;
    }

    private Brush ApplicationBrush(string key) => (Brush)FindResource(key);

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

    private static Border Badge(string content, string foreground, string background)
    {
        var text = Text(content, "Caption");
        text.FontWeight = FontWeights.SemiBold;
        text.SetResourceReference(ForegroundProperty, foreground);
        var badge = new Border { Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0), Child = text };
        badge.SetResourceReference(Border.BackgroundProperty, background);
        return badge;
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

    private static Button MakeButton(string content)
    {
        var button = new Button { Content = content, VerticalAlignment = VerticalAlignment.Center };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        return button;
    }
}
