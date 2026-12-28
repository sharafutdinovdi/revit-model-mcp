using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using RevitModelMcp.Core.Localization;
using Binding = System.Windows.Data.Binding;
using Grid = System.Windows.Controls.Grid;
using TextElement = System.Windows.Documents.TextElement;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Ui.Kit;

public enum DiffKind { Context, Added, Removed }

public sealed record DiffLine(DiffKind Kind, string Text);

/// <summary>Shows C# source or a comparison. Only the visible lines have controls, so a large file opens fast.</summary>
public sealed class CodeDiffViewer : UserControl
{
    private static readonly Regex Syntax = new(
        """"
        (?<comment>//[^\r\n]*|/\*[\s\S]*?(?:\*/|\z))
        |(?<string>\$*(?<delimiter>"{3,})[\s\S]*?\k<delimiter>|(?:\$?@|@\$)"(?:""|[^"])*"|\$?"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*')
        |(?<number>\b(?:0[xX][0-9a-fA-F_]+|0[bB][01_]+|\d[\d_]*(?:\.[\d_]+)?(?:[eE][+-]?[\d_]+)?)[uUlLfFdDmM]*\b)
        |(?<keyword>(?<!@)\b(?:abstract|as|async|await|base|bool|break|byte|case|catch|char|checked|class|const|continue|decimal|default|delegate|do|double|else|enum|event|explicit|extern|false|finally|fixed|float|for|foreach|get|global|goto|if|implicit|in|init|int|interface|internal|is|lock|long|namespace|new|not|null|object|operator|out|override|params|partial|private|protected|public|readonly|record|ref|required|return|sbyte|sealed|set|short|sizeof|stackalloc|static|string|struct|switch|this|throw|true|try|typeof|uint|ulong|unchecked|unsafe|ushort|using|var|virtual|void|volatile|when|where|while|with|yield)\b)
        |(?<type>(?<!@)\b\p{Lu}[\w]*\b)
        """",
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant);

    private static readonly DependencyProperty WrappingProperty = DependencyProperty.Register(
        nameof(Wrapping), typeof(TextWrapping), typeof(CodeDiffViewer), new PropertyMetadata(TextWrapping.Wrap));

    private readonly ListBox _lines;
    private readonly Button _copy;
    private readonly TextBlock _copyError;
    private readonly StackPanel _copyActions;

    public CodeDiffViewer()
    {
        Focusable = false;
        _lines = new ListBox
        {
            FontSize = 12,
            Padding = new Thickness(4, 8, 4, 8),
            BorderThickness = new Thickness(1),
            SelectionMode = SelectionMode.Extended,
            ItemContainerStyle = LineStyle(),
            ItemTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(CodeRow)) }
        };
        VirtualizingPanel.SetIsVirtualizing(_lines, true);
        VirtualizingPanel.SetVirtualizationMode(_lines, VirtualizationMode.Recycling);
        // Pixel scrolling reaches every part of a line that wraps to more than one screen.
        VirtualizingPanel.SetScrollUnit(_lines, ScrollUnit.Pixel);
        AutomationProperties.SetName(_lines, Loc.T("C# source"));
        _lines.SetResourceReference(FontFamilyProperty, "MonoFont");
        _lines.SetResourceReference(BackgroundProperty, "Elevated");
        _lines.SetResourceReference(ForegroundProperty, "TextBody");
        _lines.SetResourceReference(BorderBrushProperty, "Border");
        _lines.SetResourceReference(FocusVisualStyleProperty, "KitFocus");
        _lines.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) =>
        {
            if (_lines.SelectedItems.Count != 0) Copy(string.Join(Environment.NewLine, _lines.SelectedItems.Cast<CodeLine>().OrderBy(line => line.Index).Select(line => line.CopyText)));
        }));

        // Wrapping is on from the start, so a long line cannot hide code outside the window.
        var wrap = new CheckBox { Content = Loc.T("Word wrap"), IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        wrap.SetResourceReference(StyleProperty, "CompactSwitch");
        wrap.Checked += (_, _) => SetWrap(true);
        wrap.Unchecked += (_, _) => SetWrap(false);
        SetWrap(true);

        _copy = new Button { Margin = new Thickness(6, 0, 0, 0) };
        _copy.SetResourceReference(StyleProperty, "TextLinkButton");
        _copy.Click += (_, _) => Copy(Text);
        _copyError = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        _copyError.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        _copyActions = new StackPanel { Orientation = Orientation.Horizontal, Children = { _copyError, _copy } };
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 0, 6),
            Children = { wrap, _copyActions }
        };
        DockPanel.SetDock(toolbar, Dock.Top);
        Content = new DockPanel { Children = { toolbar, _lines } };
    }

    public bool ShowCopyButton
    {
        get => _copyActions.Visibility == WpfVisibility.Visible;
        set => _copyActions.Visibility = value ? WpfVisibility.Visible : WpfVisibility.Collapsed;
    }

    public string Text { get; private set; } = "";

    private TextWrapping Wrapping
    {
        get => (TextWrapping)GetValue(WrappingProperty);
        set => SetValue(WrappingProperty, value);
    }

    public void SetCSharpSource(string source)
    {
        var normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
        var texts = normalized.Split('\n');
        var lines = new CodeLine[texts.Length];
        var digits = Math.Max(3, texts.Length.ToString(CultureInfo.InvariantCulture).Length);
        var token = Syntax.Match(normalized);
        var lineStart = 0;
        for (var index = 0; index < texts.Length; index++)
        {
            var text = texts[index];
            var lineEnd = lineStart + text.Length;
            var spans = new List<CodeSpan>();
            // A comment or a string can cover several lines, so a token stays current until a line passes its end.
            while (token.Success && token.Index < lineEnd)
            {
                var tokenEnd = token.Index + token.Length;
                var start = Math.Max(lineStart, token.Index);
                if (tokenEnd > start) spans.Add(new CodeSpan(start - lineStart, Math.Min(tokenEnd, lineEnd) - lineStart, SyntaxBrush(token)));
                if (tokenEnd > lineEnd) break;
                token = token.NextMatch();
            }
            var number = (index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(digits) + "  ";
            lines[index] = new CodeLine(index, number, text, text, DiffKind.Context, spans);
            lineStart = lineEnd + 1;
        }
        Show(lines, source, Loc.T("Copy code"));
    }

    internal void ShowChanges(string before, string after)
    {
        var oldLines = Lines(before);
        var newLines = Lines(after);
        var lines = new List<DiffLine>(Math.Max(oldLines.Length, newLines.Length));
        var oldIndex = 0;
        var newIndex = 0;
        var suffix = 0;
        while (suffix < oldLines.Length && suffix < newLines.Length && oldLines[^(suffix + 1)] == newLines[^(suffix + 1)]) suffix++;
        var oldEnd = oldLines.Length - suffix;
        var newEnd = newLines.Length - suffix;
        while (oldIndex < oldEnd && newIndex < newEnd)
        {
            if (oldLines[oldIndex] == newLines[newIndex])
            {
                lines.Add(new DiffLine(DiffKind.Context, oldLines[oldIndex++]));
                newIndex++;
                continue;
            }

            const int Lookahead = 24;
            var oldMatch = oldEnd;
            var newMatch = newEnd;
            var bestDistance = 2 * Lookahead + 1;
            for (var oldOffset = 0; oldOffset <= Lookahead && oldIndex + oldOffset < oldEnd; oldOffset++)
                for (var newOffset = 0; newOffset <= Lookahead && newOffset + oldOffset < bestDistance && newIndex + newOffset < newEnd; newOffset++)
                {
                    if (oldLines[oldIndex + oldOffset] != newLines[newIndex + newOffset]) continue;
                    bestDistance = oldOffset + newOffset;
                    oldMatch = oldIndex + oldOffset;
                    newMatch = newIndex + newOffset;
                }
            while (oldIndex < oldMatch) lines.Add(new DiffLine(DiffKind.Removed, oldLines[oldIndex++]));
            while (newIndex < newMatch) lines.Add(new DiffLine(DiffKind.Added, newLines[newIndex++]));
        }
        while (oldIndex < oldEnd) lines.Add(new DiffLine(DiffKind.Removed, oldLines[oldIndex++]));
        while (newIndex < newEnd) lines.Add(new DiffLine(DiffKind.Added, newLines[newIndex++]));
        while (newIndex < newLines.Length) lines.Add(new DiffLine(DiffKind.Context, newLines[newIndex++]));
        SetUnifiedDiff(lines);

        static string[] Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    public void SetUnifiedDiff(IReadOnlyList<DiffLine> lines)
    {
        var rows = new CodeLine[lines.Count];
        var digits = Math.Max(3, lines.Count.ToString(CultureInfo.InvariantCulture).Length);
        var oldNumber = 0;
        var newNumber = 0;
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var marker = line.Kind switch { DiffKind.Added => '+', DiffKind.Removed => '-', _ => ' ' };
            var oldLabel = line.Kind == DiffKind.Added ? "" : (++oldNumber).ToString(CultureInfo.InvariantCulture);
            var newLabel = line.Kind == DiffKind.Removed ? "" : (++newNumber).ToString(CultureInfo.InvariantCulture);
            var prefix = $"{oldLabel.PadLeft(digits)} {newLabel.PadLeft(digits)} {marker}  ";
            rows[index] = new CodeLine(index, prefix, line.Text, marker + line.Text, line.Kind, null);
        }
        Show(rows, string.Join(Environment.NewLine, rows.Select(row => row.CopyText)), Loc.T("Copy changes"));
    }

    private void Show(CodeLine[] lines, string text, string copyLabel)
    {
        Text = text;
        _copy.Content = copyLabel;
        _copyError.Text = "";
        _lines.ItemsSource = lines;
        if (lines.Length != 0) _lines.ScrollIntoView(lines[0]);
    }

    private void SetWrap(bool wrap)
    {
        Wrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        ScrollViewer.SetHorizontalScrollBarVisibility(_lines, wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
    }

    private void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            _copyError.Text = "";
        }
        catch (ExternalException)
        {
            _copyError.Text = Loc.T("The clipboard is busy. Try again.");
        }
    }

    /// <summary>A line without the usual list padding and hover. A bar on the left marks a selected line.</summary>
    private static Style LineStyle()
    {
        var border = new FrameworkElementFactory(typeof(Border), "Bar");
        border.SetValue(Border.BorderThicknessProperty, new Thickness(2, 0, 0, 0));
        border.SetValue(Border.BorderBrushProperty, System.Windows.Media.Brushes.Transparent);
        border.SetValue(Border.BackgroundProperty, System.Windows.Media.Brushes.Transparent);
        border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("Accent"), "Bar"));
        template.Triggers.Add(selected);
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(TemplateProperty, template));
        style.Setters.Add(new Setter(FocusVisualStyleProperty, null));
        return style;
    }

    private static string SyntaxBrush(Match token)
    {
        if (token.Groups["comment"].Success) return "CodeComment";
        if (token.Groups["string"].Success) return "CodeString";
        if (token.Groups["number"].Success) return "CodeNumber";
        return token.Groups["keyword"].Success ? "CodeKeyword" : "CodeType";
    }

    private readonly record struct CodeSpan(int Start, int End, string Brush);

    /// <summary>A class, not a record: the list tells equal lines apart by reference.</summary>
    private sealed class CodeLine(int index, string prefix, string text, string copyText, DiffKind kind, List<CodeSpan>? spans)
    {
        internal int Index => index;
        internal string Prefix => prefix;
        internal string Text => text;
        internal string CopyText => copyText;
        internal DiffKind Kind => kind;

        /// <summary>A comparison mixes two sources, so each of its lines is colored on its own, when it is first shown.</summary>
        internal List<CodeSpan> Spans => spans ??=
            [.. Syntax.Matches(text).Cast<Match>().Select(token => new CodeSpan(token.Index, token.Index + token.Length, SyntaxBrush(token)))];

        /// <summary>The name of the line for a screen reader.</summary>
        public override string ToString() => copyText;
    }

    private sealed class CodeRow : Grid
    {
        // Thousands of colored parts in one line are slow to lay out, so such a line stays plain.
        private const int MaximumColoredLength = 4000;
        private readonly TextBlock _prefix = Block();
        private readonly TextBlock _text = Block();

        public CodeRow()
        {
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition());
            _prefix.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            _text.SetBinding(TextBlock.TextWrappingProperty, new Binding
            {
                Path = new PropertyPath(WrappingProperty),
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(CodeDiffViewer), 1)
            });
            SetColumn(_text, 1);
            Children.Add(_prefix);
            Children.Add(_text);
            DataContextChanged += (_, _) => Fill();
        }

        private static TextBlock Block() => new() { LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };

        private void Fill()
        {
            // Rows are reused while scrolling, so every value is set again.
            _text.Inlines.Clear();
            if (DataContext is not CodeLine line) return;
            _prefix.Text = line.Prefix;
            if (line.Kind == DiffKind.Context) ClearValue(BackgroundProperty);
            else SetResourceReference(BackgroundProperty, line.Kind == DiffKind.Added ? "DiffAddedBg" : "DiffRemovedBg");
            if (line.Text.Length > MaximumColoredLength)
            {
                _text.Inlines.Add(new Run(line.Text));
                return;
            }
            var position = 0;
            foreach (var span in line.Spans)
            {
                Append(line.Text, position, span.Start, null);
                Append(line.Text, span.Start, span.End, span.Brush);
                position = span.End;
            }
            Append(line.Text, position, line.Text.Length, null);
        }

        private void Append(string text, int start, int end, string? brush)
        {
            if (end <= start) return;
            var run = new Run(text.Substring(start, end - start));
            if (brush is not null) run.SetResourceReference(TextElement.ForegroundProperty, brush);
            _text.Inlines.Add(run);
        }
    }
}
