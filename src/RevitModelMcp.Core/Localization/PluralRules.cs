namespace RevitModelMcp.Core.Localization;

/// <summary>The CLDR plural rules for whole numbers in the interface languages.</summary>
internal static class PluralRules
{
    internal static int FormCount(string language) => language switch
    {
        "zh-Hans" or "ja" or "ko" => 1,
        "cs" or "pl" or "ru" or "uk" => 3,
        _ => 2
    };

    /// <summary>The index of the form that a count uses.</summary>
    internal static int Form(string language, long count)
    {
        var tens = count % 100;
        var ones = count % 10;
        var isFew = ones is >= 2 and <= 4 && tens is < 12 or > 14;
        return language switch
        {
            "zh-Hans" or "ja" or "ko" => 0,
            "fr" or "pt-BR" => count is 0 or 1 ? 0 : 1,
            "cs" => count switch { 1 => 0, >= 2 and <= 4 => 1, _ => 2 },
            "pl" => count == 1 ? 0 : isFew ? 1 : 2,
            "ru" or "uk" => ones == 1 && tens != 11 ? 0 : isFew ? 1 : 2,
            _ => count == 1 ? 0 : 1
        };
    }
}
