using System.Windows;
using System.Windows.Markup;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Localization;

/// <summary>
/// Chinese, Japanese and Korean share characters that each language draws in its own way. WPF picks the fallback font
/// from the language of the element, so a window without it can show Chinese text with Japanese shapes.
/// </summary>
internal static class GlyphLanguage
{
    internal static void Apply(FrameworkElement root)
    {
        var tag = Loc.Language switch { "zh-Hans" => "zh-CN", "ja" => "ja-JP", "ko" => "ko-KR", _ => null };
        if (tag is not null) root.Language = XmlLanguage.GetLanguage(tag);
    }
}
