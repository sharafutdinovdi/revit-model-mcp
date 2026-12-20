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
    public async Task ParseDouble_AmbiguousSeparatorsMentionThousands()
    {
        ParameterValueCodec.TryParseDouble("1,234.5", out _, out var error, "threshold");
        await Assert.That(error!).Contains("thousands").And.Contains("threshold");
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
    [Arguments(ParameterSpecKind.Length, true)]
    [Arguments(ParameterSpecKind.Area, true)]
    [Arguments(ParameterSpecKind.Volume, true)]
    [Arguments(ParameterSpecKind.Volume, false)]
    [Arguments(ParameterSpecKind.Angle, true)]
    [Arguments(ParameterSpecKind.Angle, false)]
    [Arguments(ParameterSpecKind.Other, true)]
    [Arguments(ParameterSpecKind.None, true)]
    public async Task ToInternal_FromInternal_RoundTrip(ParameterSpecKind spec, bool convert)
    {
        foreach (var value in new[] { 0.0, 1.0, -2500.5, 123456.789 })
        {
            var internalValue = ParameterValueCodec.ToInternal(spec, value, convert);
            var back = ParameterValueCodec.FromInternal(spec, internalValue, convert);
            await Assert.That(Math.Abs(back - value)).IsLessThan(1e-9);
            var text = ParameterValueCodec.FormatRoundTrip(back);
            await Assert.That(double.Parse(text, CultureInfo.InvariantCulture)).IsEqualTo(back);
        }
    }

    [Test]
    public async Task ToInternal_UsesRevitUnitFactors()
    {
        await Assert.That(ParameterValueCodec.ToInternal(ParameterSpecKind.Length, 304.8)).IsEqualTo(1.0);
        await Assert.That(Math.Abs(ParameterValueCodec.ToInternal(ParameterSpecKind.Area, 0.09290304) - 1.0)).IsLessThan(1e-12);
        await Assert.That(Math.Abs(ParameterValueCodec.ToInternal(ParameterSpecKind.Volume, 0.028316846592) - 1.0)).IsLessThan(1e-12);
        await Assert.That(Math.Abs(ParameterValueCodec.ToInternal(ParameterSpecKind.Angle, 180) - Math.PI)).IsLessThan(1e-12);
        await Assert.That(ParameterValueCodec.ToInternal(ParameterSpecKind.Volume, 5, convertVolumeAndAngle: false)).IsEqualTo(5.0);
        await Assert.That(ParameterValueCodec.ToInternal(ParameterSpecKind.Angle, 90, convertVolumeAndAngle: false)).IsEqualTo(90.0);
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task ToInternal_RejectsNonFinite(double value)
    {
        await Assert.That(() => ParameterValueCodec.ToInternal(ParameterSpecKind.Length, value)).Throws<ArgumentException>();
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

    [Test]
    public async Task ValidateAndCoerce_NumericStringsAcceptedWhenAllowed()
    {
        await Assert.That(ParameterValueCodec.ValidateAndCoerce("P", "Integer", " 7 ", true)).IsEqualTo(7);
        await Assert.That(ParameterValueCodec.ValidateAndCoerce("P", "Double", "3,5", true)).IsEqualTo(3.5);
        await Assert.That(ParameterValueCodec.ValidateAndCoerce("P", "Double", "3.5", true)).IsEqualTo(3.5);
        await Assert.That(ParameterValueCodec.ValidateAndCoerce("P", "ElementId", "12345", true)).IsEqualTo(12345L);
        await Assert.That(ParameterValueCodec.ValidateAndCoerce("P", "ElementId", 12, true)).IsEqualTo(12L);
        await Assert.That(() => ParameterValueCodec.ValidateAndCoerce("P", "Integer", "1.5", true)).Throws<ArgumentException>();
        await Assert.That(() => ParameterValueCodec.ValidateAndCoerce("P", "Double", "1,234.5", true)).Throws<ArgumentException>();
        await Assert.That(() => ParameterValueCodec.ValidateAndCoerce("P", "String", 3, true)).Throws<ArgumentException>();
    }
}
