using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Autodesk.Revit.UI;
using RevitModelMcp.Capture;
using RevitModelMcp.Consent;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Output;
using RevitModelMcp.PackForms;
using RevitModelMcp.Policy;
using RevitModelMcp.Ui.Kit;
using ComboBox = System.Windows.Controls.ComboBox;
using Ellipse = System.Windows.Shapes.Ellipse;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;
using TextElement = System.Windows.Documents.TextElement;
using Visibility = System.Windows.Visibility;

namespace RevitModelMcp.Control;

internal sealed record RibbonToolApproval(string Revision, string Binding, Action<CommandResponse<ActionResultData>> Completed,
    string? InputBinding = null, Func<bool>? RemainsVisibleAndBound = null);

internal static class RibbonToolRunner
{
    internal static void Run(UIApplication application, string name, Window? owner = null, string? expectedBinding = null,
        string? expectedTransaction = null, Func<bool>? remainsVisibleAndBound = null)
    {
        try
        {
            var refusal = FormRefusal();
            var document = application.ActiveUIDocument?.Document;
            var tool = MyTools.Store.Get(name);
            var presentation = MyTools.Presentation.Get(tool.Name, ToolArguments.Title(tool.Parameters));
            if (remainsVisibleAndBound?.Invoke() == false ||
                (expectedBinding is not null && ConsentSession.ExecutionBinding(tool, presentation.TransactionMode) != expectedBinding) ||
                (expectedTransaction is not null && presentation.TransactionMode != expectedTransaction))
                throw new InvalidOperationException("The saved tool changed. Refresh the ribbon and review the active revision.");
            if (tool.Form is { Length: > 0 })
            {
                refusal ??= document is null ? "No active Revit document." : null;
                if (refusal is null && !tool.Form.Any(block => block.Kind == "file" && block.Direction == "in") && !Approve())
                    refusal = "Saved tool approval was not granted.";
                var documentTitle = document is null ? "No active model" :
                    string.IsNullOrEmpty(document.PathName) ? document.Title : System.IO.Path.GetFileName(document.PathName);
                var window = new PackRunWindow(tool, presentation, document is null ? "" : ReadCommandReader.DocumentId(document), documentTitle, refusal,
                    (definition, id, title, hashes, parent) => remainsVisibleAndBound?.Invoke() != false && ApproveManagedInputs(definition, id, title, hashes, parent),
                    (definition, hashes, completed) => new RibbonToolApproval(definition.Revision,
                        ConsentSession.ExecutionBinding(definition, presentation.TransactionMode), completed,
                        hashes.Count == 0 ? null : ConsentSession.InputBinding(hashes), remainsVisibleAndBound));
                if (owner is not null) window.Owner = owner;
                else new WindowInteropHelper(window).Owner = application.MainWindowHandle;
                window.Show();
                return;
            }
            if (refusal is not null) throw new InvalidOperationException(refusal);
            if (document is null) throw new InvalidOperationException("No active Revit document.");
            if (!Approve()) return;

            bool Approve()
            {
                if (application.Application.IsJournalPlaying()) return false;
                return ConsentSession.ApproveRibbon(tool, presentation, document!.Title, null, owner, application.MainWindowHandle);
            }
            var form = new ToolParameterForm(tool.Parameters);
            if (form.Fields.Count != 0)
            {
                var parameters = new ToolParametersWindow(tool, form, (arguments, preview, transaction, formOwner) =>
                    Execute(application, tool, arguments, preview, transaction, formOwner, remainsVisibleAndBound));
                if (owner is not null) parameters.Owner = owner;
                else new WindowInteropHelper(parameters).Owner = application.MainWindowHandle;
                parameters.ShowDialog();
                return;
            }
            var transactionMode = presentation.TransactionMode;
            if (tool.Mode == "action" && !KitDialog.Show($"Run {presentation.Label}?",
                    "This tool changes the active model.", "Run tool", owner, ownerHandle: application.MainWindowHandle)) return;
            Execute(application, tool, "{}", false, transactionMode, owner, remainsVisibleAndBound);
        }
        catch (Exception exception)
        {
            KitDialog.Inform("Saved tool refused", exception.Message, owner, application.MainWindowHandle);
        }
    }

    internal static string? FormRefusal()
    {
        return ConsentSession.ExecutionRefusal("run-tool", JobOrigin.Ribbon);
    }

    internal static bool ApproveManagedInputs(ToolDefinition tool, string documentId, string documentTitle,
        IReadOnlyDictionary<string, string> inputHashes, Window? owner)
    {
        if (FormRefusal() is not null || !documentId.StartsWith("doc:", StringComparison.Ordinal)) return false;
        var current = MyTools.Store.Get(tool.Name);
        if (current.ApprovalBinding() != tool.ApprovalBinding()) return false;
        var presentation = MyTools.Presentation.Get(tool.Name, ToolArguments.Title(tool.Parameters));
        return ConsentSession.ApproveRibbon(tool, presentation, documentTitle, ConsentSession.InputBinding(inputHashes), owner,
            Autodesk.Windows.ComponentManager.ApplicationWindow);
    }

    private static void Execute(UIApplication application, ToolDefinition tool, string arguments, bool preview, string transaction, Window? owner,
        Func<bool>? remainsVisibleAndBound)
    {
        ToolArguments.Validate(tool.Parameters, arguments);
        if (remainsVisibleAndBound?.Invoke() == false) throw new InvalidOperationException("The saved tool changed. Review it again.");
        var presentation = MyTools.Presentation.Get(tool.Name, ToolArguments.Title(tool.Parameters));
        if (!ConsentSession.ApproveRibbon(tool, presentation with { TransactionMode = transaction },
                application.ActiveUIDocument?.Document.Title ?? "No active model", null, owner, application.MainWindowHandle)) return;
        MyTools.Presentation.Save(tool.Name, presentation with
        {
            LastArguments = arguments,
            TransactionMode = transaction
        });
        var job = ActionJobParser.Parse("run-tool", new ControlJobContract
        {
            Name = tool.Name,
            ToolArgs = arguments,
            DryRun = preview,
            Transaction = transaction,
            ClientName = "Ribbon"
        });
        job.ClientName = "Ribbon";
        CommandResponse<ActionResultData>? response = null;
        var approval = new RibbonToolApproval(tool.Revision, ConsentSession.ExecutionBinding(tool, transaction),
            result => response = result, RemainsVisibleAndBound: remainsVisibleAndBound);
        var delivery = ResponseDelivery.Current;
        var cursor = Mouse.OverrideCursor;
        var elapsed = new TextBlock { Text = "Running... 0s", Margin = new Thickness(0, 8, 0, 0) };
        elapsed.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var progress = new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 14, 0, 0), BorderThickness = new Thickness(0) };
        progress.SetResourceReference(System.Windows.Controls.Primitives.RangeBase.ForegroundProperty, "Accent");
        progress.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "Border");
        var status = new Window
        {
            Title = "Running saved tool",
            Icon = AppDialog.LoadAppIcon(),
            Width = 380,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    new TextBlock { Text = $"Running {presentation.Label}…", FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                    elapsed,
                    progress
                }
            }
        };
        if (owner is not null) status.Owner = owner;
        else new WindowInteropHelper(status).Owner = application.MainWindowHandle;
        RevitModelMcp.Ui.Kit.KitTheme.Apply(status);
        var started = DateTime.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        EventHandler tick = (_, _) => elapsed.Text = $"Running... {(int)(DateTime.UtcNow - started).TotalSeconds}s";
        timer.Tick += tick;
        status.Closed += (_, _) => { timer.Stop(); timer.Tick -= tick; };
        try
        {
            status.Show();
            timer.Start();
            Mouse.OverrideCursor = Cursors.Wait;
            status.Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
            ResponseDelivery.Current = _ => { };
            ActionCommandExecutor.ReadOnlyLock.Refresh();
            ActionCommandExecutor.Execute(application, job, DateTimeOffset.Now, approval);
        }
        finally
        {
            ResponseDelivery.Current = delivery;
            Mouse.OverrideCursor = cursor;
            status.Close();
        }
        if (response is null) throw new InvalidOperationException("The execution pipeline did not return a result.");
        ShowResult(response, tool.Name, presentation, application.ActiveUIDocument?.Document.Title ?? "No active model", preview, owner);
    }

    private static void Identify(DependencyObject control, string id, string name)
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, name);
    }


    private static void ShowResult(CommandResponse<ActionResultData> response, string name, ToolPresentation presentation, string documentTitle,
        bool preview, Window? owner)
    {
        var label = presentation.Label;
        var statusText = !response.Success ? "Failed" : preview ? "No changes" : "Done";
        var summary = response.Data?.Summary ?? response.Error ?? response.Message;
        var prefix = name + ": ";
        var displaySummary = summary is not null && summary.StartsWith(prefix, StringComparison.Ordinal) ? summary[prefix.Length..] : summary;
        var window = new Window
        {
            Title = label,
            Icon = AppDialog.LoadAppIcon(),
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height * 0.8,
            MinHeight = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        if (owner is not null) window.Owner = owner;
        else new WindowInteropHelper(window).Owner = Autodesk.Windows.ComponentManager.ApplicationWindow;
        KitTheme.Apply(window);
        var plain = new System.Text.StringBuilder().Append(label).Append(" (").Append(documentTitle).Append("): ").Append(statusText);

        // Header: icon, title, document and status pill.
        var icon = new System.Windows.Controls.Image { Width = 26, Height = 26, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        try { icon.Source = ToolIcons.Load(presentation, 32, toolName: name); }
        catch (Exception) { /* A damaged icon must not block the result. */ }
        var title = new TextBlock { Text = label, FontSize = 15, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
        var subtitle = new TextBlock { Text = documentTitle, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, subtitle } };
        var pillText = new TextBlock { Text = statusText };
        Identify(pillText, "Result.Headline", "Result");
        var pill = new Border { Child = pillText, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        pill.SetResourceReference(FrameworkElement.StyleProperty, !response.Success ? "BadgeError" : preview ? "BadgeWarning" : "BadgeSuccess");
        var header = new DockPanel { Margin = new Thickness(20, 14, 20, 14), LastChildFill = true };
        DockPanel.SetDock(icon, Dock.Left); DockPanel.SetDock(pill, Dock.Right);
        header.Children.Add(icon); header.Children.Add(pill); header.Children.Add(titles);
        var headerBar = new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) };
        headerBar.SetResourceReference(Border.BackgroundProperty, "Surface");
        headerBar.SetResourceReference(Border.BorderBrushProperty, "Border");

        // Body.
        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        var returned = response.Data?.ReturnValue;
        var lead = returned is IDictionary dictionary && dictionary.Contains("summary") && dictionary["summary"] is string own ? own : displaySummary;
        if (!string.IsNullOrWhiteSpace(lead))
        {
            var leadBlock = new TextBlock { Text = lead, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            leadBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
            Identify(leadBlock, "Result.Summary", "Summary"); body.Children.Add(leadBlock);
            plain.AppendLine().AppendLine().Append(lead);
        }
        if (!response.Success && !string.IsNullOrEmpty(response.Error) && response.Error != summary && response.Error != lead)
        {
            var errorBlock = new TextBlock { Text = response.Error, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            errorBlock.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            body.Children.Add(errorBlock); plain.AppendLine().Append(response.Error);
        }
        AddReturnValue(body, plain, returned);
        if (response.Data?.Log is { } log && log.Any())
        {
            var logText = string.Join("\n", log);
            var logBox = SelectableText(logText.Length > 16000 ? logText[..16000] + "\n[Display truncated.]" : logText);
            logBox.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont"); logBox.FontSize = 11.5;
            logBox.MaxHeight = 180; logBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; logBox.Margin = new Thickness(0, 6, 0, 0);
            Identify(logBox, "Result.Log", "Log");
            var expander = new Expander { Header = "Details & log", IsExpanded = false, Content = logBox, Margin = new Thickness(0, 12, 0, 0) };
            expander.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Muted");
            body.Children.Add(expander);
            plain.AppendLine().AppendLine().AppendLine("Log:").Append(logText);
        }

        // Footer.
        var copy = new Button { Content = "Copy summary" }; Identify(copy, "Result.Copy", "Copy summary");
        var notice = new TextBlock { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var done = new Button { Content = "Done", IsCancel = true, IsDefault = true }; Identify(done, "Result.Close", "Done");
        done.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        var footer = new DockPanel { Margin = new Thickness(20, 12, 20, 12), LastChildFill = false };
        DockPanel.SetDock(done, Dock.Right); DockPanel.SetDock(copy, Dock.Left); DockPanel.SetDock(notice, Dock.Left);
        footer.Children.Add(done); footer.Children.Add(copy); footer.Children.Add(notice);
        var footerBar = new Border { Child = footer, BorderThickness = new Thickness(0, 1, 0, 0) };
        footerBar.SetResourceReference(Border.BackgroundProperty, "Surface");
        footerBar.SetResourceReference(Border.BorderBrushProperty, "Border");
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(plain.ToString()); notice.Text = "Copied."; }
            catch (System.Runtime.InteropServices.COMException) { notice.Text = "The clipboard is busy. Try again."; }
            notice.Visibility = Visibility.Visible;
        };
        done.Click += (_, _) => window.Close();
        var root = new DockPanel();
        DockPanel.SetDock(headerBar, Dock.Top); DockPanel.SetDock(footerBar, Dock.Bottom);
        root.Children.Add(headerBar); root.Children.Add(footerBar);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        window.Content = root; window.ShowDialog();
    }

    private static void AddReturnValue(StackPanel body, System.Text.StringBuilder plain, object? value)
    {
        switch (value)
        {
            case null: return;
            case string text:
                if (text.Length == 0) return;
                AddCard(body, text);
                plain.AppendLine().AppendLine().Append(text);
                return;
            case IDictionary dictionary:
                var rows = new List<(string Label, string Text)>();
                var lists = new List<(string Label, IEnumerable Items)>();
                foreach (DictionaryEntry entry in dictionary)
                {
                    var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "";
                    if (key == "summary" || entry.Value is null) continue;
                    if (entry.Value is IEnumerable items && entry.Value is not string && entry.Value is not IDictionary) lists.Add((Humanize(key), items));
                    else rows.Add((Humanize(key), Flatten(entry.Value)));
                }
                if (rows.Count != 0)
                {
                    var grid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    plain.AppendLine();
                    foreach (var (rowLabel, rowText) in rows)
                    {
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        var caption = new TextBlock { Text = rowLabel, Margin = new Thickness(0, 3, 8, 3), TextWrapping = TextWrapping.Wrap };
                        caption.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                        var cell = SelectableText(rowText); cell.Margin = new Thickness(0, 3, 0, 3);
                        Grid.SetRow(caption, grid.RowDefinitions.Count - 1); Grid.SetRow(cell, grid.RowDefinitions.Count - 1); Grid.SetColumn(cell, 1);
                        grid.Children.Add(caption); grid.Children.Add(cell);
                        plain.AppendLine().Append(rowLabel).Append(": ").Append(rowText);
                    }
                    body.Children.Add(grid);
                }
                foreach (var (listLabel, items) in lists)
                {
                    var heading = new TextBlock { Text = listLabel, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4) };
                    heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
                    body.Children.Add(heading);
                    plain.AppendLine().AppendLine().Append(listLabel).Append(':');
                    AddBullets(body, plain, items);
                }
                return;
            case IEnumerable sequence:
                AddBullets(body, plain, sequence);
                return;
            default:
                var scalar = Scalar(value);
                AddCard(body, scalar);
                plain.AppendLine().AppendLine().Append(scalar);
                return;
        }
    }

    private static void AddBullets(StackPanel body, System.Text.StringBuilder plain, IEnumerable items)
    {
        const int limit = 500;
        var count = 0;
        foreach (var item in items)
        {
            if (count++ == limit)
            {
                var more = SelectableText("…and more. Copy the result from Details for the full list.");
                body.Children.Add(more);
                break;
            }
            var line = Flatten(item);
            var bullet = SelectableText("•  " + line); bullet.Margin = new Thickness(8, 2, 0, 2);
            body.Children.Add(bullet);
            plain.AppendLine().Append("- ").Append(line);
        }
    }

    private static void AddCard(StackPanel body, string text)
    {
        var box = SelectableText(text.Length > 16000 ? text[..16000] + "\n[Display truncated.]" : text);
        box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; box.MaxHeight = 320;
        Identify(box, "Result.Value", "Result");
        var card = new Border { Child = box, Padding = new Thickness(14), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
        card.SetResourceReference(Border.BackgroundProperty, "Raised");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        body.Children.Add(card);
    }

    private static TextBox SelectableText(string text)
    {
        var box = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0) };
        box.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "TextBody");
        return box;
    }

    private static string Scalar(object? value) => value switch
    {
        null => "",
        bool flag => flag ? "Yes" : "No",
        string text => text,
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };

    private static string Flatten(object? value) => value switch
    {
        IDictionary dictionary => string.Join("; ", dictionary.Cast<DictionaryEntry>().Where(entry => entry.Value is not null)
            .Select(entry => Humanize(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "") + ": " + Flatten(entry.Value))),
        IEnumerable items when value is not string => string.Join(", ", items.Cast<object?>().Select(Flatten)),
        _ => Scalar(value)
    };

    private static string Humanize(string key)
    {
        var builder = new System.Text.StringBuilder(key.Length + 4);
        for (var index = 0; index < key.Length; index++)
        {
            var character = key[index];
            if (character is '_' or '-') builder.Append(' ');
            else if (index == 0) builder.Append(char.ToUpperInvariant(character));
            else if (char.IsUpper(character) && char.IsLower(key[index - 1])) builder.Append(' ').Append(char.ToLowerInvariant(character));
            else builder.Append(character);
        }
        return builder.ToString();
    }

    internal static Border EditsModelBadge()
    {
        var badge = new Border
        {
            Child = new TextBlock { Text = "Edits model" },
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 6)
        };
        badge.SetResourceReference(FrameworkElement.StyleProperty, "BadgeWarning");
        return badge;
    }
}

internal sealed class ToolParametersWindow : Window
{
    internal ToolParametersWindow(ToolDefinition tool, ToolParameterForm model, Action<string, bool, string, Window> execute)
    {
        var presentation = MyTools.Presentation.Get(tool.Name, ToolArguments.Title(tool.Parameters));
        Title = "Run " + presentation.Label;
        Icon = AppDialog.LoadAppIcon();
        Width = 520;
        MaxHeight = SystemParameters.WorkArea.Height * 0.85;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        KitTheme.Apply(this);
        var root = new DockPanel { Margin = new Thickness(20) };
        var content = new StackPanel();
        var heading = KitTheme.Heading(presentation.Label);
        heading.Margin = new Thickness(0, 0, 0, 8);
        content.Children.Add(heading);
        if (tool.Mode == "action") content.Children.Add(RibbonToolRunner.EditsModelBadge());
        if (!string.IsNullOrEmpty(tool.Description))
        {
            var description = new TextBlock { Text = tool.Description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            description.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); content.Children.Add(description);
        }
        var controls = new Dictionary<string, FrameworkElement>();
        IReadOnlyDictionary<string, object> previous;
        try { previous = ToolArguments.Validate(tool.Parameters, presentation.LastArguments); }
        catch (Exception exception) when (exception is ArgumentException or System.Xml.XmlException) { previous = new Dictionary<string, object>(); }
        foreach (var field in model.Fields)
        {
            var booleanField = field.Type == "boolean" && field.Choices.Count == 0;
            var caption = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = booleanField ? FontWeights.Normal : FontWeights.SemiBold,
                Margin = booleanField ? new Thickness(0) : new Thickness(0, controls.Count == 0 ? 0 : 12, 0, 4),
                TextWrapping = TextWrapping.Wrap
            };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            caption.Inlines.Add(new Run(field.Label));
            if (!field.Required)
            {
                var optional = new Run(" (optional)")
                {
                    FontWeight = FontWeights.Normal
                };
                optional.SetResourceReference(TextElement.ForegroundProperty, "Muted");
                caption.Inlines.Add(optional);
            }
            if (!booleanField) content.Children.Add(caption);
            previous.TryGetValue(field.Name, out var saved);
            FrameworkElement input;
            if (field.Choices.Count != 0)
            {
                var combo = new ComboBox
                {
                    ItemsSource = field.Choices,
                    MinHeight = 28
                };
                var savedText = Convert.ToString(saved, CultureInfo.InvariantCulture);
                combo.SelectedItem = field.Choices.FirstOrDefault(choice => Convert.ToString(choice, CultureInfo.InvariantCulture) == savedText);
                // A required choice should not open blank: start on the first option.
                if (combo.SelectedItem is null && field.Required) combo.SelectedIndex = 0;
                input = combo;
            }
            else if (booleanField) input = new CheckBox
            {
                Content = caption,
                FontSize = 12.5,
                Margin = new Thickness(0, controls.Count == 0 ? 0 : 12, 0, 0),
                IsThreeState = !field.Required,
                IsChecked = saved is bool boolean ? boolean : field.Required ? false : null
            };
            else input = new TextBox
            {
                Text = Convert.ToString(saved, CultureInfo.InvariantCulture) ?? "",
                MinHeight = 28,
                MaxLength = field.MaxLength ?? 0
            };
            input.ToolTip = field.Description;
            System.Windows.Automation.AutomationProperties.SetName(input, field.Label);
            AutomationProperties.SetAutomationId(input, "Run.Field." + field.Name);
            controls.Add(field.Name, input);
            content.Children.Add(input);
            var hintText = string.Join(" ", new[]
            {
                field.Description,
                field.Minimum is null ? "" : $"Minimum: {field.Minimum}.",
                field.Maximum is null ? "" : $"Maximum: {field.Maximum}."
            }.Where(part => !string.IsNullOrWhiteSpace(part)));
            if (hintText.Length != 0)
            {
                var hint = new TextBlock
                {
                    Text = hintText,
                    FontSize = 11.5,
                    Margin = new Thickness(0, 4, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                content.Children.Add(hint);
            }
        }
        if (tool.Mode == "action")
        {
            var warning = new TextBlock { Text = "This tool changes the model. Preview runs it and rolls the changes back.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
            warning.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); content.Children.Add(warning);
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(error, "Run.Error"); AutomationProperties.SetName(error, "Error");
        error.SetResourceReference(TextBlock.ForegroundProperty, "Error"); content.Children.Add(error);
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 16, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        void ClearError()
        {
            error.Text = "";
            error.Visibility = Visibility.Collapsed;
        }
        foreach (var input in controls.Values)
        {
            switch (input)
            {
                case TextBox text:
                    text.TextChanged += (_, _) => ClearError();
                    break;
                case ComboBox combo:
                    combo.SelectionChanged += (_, _) => ClearError();
                    break;
                case CheckBox check:
                    check.Checked += (_, _) => ClearError();
                    check.Unchecked += (_, _) => ClearError();
                    check.Indeterminate += (_, _) => ClearError();
                    break;
            }
        }
        void Run(bool preview)
        {
            ClearError();
            try
            {
                var values = controls.ToDictionary(pair => pair.Key, pair => pair.Value switch
                {
                    ComboBox combo => combo.SelectedItem is null ? null : Convert.ToString(combo.SelectedItem, CultureInfo.InvariantCulture),
                    CheckBox check => check.IsChecked?.ToString(),
                    TextBox text => text.Text,
                    _ => null
                });
                var arguments = model.Validate(values);
                IsEnabled = false;
                try { execute(arguments, preview, presentation.TransactionMode, this); }
                finally { IsEnabled = true; }
                if (!preview) Close();
            }
            catch (Exception exception)
            {
                error.Text = exception.Message.StartsWith("args.", StringComparison.Ordinal)
                    ? exception.Message[5..]
                    : exception.Message;
                error.Visibility = Visibility.Visible;
            }
        }
        if (tool.Mode == "action")
        {
            var preview = new Button { Content = "Preview" };
            AutomationProperties.SetAutomationId(preview, "Run.Preview"); AutomationProperties.SetName(preview, "Preview");
            preview.Click += (_, _) => Run(true);
            DockPanel.SetDock(preview, Dock.Left); footer.Children.Add(preview);
        }
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        AutomationProperties.SetAutomationId(cancel, "Run.Cancel"); AutomationProperties.SetName(cancel, "Cancel");
        cancel.Click += (_, _) => Close(); buttons.Children.Add(cancel);
        var run = new Button { Content = "Run", IsDefault = tool.Mode == "read", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetAutomationId(run, "Run.Run"); AutomationProperties.SetName(run, "Run");
        run.Click += (_, _) => Run(false); buttons.Children.Add(run);
        DockPanel.SetDock(buttons, Dock.Right); footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }
}
