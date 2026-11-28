using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Control;

public partial class ToolCodeWindow : Window
{
    private readonly string _source;
    private sealed record SourceLine(int Number, string Text);

    internal ToolCodeWindow(ToolDefinition tool, string label)
    {
        InitializeComponent();
        Icon = AppDialog.LoadAppIcon();
        HouseTheme.Attach(this);
        Heading.Text = label;
        var saved = DateTimeOffset.TryParse(tool.Created, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.LocalDateTime.ToString("dd MMM yyyy HH:mm", CultureInfo.GetCultureInfo("en")) : tool.Created;
        Metadata.Inlines.Add(new Run(tool.Name) { FontFamily = (FontFamily)FindResource("MonoFont") });
        var details = $" · revision {tool.Revision[..12]}";
        if (tool.TestedRevitYears.Length != 0) details += $" · tested in Revit {string.Join(", ", tool.TestedRevitYears)}";
        if (saved.Length != 0) details += $" · saved {saved}";
        Metadata.Inlines.Add(new Run(details));
        _source = tool.Code;
        Source.ItemsSource = _source.Split('\n').Select((line, index) => new SourceLine(index + 1, line.TrimEnd('\r'))).ToArray();
    }


    private void CopyClick(object sender, RoutedEventArgs args)
    {
        try { Clipboard.SetText(_source); Error.Text = ""; }
        catch (Exception exception) { Error.Text = exception.Message; }
    }
}
