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
using RevitModelMcp.Core.Diagnostics;
using RevitModelMcp.Core.Localization;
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
                throw new InvalidOperationException(Loc.Source("The saved tool changed. Refresh the ribbon and review the active revision."));
            if (tool.Form is { Length: > 0 })
            {
                refusal ??= document is null ? Loc.Source("Open a model in Revit, then run the tool again.") : null;
                if (refusal is null && !tool.Form.Any(block => block.Kind == "file" && block.Direction == "in") && !Approve())
                    refusal = Loc.Source("Saved tool approval was not granted.");
                var documentTitle = document is null ? Loc.T("No active model") :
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
            if (document is null) throw new InvalidOperationException(Loc.Source("Open a model in Revit, then run the tool again."));
            if (!Approve()) return;

            bool Approve()
            {
                if (application.Application.IsJournalPlaying()) return false;
                return ConsentSession.ApproveRibbon(tool, presentation, document!.Title, null, owner, application.MainWindowHandle);
            }
            var form = new ToolParameterForm(tool.Parameters);
            if (form.Fields.Count != 0)
            {
                var parameters = new ToolParametersWindow(tool, form, (arguments, preview, transaction, formOwner, begin, end) =>
                    Execute(application, tool, arguments, preview, transaction, formOwner, remainsVisibleAndBound, begin, end));
                if (owner is not null) parameters.Owner = owner;
                else new WindowInteropHelper(parameters).Owner = application.MainWindowHandle;
                parameters.ShowDialog();
                return;
            }
            var transactionMode = presentation.TransactionMode;
            if (tool.Mode == "action" && !KitDialog.Show(Loc.F("Run {0}?", presentation.Label),
                    Loc.T("This tool changes the active model."), Loc.T("Run tool"), owner, ownerHandle: application.MainWindowHandle)) return;
            RunStrip? strip = null;
            Execute(application, tool, "{}", false, transactionMode, owner, remainsVisibleAndBound,
                () => { strip = new RunStrip(tool.Name, presentation, application.MainWindowHandle, owner); strip.Begin(); },
                () => strip?.Close())?.Invoke(owner);
        }
        catch (Exception exception)
        {
            KitDialog.Inform(Loc.T("Saved tool refused"), Loc.Message(exception.Message), owner, application.MainWindowHandle);
        }
    }

    /// <summary>Translates a tool error. A failed script puts the exception type before the message; the type stays as it is.</summary>
    internal static string ErrorText(string error)
    {
        if (error.EndsWith("No active Revit document.", StringComparison.Ordinal)) return Loc.T("Open a model in Revit, then run the tool again.");
        var translated = Loc.Message(error);
        var colon = error.IndexOf(": ", StringComparison.Ordinal);
        if (translated != error || colon <= 0 || error.IndexOf(' ') < colon) return translated;
        return error[..(colon + 2)] + Loc.Message(error[(colon + 2)..]);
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

    private static Action<Window?>? Execute(UIApplication application, ToolDefinition tool, string arguments, bool preview, string transaction, Window? owner,
        Func<bool>? remainsVisibleAndBound, Action? begin, Action? end)
    {
        ToolArguments.Validate(tool.Parameters, arguments);
        if (remainsVisibleAndBound?.Invoke() == false) throw new InvalidOperationException(Loc.Source("The saved tool changed. Review it again."));
        var presentation = MyTools.Presentation.Get(tool.Name, ToolArguments.Title(tool.Parameters));
        if (!ConsentSession.ApproveRibbon(tool, presentation with { TransactionMode = transaction },
                application.ActiveUIDocument?.Document.Title ?? Loc.T("No active model"), null, owner, application.MainWindowHandle)) return null;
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
        job.JobId = Guid.NewGuid().ToString("N");
        var modelTitle = application.ActiveUIDocument?.Document.Title;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        CommandResponse<ActionResultData>? response = null;
        var approval = new RibbonToolApproval(tool.Revision, ConsentSession.ExecutionBinding(tool, transaction),
            result => response = result, RemainsVisibleAndBound: remainsVisibleAndBound);
        var delivery = ResponseDelivery.Current;
        var cursor = Mouse.OverrideCursor;
        try
        {
            begin?.Invoke();
            Mouse.OverrideCursor = Cursors.Wait;
            ResponseDelivery.Current = _ => { };
            ActionCommandExecutor.ReadOnlyLock.Refresh();
            ActionCommandExecutor.Execute(application, job, DateTimeOffset.Now, approval);
        }
        finally
        {
            ResponseDelivery.Current = delivery;
            Mouse.OverrideCursor = cursor;
            PluginLog.RequestFinished(new RequestRun(job.JobId, job.Command, job.ClientName, modelTitle, stopwatch.ElapsedMilliseconds, 0),
                (response is null ? new RequestResult(false, false, "The tool did not return a result.") : RequestResult.From(response, containsCode: true))
                with
                { Preview = preview });
            end?.Invoke();
        }
        if (response is null) throw new InvalidOperationException(Loc.Source("The execution pipeline did not return a result."));
        var finished = response;
        var documentTitle = application.ActiveUIDocument?.Document.Title ?? Loc.T("No active model");
        return parent => ShowResult(finished, tool.Name, presentation, documentTitle, preview, parent);
    }

    /// <summary>True when a preview touched documents and Revit did not confirm the rollback of all of them.</summary>
    internal static bool ChangesMayRemain(ActionResultData? data) => data is { DocumentReceipts.Count: > 0, RolledBack: not true };

    /// <summary>The compiler lines of a failed tool that does not build on this Revit version, or null for another failure.</summary>
    internal static string? BuildErrors(ActionResultData? data) => data is { ExceptionType: null, Diagnostics: { Count: > 0 } found }
        ? string.Join(Environment.NewLine, found.Select(line => Loc.F("Line {0}: {1}: {2}", line.Line, line.Id, line.Message)))
        : null;

    private static void Identify(DependencyObject control, string id, string name)
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, name);
    }


    private static void ShowResult(CommandResponse<ActionResultData> response, string name, ToolPresentation presentation, string documentTitle,
        bool preview, Window? owner)
    {
        var label = presentation.Label;
        var statusText = !response.Success ? Loc.T("Failed") : preview ? Loc.T("Preview", "result") : Loc.T("Done");
        var changesMayRemain = response.Success && preview && ChangesMayRemain(response.Data);
        var previewText = changesMayRemain ? Loc.T("Changes may remain in the model. Check the model before you save it.")
            : response.Success && preview && response.Data?.RolledBack == true ? Loc.T("The model was not changed.") : null;
        var buildErrors = response.Success ? null : BuildErrors(response.Data);
        var summary = buildErrors is not null ? Loc.T("Does not work in this Revit version") : response.Data?.Summary ?? response.Error ?? response.Message;
        var prefix = name + ": ";
        var displaySummary = summary is not null && summary.StartsWith(prefix, StringComparison.Ordinal) ? summary[prefix.Length..] : summary;
        var document = ToolResultLayout.Parse(response.Data?.ReturnValue, displaySummary, buildErrors is not null ? [buildErrors] : response.Data?.Log);
        var errorText = !response.Success && buildErrors is null && !string.IsNullOrEmpty(response.Error) && response.Error != summary && response.Error != document.LeadSummary ? ErrorText(response.Error!) : null;
        document = document with
        {
            LeadSummary = document.LeadSummary == displaySummary?.Trim() ? ErrorText(document.LeadSummary) : document.LeadSummary,
            Properties = document.Properties.Select(property => property with { Label = ToolResultLayout.DisplayLabel(property.Label) }).ToArray(),
            Table = document.Table is { } source ? source with { Columns = source.Columns.Select(column => ToolResultLayout.DisplayLabel(column)).ToArray() } : null
        };
        var wide = document.Table is not null;
        var messageOnly = !wide && document.Badges.Count == 0 && document.Properties.Count == 0 && document.Callouts.Count == 0 &&
                          string.IsNullOrWhiteSpace(document.BodyText) && string.IsNullOrEmpty(document.DetailsLog);
        var window = new Window
        {
            Title = label,
            Icon = AppDialog.LoadAppIcon(),
            Width = wide ? 780 : messageOnly ? 520 : 680,
            MinWidth = wide ? 640 : messageOnly ? 400 : 520,
            SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height * 0.95,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        if (owner is not null) window.Owner = owner;
        else new WindowInteropHelper(window).Owner = Autodesk.Windows.ComponentManager.ApplicationWindow;
        KitTheme.Apply(window);
        // A tall window keeps its size when the log opens, so the footer stays on the screen.
        window.ContentRendered += (_, _) =>
        {
            if (window.ActualHeight > SystemParameters.WorkArea.Height / 2) window.SizeToContent = SizeToContent.Manual;
        };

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
        Identify(pillText, "Result.Headline", Loc.T("Result"));
        var pill = new Border { Child = pillText, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        pill.SetResourceReference(FrameworkElement.StyleProperty, !response.Success ? "BadgeError" : changesMayRemain ? "BadgeWarning" : preview ? "BadgeInfo" : "BadgeSuccess");
        var header = new DockPanel { Margin = new Thickness(20, 14, 20, 14), LastChildFill = true };
        DockPanel.SetDock(icon, Dock.Left); DockPanel.SetDock(pill, Dock.Right);
        header.Children.Add(icon); header.Children.Add(pill); header.Children.Add(titles);
        var headerBar = new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) };
        headerBar.SetResourceReference(Border.BackgroundProperty, "Surface");
        headerBar.SetResourceReference(Border.BorderBrushProperty, "Border");

        // Body: lead, status chips, context card, callouts, table, prose and the collapsed log.
        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        if (document.LeadSummary.Length != 0)
        {
            var leadBlock = new TextBlock { Text = document.LeadSummary, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            leadBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
            Identify(leadBlock, "Result.Summary", Loc.T("Summary")); body.Children.Add(leadBlock);
        }
        if (previewText is not null)
        {
            var previewBlock = new TextBlock { Text = previewText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            previewBlock.SetResourceReference(TextBlock.ForegroundProperty, changesMayRemain ? "Warning" : "TextBody");
            body.Children.Add(previewBlock);
        }
        if (errorText is not null)
        {
            var errorBlock = new TextBlock { Text = errorText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            errorBlock.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            body.Children.Add(errorBlock);
        }
        if (document.Badges.Count != 0)
        {
            var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            foreach (var badge in document.Badges)
            {
                var chip = new Border
                {
                    Child = new TextBlock { Text = badge.Text },
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(0, 0, 6, 6)
                };
                chip.SetResourceReference(FrameworkElement.StyleProperty, badge.Tone switch
                {
                    "success" => "BadgeSuccess",
                    "warning" => "BadgeWarning",
                    "error" => "BadgeError",
                    "info" => "BadgeInfo",
                    _ => "BadgeNeutral"
                });
                chips.Children.Add(chip);
            }
            body.Children.Add(chips);
        }
        if (document.Properties.Count != 0) body.Children.Add(PropertyCard(document.Properties));
        foreach (var callout in document.Callouts) body.Children.Add(CalloutCard(callout));
        if (document.Table is not null) body.Children.Add(TableCard(document.Table));
        if (!string.IsNullOrWhiteSpace(document.BodyText)) AddCard(body, document.BodyText!);
        if (document.DetailsLog is { Length: > 0 } details)
        {
            var logBox = SelectableText(details);
            logBox.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont"); logBox.FontSize = 11.5;
            logBox.MaxHeight = 180; logBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; logBox.Margin = new Thickness(0, 6, 0, 0);
            Identify(logBox, "Result.Log", Loc.T("Log"));
            var expander = new Expander { Header = Loc.T("Details and log"), IsExpanded = false, Content = logBox, Margin = new Thickness(0, 12, 0, 0) };
            expander.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Muted");
            body.Children.Add(expander);
        }

        // Footer.
        var copy = new Button { Content = Loc.T("Copy summary") }; Identify(copy, "Result.Copy", Loc.T("Copy summary"));
        var notice = new TextBlock { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var close = new Button { Content = Loc.T("Close"), IsCancel = true, IsDefault = true }; Identify(close, "Result.Close", Loc.T("Close"));
        close.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        var footer = new DockPanel { Margin = new Thickness(20, 12, 20, 12), LastChildFill = false };
        DockPanel.SetDock(close, Dock.Right); DockPanel.SetDock(copy, Dock.Left); DockPanel.SetDock(notice, Dock.Left);
        footer.Children.Add(close); footer.Children.Add(copy); footer.Children.Add(notice);
        var footerBar = new Border { Child = footer, BorderThickness = new Thickness(0, 1, 0, 0) };
        footerBar.SetResourceReference(Border.BackgroundProperty, "Surface");
        footerBar.SetResourceReference(Border.BorderBrushProperty, "Border");
        var plain = PlainSummary(label, documentTitle, statusText, previewText ?? errorText, document);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(plain); notice.Text = Loc.T("Copied."); }
            catch (System.Runtime.InteropServices.COMException) { notice.Text = Loc.T("The clipboard is busy. Try again."); }
            notice.Visibility = Visibility.Visible;
        };
        close.Click += (_, _) => window.Close();
        var root = new DockPanel();
        DockPanel.SetDock(headerBar, Dock.Top); DockPanel.SetDock(footerBar, Dock.Bottom);
        root.Children.Add(headerBar); root.Children.Add(footerBar);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        window.Content = root; window.ShowDialog();
    }

    private static string PlainSummary(string label, string documentTitle, string statusText, string? note, ToolResultDocument document)
    {
        var plain = new System.Text.StringBuilder().Append(label).Append(" (").Append(documentTitle).Append("): ").Append(statusText);
        if (document.LeadSummary.Length != 0) plain.AppendLine().AppendLine().Append(document.LeadSummary);
        if (note is not null) plain.AppendLine().Append(note);
        if (document.Badges.Count != 0) plain.AppendLine().AppendLine().Append(string.Join(", ", document.Badges.Select(badge => badge.Text)));
        if (document.Properties.Count != 0)
        {
            plain.AppendLine();
            foreach (var property in document.Properties) plain.AppendLine().Append(property.Label).Append(": ").Append(property.Value);
        }
        foreach (var callout in document.Callouts)
        {
            plain.AppendLine().AppendLine().Append(callout.Heading).Append(':');
            foreach (var item in callout.Items) plain.AppendLine().Append("- ").Append(item);
        }
        if (document.Table is { } table)
        {
            plain.AppendLine().AppendLine();
            if (!string.IsNullOrEmpty(table.Caption)) plain.AppendLine(table.Caption);
            var tableLines = table.Rows.Select(row => string.Join("\t", row));
            if (table.HasExplicitHeaders) tableLines = tableLines.Prepend(string.Join("\t", table.Columns));
            plain.Append(string.Join(Environment.NewLine, tableLines));
        }
        if (!string.IsNullOrWhiteSpace(document.BodyText)) plain.AppendLine().AppendLine().Append(document.BodyText);
        if (document.DetailsLog is { Length: > 0 } details) plain.AppendLine().AppendLine().AppendLine(Loc.T("Details:")).Append(details);
        return plain.ToString();
    }

    private static Border PropertyCard(IReadOnlyList<ToolResultProperty> properties)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var property in properties)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var caption = new TextBlock { Text = property.Label, Margin = new Thickness(0, 3, 8, 3), TextWrapping = TextWrapping.Wrap };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var value = SelectableText(property.Value);
            value.FontWeight = FontWeights.SemiBold; value.Margin = new Thickness(0, 3, 0, 3);
            Grid.SetRow(caption, grid.RowDefinitions.Count - 1); Grid.SetRow(value, grid.RowDefinitions.Count - 1); Grid.SetColumn(value, 1);
            grid.Children.Add(caption); grid.Children.Add(value);
        }
        var card = new Border { Child = grid, Padding = new Thickness(14, 10, 14, 10), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 12) };
        card.SetResourceReference(Border.BackgroundProperty, "Raised");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        return card;
    }

    private static Border CalloutCard(ToolResultCallout callout)
    {
        const int limit = 200;
        var neutral = callout.Tone is not ("error" or "warning" or "info");
        var (background, accent) = callout.Tone switch
        {
            "error" => ("AlertErrorBg", "Error"),
            "warning" => ("AlertWarningBg", "Warning"),
            "info" => ("AlertInfoBg", "Accent"),
            _ => ("Raised", "Border")
        };
        var stack = new StackPanel();
        var heading = new TextBlock { Text = callout.Heading, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
        stack.Children.Add(heading);
        foreach (var item in callout.Items.Take(limit))
        {
            var bullet = SelectableText("•  " + item);
            bullet.Margin = new Thickness(8, 2, 0, 2);
            stack.Children.Add(bullet);
        }
        if (callout.Items.Count > limit)
        {
            var more = SelectableText(Loc.F("…and {0} more. Copy summary includes every item.", callout.Items.Count - limit));
            more.Margin = new Thickness(8, 4, 0, 0);
            stack.Children.Add(more);
        }
        var card = new Border { Child = stack, Padding = new Thickness(12, 10, 12, 10), BorderThickness = neutral ? new Thickness(1) : new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 0, 10) };
        card.SetResourceReference(Border.BackgroundProperty, background);
        card.SetResourceReference(Border.BorderBrushProperty, accent);
        return card;
    }

    private static Border TableCard(ToolResultTable table)
    {
        var grid = new DataGrid
        {
            ItemsSource = table.Rows,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            CanUserReorderColumns = false,
            CanUserSortColumns = false,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            HeadersVisibility = table.HasExplicitHeaders ? DataGridHeadersVisibility.Column : DataGridHeadersVisibility.None,
            RowHeight = 28,
            MaxHeight = 360,
            BorderThickness = new Thickness(0),
            SelectionMode = DataGridSelectionMode.Extended,
            SelectionUnit = DataGridSelectionUnit.FullRow,
            AlternationCount = 2,
            EnableRowVirtualization = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        grid.SetResourceReference(DataGrid.BackgroundProperty, "Raised");
        grid.SetResourceReference(DataGrid.ForegroundProperty, "TextBody");
        grid.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "Border");
        grid.SetResourceReference(DataGrid.RowBackgroundProperty, "Raised");
        grid.SetResourceReference(DataGrid.AlternatingRowBackgroundProperty, "Surface");
        grid.SetResourceReference(DataGrid.ColumnHeaderStyleProperty, "KitTableHeading");
        var cell = new Style(typeof(TextBlock));
        cell.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(8, 4, 8, 4)));
        cell.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        for (var index = 0; index < table.Columns.Length; index++)
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = table.Columns[index],
                Binding = new System.Windows.Data.Binding($"[{index}]"),
                Width = index == table.Columns.Length - 1 ? new DataGridLength(1, DataGridLengthUnitType.Star) : DataGridLength.Auto,
                MinWidth = 80,
                ElementStyle = cell
            });
        AutomationProperties.SetName(grid, Loc.T("Result table"));
        var frame = new Border { Child = grid, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), ClipToBounds = true, Margin = new Thickness(0, 4, 0, 12) };
        frame.SetResourceReference(Border.BorderBrushProperty, "Border");
        if (string.IsNullOrEmpty(table.Caption)) return frame;
        var caption = new TextBlock { Text = table.Caption, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
        return new Border { Child = new StackPanel { Children = { caption, frame } } };
    }

    private static void AddCard(StackPanel body, string text)
    {
        var box = SelectableText(text.Length > 16000 ? text[..16000] + "\n" + Loc.T("[Display truncated.]") : text);
        box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; box.MaxHeight = 320;
        Identify(box, "Result.Value", Loc.T("Result"));
        var card = new Border { Child = box, Padding = new Thickness(14), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
        card.SetResourceReference(Border.BackgroundProperty, "Raised");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        body.Children.Add(card);
    }

    private static TextBox SelectableText(string text)
    {
        var host = new FrameworkElementFactory(typeof(ScrollViewer)) { Name = "PART_ContentHost" };
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            MinHeight = 0,
            Template = new ControlTemplate(typeof(TextBox)) { VisualTree = host }
        };
        box.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "TextBody");
        return box;
    }

    internal static Border EditsModelBadge()
    {
        var badge = new Border
        {
            Child = new TextBlock { Text = Loc.T("Edits model") },
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 6)
        };
        badge.SetResourceReference(FrameworkElement.StyleProperty, "BadgeWarning");
        return badge;
    }
}

internal sealed class ToolParametersWindow : Window
{
    private const string OptionalBoolean = "OptionalBoolean";

    internal ToolParametersWindow(ToolDefinition tool, ToolParameterForm model,
        Func<string, bool, string, Window, Action, Action, Action<Window?>?> execute)
    {
        var presentation = MyTools.Presentation.Get(tool.Name, ToolArguments.Title(tool.Parameters));
        Title = presentation.Label;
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
            var optionalBoolean = field.Type == "boolean" && field.Choices.Count == 0 && !field.Required;
            var booleanField = field.Type == "boolean" && field.Choices.Count == 0 && field.Required;
            var caption = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = booleanField ? FontWeights.Normal : FontWeights.SemiBold,
                Margin = booleanField ? new Thickness(0) : new Thickness(0, controls.Count == 0 ? 0 : 12, 0, 4),
                TextWrapping = TextWrapping.Wrap
            };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            caption.Inlines.Add(new Run(field.Caption));
            if (!field.Required)
            {
                var optional = new Run(" " + Loc.T("(optional)"))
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
            else if (optionalBoolean) input = new ComboBox
            {
                ItemsSource = OptionalAnswer.Labels,
                SelectedIndex = OptionalAnswer.IndexOf(saved),
                Tag = OptionalBoolean,
                MinHeight = 28
            };
            else if (booleanField) input = new CheckBox
            {
                Content = caption,
                FontSize = 12.5,
                Margin = new Thickness(0, controls.Count == 0 ? 0 : 12, 0, 0),
                IsChecked = saved is true
            };
            else input = new TextBox
            {
                Text = Convert.ToString(saved, CultureInfo.InvariantCulture) ?? "",
                MinHeight = 28,
                MaxLength = field.MaxLength ?? 0
            };
            input.ToolTip = field.Description;
            System.Windows.Automation.AutomationProperties.SetName(input, field.Caption);
            AutomationProperties.SetAutomationId(input, "Run.Field." + field.Name);
            controls.Add(field.Name, input);
            content.Children.Add(input);
            var hintParts = new[]
            {
                field.Description,
                field.Minimum is null ? "" : Loc.F("Minimum: {0}", field.Minimum),
                field.Maximum is null ? "" : Loc.F("Maximum: {0}", field.Maximum)
            }.Where(part => !string.IsNullOrWhiteSpace(part)).ToArray();
            if (hintParts.Length > 1) hintParts[0] = hintParts[0].Trim().TrimEnd('.');
            var hintText = string.Join(" · ", hintParts);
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
            var warning = new TextBlock { Text = Loc.T("Preview runs the tool and undoes model edits. It cannot undo changes to files or data sent over the network."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
            warning.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); content.Children.Add(warning);
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(error, "Run.Error"); AutomationProperties.SetName(error, Loc.T("Error"));
        error.SetResourceReference(TextBlock.ForegroundProperty, "Error"); content.Children.Add(error);
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 12, 0, 0) };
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
                    break;
            }
        }
        Button? previewButton = null;
        if (tool.Mode == "action")
        {
            previewButton = new Button { Content = Loc.T("Preview") };
            AutomationProperties.SetAutomationId(previewButton, "Run.Preview"); AutomationProperties.SetName(previewButton, Loc.T("Preview"));
            DockPanel.SetDock(previewButton, Dock.Left); footer.Children.Add(previewButton);
        }
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true };
        AutomationProperties.SetAutomationId(cancel, "Run.Cancel"); AutomationProperties.SetName(cancel, Loc.T("Cancel"));
        buttons.Children.Add(cancel);
        var run = new Button { Content = Loc.T("Run"), IsDefault = tool.Mode == "read", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetAutomationId(run, "Run.Run"); AutomationProperties.SetName(run, Loc.T("Run"));
        buttons.Children.Add(run);
        DockPanel.SetDock(buttons, Dock.Right); footer.Children.Add(buttons);
        var progress = new ProgressBar { Height = 4, MinHeight = 4, IsIndeterminate = true, Visibility = Visibility.Collapsed, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Margin = new Thickness(0, 12, 0, 8) };
        progress.SetResourceReference(System.Windows.Controls.Primitives.RangeBase.ForegroundProperty, "Accent");
        AutomationProperties.SetAutomationId(progress, "Run.Progress"); AutomationProperties.SetName(progress, Loc.T("Running"));
        var started = DateTime.UtcNow;
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) => run.Content = Loc.F("Running… {0}s", (int)(DateTime.UtcNow - started).TotalSeconds);
        Closed += (_, _) => clock.Stop();
        void Begin()
        {
            started = DateTime.UtcNow;
            content.IsEnabled = false;
            if (previewButton is not null) previewButton.IsEnabled = false;
            cancel.IsEnabled = false;
            run.IsEnabled = false;
            run.Content = Loc.F("Running… {0}s", 0);
            progress.Visibility = Visibility.Visible;
            clock.Start();
            Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
        }
        void End()
        {
            clock.Stop();
            progress.Visibility = Visibility.Collapsed;
            content.IsEnabled = true;
            if (previewButton is not null) previewButton.IsEnabled = true;
            cancel.IsEnabled = true;
            run.IsEnabled = true;
            run.Content = Loc.T("Run");
        }
        void Run(bool preview)
        {
            ClearError();
            try
            {
                var values = controls.ToDictionary(pair => pair.Key, pair => pair.Value switch
                {
                    ComboBox { Tag: OptionalBoolean } answer => OptionalAnswer.Value(answer.SelectedIndex),
                    ComboBox combo => combo.SelectedItem is null ? null : Convert.ToString(combo.SelectedItem, CultureInfo.InvariantCulture),
                    CheckBox check => check.IsChecked?.ToString(),
                    TextBox text => text.Text,
                    _ => null
                });
                var arguments = model.Validate(values);
                var show = execute(arguments, preview, presentation.TransactionMode, this, Begin, End);
                var parent = Owner;
                if (!preview) Close();
                show?.Invoke(preview ? this : parent);
            }
            catch (Exception exception)
            {
                error.Text = Loc.Message(model.DisplayError(exception.Message));
                error.Visibility = Visibility.Visible;
            }
        }
        if (previewButton is not null) previewButton.Click += (_, _) => Run(true);
        cancel.Click += (_, _) => Close();
        run.Click += (_, _) => Run(false);
        var footerHost = new StackPanel { Children = { progress, footer } };
        DockPanel.SetDock(footerHost, Dock.Bottom); root.Children.Add(footerHost);
        root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }
}

/// <summary>Minimal Design-Kit progress strip for saved tools that run without a parameter form.</summary>
internal sealed class RunStrip : Window
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DateTime _started = DateTime.UtcNow;

    internal RunStrip(string toolName, ToolPresentation presentation, IntPtr mainWindow, Window? owner)
    {
        Icon = AppDialog.LoadAppIcon();
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Width = 340;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (owner is not null) Owner = owner;
        else new WindowInteropHelper(this).Owner = mainWindow;
        KitTheme.Apply(this);
        var icon = new System.Windows.Controls.Image { Width = 22, Height = 22, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        try { icon.Source = ToolIcons.Load(presentation, 32, toolName: toolName); }
        catch (Exception) { /* A damaged icon must not block the run. */ }
        var title = new TextBlock { Text = presentation.Label, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBody");
        var elapsed = new TextBlock { Text = Loc.F("Running… {0}s", 0), FontSize = 11.5 };
        elapsed.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var progress = new ProgressBar { Height = 4, MinHeight = 4, IsIndeterminate = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Margin = new Thickness(0, 12, 0, 0) };
        progress.SetResourceReference(System.Windows.Controls.Primitives.RangeBase.ForegroundProperty, "Accent");
        AutomationProperties.SetName(progress, Loc.T("Running"));
        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, elapsed } });
        var frame = new Border { Child = new StackPanel { Children = { row, progress } }, Padding = new Thickness(18, 14, 18, 14), BorderThickness = new Thickness(1) };
        frame.SetResourceReference(Border.BackgroundProperty, "Surface");
        frame.SetResourceReference(Border.BorderBrushProperty, "Border");
        Content = frame;
        _clock.Tick += (_, _) => elapsed.Text = Loc.F("Running… {0}s", (int)(DateTime.UtcNow - _started).TotalSeconds);
        Closed += (_, _) => _clock.Stop();
    }

    internal void Begin()
    {
        Show();
        _clock.Start();
        Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
    }
}
