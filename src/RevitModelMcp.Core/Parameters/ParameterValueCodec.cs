using System.Globalization;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Parameters;

/// <summary>Measurable kind of a parameter spec, as far as value conversion is concerned.</summary>
public enum ParameterSpecKind
{
    None,
    Length,
    Area,
    Volume,
    Angle,
    Other
}

/// <summary>
/// Single place that parses parameter value text and converts between script units
/// (millimetres, square metres, cubic metres, degrees) and Revit internal units (feet, radians).
/// Parsing never depends on the current culture.
/// </summary>
public static class ParameterValueCodec
{
    private const double MillimetersPerFoot = 304.8;
    private const double SquareMetersPerSquareFoot = 0.09290304;
    private const double CubicMetersPerCubicFoot = 0.028316846592;

    public static double ParseDouble(string raw, string fieldName = "value") =>
        TryParseDouble(raw, out var value, out var error, fieldName) ? value : throw new ArgumentException(error);

    public static bool TryParseDouble(string raw, out double value, out string? error, string fieldName = "value")
    {
        value = 0;
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            error = $"The {fieldName} must not be empty.";
            return false;
        }

        var commas = text!.Count(c => c == ',');
        var dots = text.Count(c => c == '.');
        if (commas > 1 || dots > 1 || commas == 1 && dots == 1)
        {
            error = $"The {fieldName} '{text}' has ambiguous decimal or thousands separators; omit thousands separators " +
                    "and use a single '.' or ',' as the decimal mark.";
            return false;
        }

        if (commas == 1) text = text.Replace(',', '.');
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

    /// <summary>Validates a JSON value against a parameter storage type and returns it as string, int, double or long (ElementId).</summary>
    public static object ValidateAndCoerce(string parameterName, string storageType, object? value, bool allowNumericStrings = false)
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

        if (allowNumericStrings)
        {
            if (storageType == "Integer" && value is string integerText)
                return TryParseInt(integerText, out var parsedInt, out var intError, parameterName)
                    ? parsedInt : throw new ArgumentException(intError);
            if (storageType == "Double" && value is string doubleText)
                return TryParseDouble(doubleText, out var parsedDouble, out var doubleError, parameterName)
                    ? parsedDouble : throw new ArgumentException(doubleError);
            if (storageType == "ElementId")
            {
                if (value is int or long) return Convert.ToInt64(value, CultureInfo.InvariantCulture);
                if (value is string idText)
                    return TryParseElementId(idText, out var parsedId, out var idError, parameterName)
                        ? parsedId : throw new ArgumentException(idError);
            }
        }

        if (storageType is not ("String" or "Integer" or "Double") && !(allowNumericStrings && storageType == "ElementId"))
            throw new ArgumentException($"Parameter '{parameterName}' has unsupported storage type {storageType}; ElementId parameters cannot be set.");
        throw new ArgumentException($"Parameter '{parameterName}' expects {storageType} storage type value.");
    }

    /// <summary>Converts a script-unit value (mm, m2, m3, degrees) to Revit internal units.</summary>
    public static double ToInternal(ParameterSpecKind spec, double displayValue, bool convertVolumeAndAngle = true)
    {
        if (double.IsNaN(displayValue) || double.IsInfinity(displayValue))
            throw new ArgumentException("The value must be a finite number.", nameof(displayValue));
        return spec switch
        {
            ParameterSpecKind.Length => displayValue / MillimetersPerFoot,
            ParameterSpecKind.Area => displayValue / SquareMetersPerSquareFoot,
            ParameterSpecKind.Volume when convertVolumeAndAngle => displayValue / CubicMetersPerCubicFoot,
            ParameterSpecKind.Angle when convertVolumeAndAngle => displayValue * Math.PI / 180.0,
            _ => displayValue
        };
    }

    /// <summary>Exact inverse of <see cref="ToInternal"/>.</summary>
    public static double FromInternal(ParameterSpecKind spec, double internalValue, bool convertVolumeAndAngle = true) =>
        spec switch
        {
            ParameterSpecKind.Length => internalValue * MillimetersPerFoot,
            ParameterSpecKind.Area => internalValue * SquareMetersPerSquareFoot,
            ParameterSpecKind.Volume when convertVolumeAndAngle => internalValue * CubicMetersPerCubicFoot,
            ParameterSpecKind.Angle when convertVolumeAndAngle => internalValue * 180.0 / Math.PI,
            _ => internalValue
        };

    public static string FormatRoundTrip(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
