using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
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
        var status = busy ? stopping ? "Stopping…" : "Running" : finished ? "Finished" : _entryRefusal is not null ? "Refused" :
            _tool.Mode == "action" ? "Changes model" : _fields.Any(field => field.Block.Direction == "out") ? "Writes a file" : "Read only";
        StatusLabel.Text = status;
        StatusLabel.SetResourceReference(ForegroundProperty, finished ? "Success" : _entryRefusal is not null ? "Error" : "Link");
        StatusBadge.SetResourceReference(Border.BackgroundProperty, finished ? "SuccessBg" : _entryRefusal is not null ? "ErrorBg" : "SelectedTint");
        Announce(StatusLabel);
        Primary.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        Primary.Content = finished ? "Done" : _preview?.Action ?? _presentation.Label;
        Primary.IsEnabled = finished || canInteract && CanRun && (!_needsPreview || _preview is not null);
        Secondary.Content = busy ? stopping ? "Stopping…" : "Stop" : "Cancel";
        Secondary.Visibility = finished ? Visibility.Collapsed : Visibility.Visible;
        Secondary.IsEnabled = !_selecting && !stopping;
        ActionMessage.Text = busy ? "Stop takes effect at the next safe point." : finished
            ? _receipt!.Files.Count != 0 ? "Output files are separate from Revit Undo." : "" :
            _preview is not null ? "Preview only. No model changes yet." : "";
        Announce(ActionMessage);

        var error = _entryRefusal ?? _error;
        if (error is not null)
        {
            var message = Text(error);
            message.SetResourceReference(ForegroundProperty, "Error");
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Assertive);
            var card = Card(message);
            card.SetResourceReference(Border.BackgroundProperty, "ErrorBg");
            Add(card);
            Announce(message);
        }

        if (busy) RenderProgress(stopping);
        else if (finished) RenderReceipt(_receipt!);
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
            if (groupDestination && outputs.Length != 0)
            {
                var destinations = new StackPanel();
                foreach (var output in outputs) destinations.Children.Add(FileField(output, enabled));
                var expander = new Expander { Header = "Output destination", Content = destinations, Margin = new Thickness(0, 4, 0, 0) };
                expander.SetResourceReference(ForegroundProperty, "Muted");
                scopePanel.Children.Add(expander);
            }
            Add(Card(scopePanel));
        }

        if (!groupDestination)
            foreach (var output in outputs) Add(Card(FileField(output, enabled)));

        if (!_needsPreview) return;
        var panel = new StackPanel();
        var title = Text("What will change", "SectionHeading");
        var previewButton = MakeButton(_preview is null ? "Preview changes" : "Preview again");
        previewButton.IsEnabled = enabled && CanRun;
        previewButton.Click += async (_, _) => await RunAsync(true);
        panel.Children.Add(EndAction(title, previewButton));
        if (_preview is null)
        {
            panel.Children.Add(Text("No preview yet", "Caption"));
        }
        else
        {
            var counts = new WrapPanel();
            counts.Children.Add(Badge($"{_preview.Checked:N0} rows checked", "Link", "SelectedTint"));
            counts.Children.Add(Badge($"{_preview.Applied:N0} ready", "Success", "SuccessBg"));
            counts.Children.Add(Badge($"{_preview.Skipped:N0} skipped", "Warning", "WarningBg"));
            panel.Children.Add(counts);
            var firstReady = _preview.Rows.FirstOrDefault(row => row.Status != "Skipped");
            var skips = _preview.Rows.Where(row => row.Status == "Skipped").ToArray();
            var sample = firstReady is null ? skips : new[] { firstReady }.Concat(skips).ToArray();
            if (sample.Length != 0) panel.Children.Add(RowTable(sample));
            if (firstReady is not null || _preview.Skipped != 0)
                panel.Children.Add(Text($"Showing {(firstReady is null ? 0 : 1):N0} of {_preview.Applied:N0} ready rows and {skips.Length:N0} of {_preview.Skipped:N0} skipped rows.", "Caption"));
            if (_preview.Detail is not null) panel.Children.Add(Text(_preview.Detail, "Caption"));
        }
        Add(Card(panel));
    }

    private StackPanel FileField(PackField field, bool enabled)
    {
        var output = field.Block.Direction == "out";
        var panel = NamedField(field);
        var fullPath = output ? Path.Combine(field.OutputDirectory, field.OutputName) : field.Input?.Path;
        var path = new TextBox
        {
            Text = output ? field.OutputName : field.Input is null ? "No file selected" : Path.GetFileName(field.Input.Path),
            ToolTip = fullPath,
            IsReadOnly = true,
            MinHeight = 32,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 8, 0)
        };
        path.SetResourceReference(TextBox.BackgroundProperty, "Raised");
        path.SetResourceReference(TextBox.ForegroundProperty, "Text");
        path.SetResourceReference(TextBox.BorderBrushProperty, "ControlBorder");
        AutomationProperties.SetName(path, field.Block.Label);
        AutomationProperties.SetHelpText(path, fullPath ?? "No file selected");
        if (fullPath is not null)
        {
            var name = path.Text;
            path.GotKeyboardFocus += (_, _) => path.Text = fullPath;
            path.LostKeyboardFocus += (_, _) => path.Text = name;
        }
        var button = MakeButton(output ? "Choose folder…" : "Choose file…");
        button.IsEnabled = enabled;
        button.Click += async (_, _) =>
        {
            if (output) ChooseOutput(field);
            else await ChooseFileAsync(field);
        };
        panel.Children.Add(EndAction(path, button));
        var description = _parameters.TryGetValue(field.Block.Name, out var parameter) ? parameter.Description : "";
        var summary = output ? field.OutputFolder is null ? "A new file in the default run folder." : field.OutputFolder :
            field.Input is null ? string.Join(", ", PackField.ExtensionsFor(field.Block)) :
            $"{field.Input.Bytes / 1024d:0.0} KiB · {field.Input.Table.Rows.Count:N0} rows found";
        panel.Children.Add(Text(string.IsNullOrEmpty(description) ? summary : $"{summary} · {description}", "Caption"));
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
            var picker = new ComboBox { ItemsSource = choices, SelectedItem = field.Option, IsEnabled = enabled, MinHeight = 32 };
            picker.SetResourceReference(ComboBox.ForegroundProperty, "Text");
            picker.SetResourceReference(ComboBox.BackgroundProperty, "Raised");
            picker.SetResourceReference(ComboBox.BorderBrushProperty, "ControlBorder");
            picker.ItemContainerStyle = new Style(typeof(ComboBoxItem));
            picker.ItemContainerStyle.Setters.Add(new Setter(ComboBoxItem.BackgroundProperty, ApplicationBrush("Raised")));
            picker.ItemContainerStyle.Setters.Add(new Setter(ComboBoxItem.ForegroundProperty, ApplicationBrush("Text")));
            AutomationProperties.SetName(picker, field.Block.Label);
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not string value || Equals(value, field.Option)) return;
                field.Option = value;
                WorkflowChanged();
                Dispatcher.BeginInvoke(new Action(Render));
            };
            panel.Children.Add(picker);
        }
        else
        {
            var input = new TextBox { Text = field.Summary, IsEnabled = enabled, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4) };
            input.SetResourceReference(TextBox.ForegroundProperty, "Text");
            input.SetResourceReference(TextBox.BackgroundProperty, "Raised");
            input.SetResourceReference(TextBox.BorderBrushProperty, "ControlBorder");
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
            input.Children.Add(Text(field.Summary, "Caption"));
        }
        Add(Card(input));
    }

    private void RenderReceipt(PackRunReceipt receipt)
    {
        var summary = new StackPanel();
        var heading = Text(receipt.Heading, "SectionHeading");
        summary.Children.Add(receipt.Skipped == 0 ? heading : EndAction(heading, Badge("Finished with skips", "Warning", "WarningBg")));
        var counters = new UniformGrid { Columns = 3, Margin = new Thickness(0, 8, 0, 0) };
        counters.Children.Add(Counter(receipt.Checked, "Rows checked"));
        counters.Children.Add(Counter(receipt.Applied, receipt.Committed ? "Rows updated" : "Rows processed"));
        counters.Children.Add(Counter(receipt.Skipped, "Rows skipped"));
        summary.Children.Add(counters);
        if (receipt.Detail is not null) summary.Children.Add(Text(receipt.Detail, "Caption"));
        Add(Card(summary));

        foreach (var path in receipt.Files)
        {
            var name = Text(Path.GetFileName(path));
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
            file.Children.Add(Text("Contains the rows returned by this run.", "Caption"));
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
            ItemsSource = rows, AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserReorderColumns = false, CanUserSortColumns = false, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            HeadersVisibility = DataGridHeadersVisibility.Column, RowHeight = 28, MaxHeight = 172, BorderThickness = new Thickness(0),
            SelectionMode = DataGridSelectionMode.Single, EnableRowVirtualization = true, EnableColumnVirtualization = true,
            Margin = new Thickness(0, 8, 0, 4), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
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

    private static Border Counter(int value, string label)
    {
        var panel = new StackPanel();
        var count = Text(value.ToString("N0"), "SummaryCount");
        count.SetResourceReference(ForegroundProperty, "Text");
        panel.Children.Add(count);
        panel.Children.Add(Text(label, "Caption"));
        var border = new Border { BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(12, 0, 8, 0), Child = panel };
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
