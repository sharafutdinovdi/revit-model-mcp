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
                    new TextBlock { Text = "Revit works on this until it finishes.", Margin = new Thickness(0, 8, 0, 0) }
                }
            }
        };
        if (owner is not null) status.Owner = owner;
        else new WindowInteropHelper(status).Owner = application.MainWindowHandle;
        RevitModelMcp.Ui.Kit.KitTheme.Apply(status);
        ((TextBlock)((StackPanel)status.Content).Children[1]).SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        try
        {
            status.Show();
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
        ShowResult(response, tool.Name, presentation.Label, preview, owner);
    }

    private static void Identify(DependencyObject control, string id, string name)
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, name);
    }


    private static void ShowResult(CommandResponse<ActionResultData> response, string name, string label, bool preview, Window? owner)
    {
        var value = CodeResultLimiter.ToDisplayText(response.Data?.ReturnValue);
        var full = $"{(response.Success ? "Success" : "Failure")}\n{response.Data?.Summary ?? response.Error ?? response.Message}\n{response.Error}\n\nReturned value:\n{value}";
        if (response.Data?.Log is not null) full += "\n\nLog:\n" + string.Join("\n", response.Data.Log);
        var window = new Window
        {
            Title = label,
            Icon = AppDialog.LoadAppIcon(),
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height * 0.8,
            MinHeight = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        if (owner is not null) window.Owner = owner;
        else new WindowInteropHelper(window).Owner = Autodesk.Windows.ComponentManager.ApplicationWindow;
        KitTheme.Apply(window);
        var root = new DockPanel { Margin = new Thickness(20) };
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 16, 0, 0) };
        var copy = new Button { Content = "Copy result" }; Identify(copy, "Result.Copy", "Copy result");
        var close = new Button { Content = "Close", IsCancel = true, IsDefault = true }; Identify(close, "Result.Close", "Close");
        DockPanel.SetDock(copy, Dock.Left); DockPanel.SetDock(close, Dock.Right); footer.Children.Add(copy); footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var content = new StackPanel();
        var headline = new TextBlock
        {
            Text = !response.Success ? "Failed" : preview ? "Preview finished. Nothing was changed." : "Done",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        headline.SetResourceReference(TextBlock.ForegroundProperty, response.Success ? "TextHeading" : "Error");
        Identify(headline, "Result.Headline", "Result");
        var statusDot = new Ellipse { Width = 10, Height = 10, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        statusDot.SetResourceReference(Shape.FillProperty, response.Success ? "Success" : "Error");
        var statusLine = new StackPanel { Orientation = Orientation.Horizontal, Children = { statusDot, headline } };
        var statusHeader = new Border { Child = statusLine, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 10) };
        statusHeader.SetResourceReference(Border.BorderBrushProperty, "Border");
        content.Children.Add(statusHeader);
        var summary = response.Data?.Summary ?? response.Error ?? response.Message;
        var prefix = name + ": ";
        var displaySummary = summary is not null && summary.StartsWith(prefix, StringComparison.Ordinal) ? summary[prefix.Length..] : summary;
        var summaryBlock = new TextBlock
        {
            Text = displaySummary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0)
        };
        Identify(summaryBlock, "Result.Summary", "Summary"); content.Children.Add(summaryBlock);
        if (!response.Success && !string.IsNullOrEmpty(response.Error) && response.Error != summary)
            content.Children.Add(new TextBlock { Text = response.Error, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        void Value(string caption, string text, string id, double height)
        {
            var heading = new TextBlock { Text = caption, FontSize = 11.5, Margin = new Thickness(0, 12, 0, 4) };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); content.Children.Add(heading);
            var box = new TextBox { Text = text.Length > 16000 ? text[..16000] + "\n[Display truncated. Copy result for the returned text.]" : text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = height, FontSize = 11.5 };
            box.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont"); Identify(box, id, caption); content.Children.Add(box);
        }
        if (response.Data?.ReturnValue is not null) Value("Returned value", value, "Result.Value", 260);
        if (response.Data?.Log is not null && response.Data.Log.Any()) Value("Log", string.Join("\n", response.Data.Log), "Result.Log", 160);
        var notice = new TextBlock { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); content.Children.Add(notice);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(full); notice.Text = "Copied."; }
            catch (System.Runtime.InteropServices.COMException) { notice.Text = "The clipboard is busy. Try again."; }
            notice.Visibility = Visibility.Visible;
        };
        close.Click += (_, _) => window.Close();
        root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        window.Content = root; window.ShowDialog();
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
                combo.SelectedItem = field.Choices.FirstOrDefault(choice => Convert.ToString(choice, CultureInfo.InvariantCulture) == Convert.ToString(saved, CultureInfo.InvariantCulture));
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
