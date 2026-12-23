using System.Globalization;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Parameters;

/// <summary>
/// Parses parameter value text and checks JSON values against parameter storage types.
/// Parsing never depends on the current culture.
/// </summary>
public static class ParameterValueCodec
{
    /// <summary>
    /// Explains why number separators cannot be read safely: <c>1,500</c> may be 1500 or 1.5, and several
    /// separators mix thousands with decimals. Returns null when the text has at most one clear decimal mark.
    /// Text with letters other than an exponent is not a number and is never reported as ambiguous.
    /// </summary>
    public static string? SeparatorError(string text, string fieldName)
    {
        if (!Regex.IsMatch(text, "^[+-]?[0-9.,]+([eE][+-]?[0-9]+)?$")) return null;
        var separators = text.Count(c => c is ',' or '.');
        if (separators < 2 && !Regex.IsMatch(text, "^[+-]?(?!0,)[0-9]{1,3},[0-9]{3}([eE][+-]?[0-9]+)?$")) return null;
        return $"The {fieldName} '{text}' is ambiguous: its separators may mark thousands or decimals; " +
               "omit thousands separators and use a single '.' as the decimal mark.";
    }

    public static double ParseDouble(string raw, string fieldName = "value") =>
        TryParseDouble(raw, out var value, out var error, fieldName) ? value : throw new ArgumentException(error);

    public static bool TryParseDouble(string raw, out double value, out string? error, string fieldName = "value")
    {
        value = 0;
        var text = raw?.Trim();
        if (text is null || text.Length == 0)
        {
            error = $"The {fieldName} must not be empty.";
            return false;
        }

        error = SeparatorError(text, fieldName);
        if (error is not null) return false;

        text = text.Replace(',', '.');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            error = $"The {fieldName} '{raw!.Trim()}' is not a number.";
            return false;
        }

        if (double.IsNaN(parsed) || double.IsInfinity(parsed))
        {
            error = $"The {fieldName} '{raw!.Trim()}' must be a finite number.";
            return false;
        }

        value = parsed;
        error = null;
        return true;
    }

    public static int ParseInt(string raw, string fieldName = "value") =>
        TryParseInt(raw, out var value, out var error, fieldName) ? value : throw new ArgumentException(error);

    public static bool TryParseInt(string raw, out int value, out string? error, string fieldName = "value")
    {
        value = 0;
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            error = $"The {fieldName} must not be empty.";
            return false;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            error = null;
            return true;
        }

        error = long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            ? $"The {fieldName} '{text}' is outside the supported integer range."
            : $"The {fieldName} '{text}' is not an integer.";
        return false;
    }

    public static long ParseElementId(string raw, string fieldName = "value") =>
        TryParseElementId(raw, out var value, out var error, fieldName) ? value : throw new ArgumentException(error);

    public static bool TryParseElementId(string raw, out long value, out string? error, string fieldName = "value")
    {
        value = 0;
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            error = $"The {fieldName} must not be empty.";
            return false;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            error = null;
            return true;
        }

        error = $"The {fieldName} '{text}' is not an element ID.";
        return false;
    }

    /// <summary>Validates a JSON value against a parameter storage type and returns it as string, int or double.</summary>
    public static object ValidateAndCoerce(string parameterName, string storageType, object? value)
    {
        if (value is null) throw new ArgumentException($"Parameter '{parameterName}' value must be a JSON string, integer or finite number.");
        ParameterResolution.ValidateJsonValue(parameterName, value);
        if (storageType == "String" && value is string text) return text;
        if (storageType == "Integer" && value is int integer) return integer;
        if (storageType == "Integer" && value is long wide && wide is >= int.MinValue and <= int.MaxValue) return (int)wide;
        if (storageType == "Double" && value is int or long or double or float or decimal)
        {
            var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (!double.IsNaN(number) && !double.IsInfinity(number)) return number;
        }

        if (storageType is not ("String" or "Integer" or "Double"))
            throw new ArgumentException($"Parameter '{parameterName}' has unsupported storage type {storageType}; ElementId parameters cannot be set.");
        throw new ArgumentException($"Parameter '{parameterName}' expects {storageType} storage type value.");
    }

    public static string FormatRoundTrip(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
