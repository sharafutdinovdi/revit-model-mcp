using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using RevitModelMcp.Core.Localization;
using FormattedText = System.Windows.Media.FormattedText;
using TextElement = System.Windows.Documents.TextElement;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Ui.Kit;

public enum DiffKind { Context, Added, Removed }

public sealed record DiffLine(DiffKind Kind, string Text);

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

    private readonly RichTextBox _editor;
    private readonly CheckBox _wrap;
    private readonly StackPanel _copyActions;
    private string[] _displayLines = [];
    private double _unwrappedWidth;

    public CodeDiffViewer()
    {
        Focusable = false;
        _editor = new RichTextBox
        {
            IsReadOnly = true,
            IsUndoEnabled = false,
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10, 8, 10, 8),
            BorderThickness = new Thickness(1)
        };
        AutomationProperties.SetName(_editor, Loc.T("C# source"));
        _editor.SetResourceReference(FontFamilyProperty, "MonoFont");
        _editor.SetResourceReference(BackgroundProperty, "Elevated");
        _editor.SetResourceReference(ForegroundProperty, "TextBody");
        _editor.SetResourceReference(BorderBrushProperty, "Border");
        _editor.SetResourceReference(FocusVisualStyleProperty, "KitFocus");
        _editor.SizeChanged += (_, _) => ApplyPageWidth();
        Loaded += (_, _) => MeasurePageWidth();

        // Wrapping is on from the start, so a long line cannot hide code outside the window.
        _wrap = new CheckBox { Content = Loc.T("Word wrap"), IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        _wrap.SetResourceReference(StyleProperty, "CompactSwitch");
        _wrap.Checked += (_, _) => ApplyPageWidth();
        _wrap.Unchecked += (_, _) => ApplyPageWidth();

        var copy = new Button { Content = Loc.T("Copy code"), Margin = new Thickness(6, 0, 0, 0) };
        copy.SetResourceReference(StyleProperty, "TextLinkButton");
        var copyError = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        copyError.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(Text);
                copyError.Text = "";
            }
            catch (ExternalException)
            {
                copyError.Text = Loc.T("The clipboard is busy. Try again.");
            }
        };
        _copyActions = new StackPanel { Orientation = Orientation.Horizontal, Children = { copyError, copy } };
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 0, 6),
            Children = { _wrap, _copyActions }
        };
        DockPanel.SetDock(toolbar, Dock.Top);
        Content = new DockPanel { Children = { toolbar, _editor } };
    }

    public bool ShowCopyButton
    {
        get => _copyActions.Visibility == WpfVisibility.Visible;
        set => _copyActions.Visibility = value ? WpfVisibility.Visible : WpfVisibility.Collapsed;
    }

    public string Text { get; private set; } = "";

    public void SetCSharpSource(string source)
    {
        Text = source;
        var normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
        _displayLines = normalized.Split('\n');
        var document = CreateDocument();
        var matches = Syntax.Matches(normalized);
        var matchIndex = 0;
        var lineStart = 0;
        var digits = Math.Max(3, _displayLines.Length.ToString(CultureInfo.InvariantCulture).Length);
        for (var index = 0; index < _displayLines.Length; index++)
        {
            var line = _displayLines[index];
            var paragraph = CreateParagraph();
            var prefix = (index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(digits) + "  ";
            AppendRun(paragraph, prefix, 0, prefix.Length, "Muted");
            _displayLines[index] = prefix + line;
            var lineEnd = lineStart + line.Length;
            var position = lineStart;
            while (matchIndex < matches.Count && matches[matchIndex].Index < lineEnd)
            {
                var token = matches[matchIndex];
                var tokenStart = Math.Max(position, token.Index);
                var tokenEnd = token.Index + token.Length;
                if (tokenEnd <= lineStart)
                {
                    matchIndex++;
                    continue;
                }
                AppendRun(paragraph, normalized, position, tokenStart);
                AppendRun(paragraph, normalized, tokenStart, Math.Min(tokenEnd, lineEnd), SyntaxBrush(token));
                position = Math.Min(tokenEnd, lineEnd);
                if (tokenEnd > lineEnd) break;
                matchIndex++;
            }
            AppendRun(paragraph, normalized, position, lineEnd);
            document.Blocks.Add(paragraph);
            lineStart = lineEnd + 1;
        }
        ShowDocument(document);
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
        var document = CreateDocument();
        var displayLines = new string[lines.Count];
        var copyLines = new string[lines.Count];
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
            copyLines[index] = marker + line.Text;
            displayLines[index] = prefix + line.Text;
            var paragraph = CreateParagraph();
            if (line.Kind != DiffKind.Context)
                paragraph.SetResourceReference(TextElement.BackgroundProperty, line.Kind == DiffKind.Added ? "DiffAddedBg" : "DiffRemovedBg");

            AppendRun(paragraph, prefix, 0, prefix.Length, "Muted");
            var position = 0;
            foreach (Match token in Syntax.Matches(line.Text))
            {
                AppendRun(paragraph, line.Text, position, token.Index);
                position = token.Index + token.Length;
                AppendRun(paragraph, line.Text, token.Index, position, SyntaxBrush(token));
            }
            AppendRun(paragraph, line.Text, position, line.Text.Length);
            document.Blocks.Add(paragraph);
        }
        _displayLines = displayLines;
        Text = string.Join(Environment.NewLine, copyLines);
        ShowDocument(document);
    }

    private static FlowDocument CreateDocument()
    {
        var document = new FlowDocument { PagePadding = new Thickness(0), LineHeight = 18 };
        document.SetResourceReference(TextElement.ForegroundProperty, "TextBody");
        document.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
        return document;
    }

    private static Paragraph CreateParagraph() => new() { Margin = new Thickness(0) };

    private static string SyntaxBrush(Match token)
    {
        if (token.Groups["comment"].Success) return "CodeComment";
        if (token.Groups["string"].Success) return "CodeString";
        if (token.Groups["number"].Success) return "CodeNumber";
        return token.Groups["keyword"].Success ? "CodeKeyword" : "CodeType";
    }

    private static void AppendRun(Paragraph paragraph, string text, int start, int end, string? brush = null)
    {
        if (end <= start) return;

        var run = new Run(text.Substring(start, end - start));
        if (brush is not null) run.SetResourceReference(TextElement.ForegroundProperty, brush);
        paragraph.Inlines.Add(run);
    }

    private void ShowDocument(FlowDocument document)
    {
        _editor.Document = document;
        _editor.ScrollToHome();
        if (IsLoaded) MeasurePageWidth();
    }

    private void MeasurePageWidth()
    {
        var typeface = new Typeface(_editor.FontFamily, _editor.FontStyle, _editor.FontWeight, _editor.FontStretch);
        var pixelsPerDip = VisualTreeHelper.GetDpi(_editor).PixelsPerDip;
        _unwrappedWidth = 0;
        foreach (var line in _displayLines)
        {
            var formatted = new FormattedText(line.Replace("\t", "        "), CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, typeface, _editor.FontSize, Brushes.Black, pixelsPerDip);
            _unwrappedWidth = Math.Max(_unwrappedWidth, formatted.WidthIncludingTrailingWhitespace);
        }
        ApplyPageWidth();
    }

    private void ApplyPageWidth()
    {
        var wrap = _wrap.IsChecked == true;
        _editor.HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        var viewportWidth = _editor.ActualWidth - _editor.Padding.Left - _editor.Padding.Right - 12;
        // The document shapes every colored run separately and can round each one up, so its lines are wider than the measured text.
        var pageWidth = Math.Min(1000000, Math.Max(viewportWidth, Math.Ceiling(_unwrappedWidth * 1.1) + 48));
        _editor.Document.PageWidth = wrap ? double.NaN : pageWidth;
    }
}
