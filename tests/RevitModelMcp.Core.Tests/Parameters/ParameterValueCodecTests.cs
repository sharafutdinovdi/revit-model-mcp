using System.Globalization;
using RevitModelMcp.Core.Parameters;

namespace RevitModelMcp.Core.Tests.Parameters;

public sealed class ParameterValueCodecTests
{
    private static T InCulture<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            return action();
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Test]
    [Arguments("en-US", "12.5", 12.5)]
    [Arguments("de-DE", "12.5", 12.5)]
    [Arguments("ru-RU", "12,5", 12.5)]
    [Arguments("de-DE", "12,5", 12.5)]
    [Arguments("ru-RU", "-0,25", -0.25)]
    [Arguments("en-US", "-0.25", -0.25)]
    [Arguments("en-US", "1e-3", 0.001)]
    [Arguments("ru-RU", " 800 ", 800.0)]
    [Arguments("en-US", "1,5", 1.5)]
    [Arguments("en-US", "0,125", 0.125)]
    [Arguments("en-US", "12,34", 12.34)]
    [Arguments("en-US", "1500", 1500.0)]
    [Arguments("en-US", "1.500", 1.5)]
    [Arguments("en-US", "-0,5", -0.5)]
    public async Task ParseDouble_IgnoresCurrentCulture(string culture, string text, double expected)
    {
        await Assert.That(InCulture(culture, () => ParameterValueCodec.ParseDouble(text))).IsEqualTo(expected);
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("abc")]
    [Arguments("1,234.5")]
    [Arguments("1.234,5")]
    [Arguments("1,234,567")]
    [Arguments("1.234.567")]
    [Arguments("1,500")]
    [Arguments("-12,500")]
    [Arguments("100,000")]
    [Arguments("3,000")]
    [Arguments("+3,000")]
    [Arguments(" 3,000 ")]
    [Arguments("NaN")]
    [Arguments("Infinity")]
    [Arguments("-Infinity")]
    public async Task ParseDouble_RejectsInvalidInput(string text)
    {
        await Assert.That(ParameterValueCodec.TryParseDouble(text, out _, out var error)).IsFalse();
        await Assert.That(error).IsNotNull();
        await Assert.That(() => ParameterValueCodec.ParseDouble(text)).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("1,234.5")]
    [Arguments("1,500")]
    [Arguments("-12,500")]
    [Arguments("100,000")]
    [Arguments("3,000")]
    [Arguments("+3,000")]
    [Arguments(" 3,000 ")]
    public async Task ParseDouble_AmbiguousSeparatorsMentionThousands(string text)
    {
        var ok = ParameterValueCodec.TryParseDouble(text, out _, out var error, "threshold");
        await Assert.That(ok).IsFalse();
        await Assert.That(error!).Contains("thousands").And.Contains("threshold").And.Contains(text.Trim());
    }

    [Test]
    [Arguments("en-US", " 42 ", 42)]
    [Arguments("ru-RU", "-7", -7)]
    [Arguments("de-DE", "0", 0)]
    public async Task ParseInt_ParsesInvariantIntegers(string culture, string text, int expected)
    {
        await Assert.That(InCulture(culture, () => ParameterValueCodec.ParseInt(text))).IsEqualTo(expected);
    }

    [Test]
    [Arguments("")]
    [Arguments("1.5")]
    [Arguments("1,5")]
    [Arguments("x")]
    [Arguments("2147483648")]
    [Arguments("-2147483649")]
    public async Task ParseInt_RejectsNonIntegersAndOverflow(string text)
    {
        await Assert.That(ParameterValueCodec.TryParseInt(text, out _, out var error)).IsFalse();
        await Assert.That(error).IsNotNull();
        await Assert.That(() => ParameterValueCodec.ParseInt(text)).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("en-US", " 123456789012 ", 123456789012L)]
    [Arguments("ru-RU", "-5", -5L)]
    public async Task ParseElementId_ParsesInvariantLongs(string culture, string text, long expected)
    {
        await Assert.That(InCulture(culture, () => ParameterValueCodec.ParseElementId(text))).IsEqualTo(expected);
    }

    [Test]
    [Arguments("")]
    [Arguments("12.5")]
    [Arguments("Level 1")]
    public async Task ParseElementId_RejectsNonIntegers(string text)
    {
        await Assert.That(ParameterValueCodec.TryParseElementId(text, out _, out _)).IsFalse();
        await Assert.That(() => ParameterValueCodec.ParseElementId(text)).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("en-US")]
    [Arguments("ru-RU")]
    public async Task FormatRoundTrip_ParsesBackToTheSameValue(string culture)
    {
        foreach (var value in new[] { 0.0, 1.0, -2500.5, 123456.789, 1.0 / 3.0 })
        {
            var text = InCulture(culture, () => ParameterValueCodec.FormatRoundTrip(value));
            await Assert.That(double.Parse(text, CultureInfo.InvariantCulture)).IsEqualTo(value);
        }
    }

    [Test]
    public async Task ValidateAndCoerce_StrictModeKeepsTypeContract()
    {
        await Assert.That(ParameterValueCodec.ValidateAndCoerce("P", "String", "a")).IsEqualTo("a");
        await Assert.That(ParameterValueCodec.ValidateAndCoerce("P", "Integer", 3L)).IsEqualTo(3);
        await Assert.That(ParameterValueCodec.ValidateAndCoerce("P", "Double", 3)).IsEqualTo(3.0);
        await Assert.That(() => ParameterValueCodec.ValidateAndCoerce("P", "Integer", "3")).Throws<ArgumentException>();
        await Assert.That(() => ParameterValueCodec.ValidateAndCoerce("P", "Double", "3,5")).Throws<ArgumentException>();
        await Assert.That(() => ParameterValueCodec.ValidateAndCoerce("P", "String", 3)).Throws<ArgumentException>();
        await Assert.That(() => ParameterValueCodec.ValidateAndCoerce("P", "ElementId", 3)).Throws<ArgumentException>();
        await Assert.That(() => ParameterValueCodec.ValidateAndCoerce("P", "Integer", 3_000_000_000L)).Throws<ArgumentException>();
    }
}
