using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Catalogue;

/// <summary>One line of the picker. The mark stays when a search hides the line.</summary>
internal sealed class RibbonToolChoice(RibbonLayoutTool tool, string location) : INotifyPropertyChanged
{
    private bool _isChosen;

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Label => tool.Label;
    public string Description => tool.Description;
    public string Location { get; } = location;
    // Read when the line scrolls into view, so opening the picker decodes only the icons it shows.
    public ImageSource Icon => ToolIcons.Load(tool.Presentation, 32, toolName: tool.Name);
    internal string Name => tool.Name;

    public bool IsChosen
    {
        get => _isChosen;
        set
        {
            if (_isChosen == value) return;
            _isChosen = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChosen)));
        }
    }

    public override string ToString() => $"{Label}, {Location}";
}

public partial class RibbonToolPicker : Window
{
    private readonly RibbonToolChoice[] _choices;
    private readonly int _room;

    internal RibbonToolPicker(string place, RibbonToolChoice[] choices, int room)
    {
        _choices = choices;
        _room = room;
        InitializeComponent();
        Icon = Control.AppDialog.LoadAppIcon();
        HouseTheme.Attach(this);
        Heading.Text = Loc.F("Choose tools for {0}", place);
        Heading.ToolTip = Heading.Text;
        foreach (var choice in choices) choice.PropertyChanged += (_, _) => ShowStatus();
        Choices.ItemsSource = choices;
        ShowStatus();
    }

    internal string[] Chosen => _choices.Where(choice => choice.IsChosen).Select(choice => choice.Name).ToArray();

    private void ShowStatus()
    {
        var count = _choices.Count(choice => choice.IsChosen);
        Status.Text = _choices.Length == 0 ? Loc.T("All your tools are already here.") : Loc.F("{0} selected, room for {1}.", count, _room);
        Status.SetResourceReference(TextBlock.ForegroundProperty, count > _room ? "Error" : "Muted");
        Accept.IsEnabled = count > 0 && count <= _room;
    }

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        var query = Search.Text.Trim();
        Choices.ItemsSource = _choices.Where(choice => choice.Label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
            choice.Description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || choice.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
    }

    private void ChoicesKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Space || Choices.SelectedItem is not RibbonToolChoice choice) return;
        choice.IsChosen = !choice.IsChosen;
        args.Handled = true;
    }

    private void AcceptClick(object sender, RoutedEventArgs args) => DialogResult = true;
}
