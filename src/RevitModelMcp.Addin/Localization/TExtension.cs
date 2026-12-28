using System.Windows.Markup;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Localization;

/// <summary>Translates a text in XAML: <c>{loc:T 'Close'}</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension()
    {
    }

    public TExtension(string text) => Text = text;

    /// <summary>The English text.</summary>
    [ConstructorArgument("text")]
    public string Text { get; set; } = "";

    /// <summary>Tells two meanings of the same English text apart.</summary>
    public string? Context { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Text, Context);
}
