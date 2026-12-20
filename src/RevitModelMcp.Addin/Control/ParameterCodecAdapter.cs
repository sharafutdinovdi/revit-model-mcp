using System.Globalization;
using Autodesk.Revit.DB;
using RevitModelMcp.Core.Parameters;

namespace RevitModelMcp.Control;

/// <summary>Thin Revit API adapter over <see cref="ParameterValueCodec"/>: unit conversion and parameter reads and writes.</summary>
internal static class ParameterCodecAdapter
{
    internal static ParameterSpecKind ToSpecKind(ForgeTypeId dataType)
    {
        if (dataType.Equals(SpecTypeId.Length)) return ParameterSpecKind.Length;
        if (dataType.Equals(SpecTypeId.Area)) return ParameterSpecKind.Area;
        if (dataType.Equals(SpecTypeId.Volume)) return ParameterSpecKind.Volume;
        if (dataType.Equals(SpecTypeId.Angle)) return ParameterSpecKind.Angle;
        if (dataType.Equals(SpecTypeId.Number)) return ParameterSpecKind.None;
        return UnitUtils.IsMeasurableSpec(dataType) ? ParameterSpecKind.Other : ParameterSpecKind.None;
    }

    /// <summary>
    /// Length is millimetres, area m2; volume (m3) and angle (degrees) only when <paramref name="useScriptUnits"/> is set.
    /// Other measurable specs use the project display unit when <paramref name="fallbackToProjectUnits"/> is set,
    /// pass through when script units are off and fail otherwise.
    /// </summary>
    internal static double ToInternal(Document? document, ForgeTypeId dataType, double value, bool useScriptUnits,
        bool fallbackToProjectUnits = false)
    {
        var kind = ToSpecKind(dataType);
        switch (kind)
        {
            case ParameterSpecKind.Length:
                return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Millimeters);
            case ParameterSpecKind.Area:
                return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.SquareMeters);
            case ParameterSpecKind.Volume when useScriptUnits:
                return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.CubicMeters);
            case ParameterSpecKind.Angle when useScriptUnits && !fallbackToProjectUnits:
                return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Degrees);
            case ParameterSpecKind.Angle or ParameterSpecKind.Other when fallbackToProjectUnits && document is not null:
                return UnitUtils.ConvertToInternalUnits(value,
                    document.GetUnits().GetFormatOptions(dataType).GetUnitTypeId());
            case ParameterSpecKind.Other when useScriptUnits:
                throw new ArgumentException("The parameter has no supported display unit.");
            default:
                return value;
        }
    }

    internal static double FromInternal(ForgeTypeId dataType, double internalValue, bool useScriptUnits)
    {
        var kind = ToSpecKind(dataType);
        return kind switch
        {
            ParameterSpecKind.Length => UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.Millimeters),
            ParameterSpecKind.Area => UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.SquareMeters),
            ParameterSpecKind.Volume when useScriptUnits => UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.CubicMeters),
            ParameterSpecKind.Angle when useScriptUnits => UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.Degrees),
            _ => internalValue
        };
    }

    /// <summary>Writes a value already validated by <see cref="ParameterValueCodec.ValidateAndCoerce"/>; returns whether Revit accepted it.</summary>
    internal static bool WriteParameter(Parameter parameter, object value, bool useScriptUnits) =>
        parameter.StorageType switch
        {
            StorageType.String => parameter.Set((string)value),
            StorageType.Integer => parameter.Set((int)value),
            StorageType.Double => parameter.Set(ToInternal(parameter.Element?.Document, parameter.Definition.GetDataType(),
                (double)value, useScriptUnits)),
            _ => throw new ArgumentException("Only String, Integer and Double parameters are supported; ElementId parameters cannot be set.")
        };

    internal static string ReadParameterValue(Parameter parameter, bool useScriptUnits = false)
    {
        if (!parameter.HasValue) return string.Empty;
        if (parameter.StorageType == StorageType.String) return parameter.AsString() ?? string.Empty;
        if (parameter.StorageType == StorageType.Integer) return parameter.AsInteger().ToString(CultureInfo.InvariantCulture);
        if (parameter.StorageType != StorageType.Double) throw new ArgumentException("Unsupported parameter storage type.");
        return ParameterValueCodec.FormatRoundTrip(FromInternal(parameter.Definition.GetDataType(), parameter.AsDouble(), useScriptUnits));
    }
}
