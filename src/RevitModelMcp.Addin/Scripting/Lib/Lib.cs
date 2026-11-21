using System.Collections.ObjectModel;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Nice3point.Revit.Extensions;
using RevitModelMcp.Capture;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Policy;

// The script compiler imports this namespace in both source forms.
namespace RevitModelMcp.Control;

/// <summary>Provides model operations within the current script execution.</summary>
public static class Lib
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyValues =
        new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>());

    /// <summary>Represents an instance and the values of its requested parameters.</summary>
    /// <param name="Id">The element ID.</param>
    /// <param name="Values">The values keyed by case-insensitive parameter name.</param>
    public sealed record ElementRow(long Id, IReadOnlyDictionary<string, object?> Values);

    /// <summary>Represents a model level.</summary>
    /// <param name="Id">The level ID.</param>
    /// <param name="Name">The level name.</param>
    /// <param name="ElevationMm">The elevation in millimeters.</param>
    public sealed record LevelRow(long Id, string Name, double ElevationMm);

    /// <summary>Represents a room and its computed dimensions.</summary>
    /// <param name="Id">The room ID.</param>
    /// <param name="Number">The room number.</param>
    /// <param name="Name">The room name.</param>
    /// <param name="Level">The level name, or <see langword="null" /> for a room without a level.</param>
    /// <param name="AreaM2">The computed area in square meters.</param>
    /// <param name="VolumeM3">The computed volume in cubic meters.</param>
    public sealed record RoomRow(long Id, string Number, string Name, string? Level, double AreaM2, double VolumeM3);

    /// <summary>Gets the reported omissions from the current script.</summary>
    public static IReadOnlyList<SkippedRead> Skipped
    {
        get
        {
            _ = Context;
            var diagnostics = SkippedReadDiagnostics.Current;
            return diagnostics is not null ? diagnostics.Items.AsReadOnly() : Array.Empty<SkippedRead>();
        }
    }

    /// <summary>Reads element instances in one category with optional parameter values.</summary>
    /// <param name="category">The Revit category name, English alias, or built-in name.</param>
    /// <param name="parameters">The parameter names to include in each row.</param>
    /// <returns>The matching rows; missing values are <see langword="null" />.</returns>
    public static IReadOnlyList<ElementRow> Query(string category, params string[] parameters)
    {
        ValidateName(category, nameof(category));
        if (parameters is null) throw new ArgumentNullException(nameof(parameters));
        foreach (var name in parameters) ValidateName(name, nameof(parameters));
        var names = parameters.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var document = Document;
        var context = Context;
        using var collector = CollectCategory(document, category);
        var rows = new List<ElementRow>();
        foreach (var element in collector)
        {
            context.ThrowIfCancellationRequested();
            var id = RevitValueReader.GetId(element.Id);
            if (names.Length == 0)
            {
                rows.Add(new ElementRow(id, EmptyValues));
                continue;
            }
            var candidates = FindParameters(element, id);
            if (candidates is null) continue;
            var values = new Dictionary<string, object?>(names.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var name in names) values.Add(name, ReadParameter(candidates, id, name));
            rows.Add(new ElementRow(id, values));
        }
        return rows;
    }

    /// <summary>Reads a parameter by name from an element or its type.</summary>
    /// <param name="id">The element ID.</param>
    /// <param name="name">The visible name, built-in name or alias, or shared parameter GUID.</param>
    /// <returns>The value in library units, or <see langword="null" /> when no value is available.</returns>
    public static object? GetParameter(long id, string name)
    {
        ValidateName(name, nameof(name));
        var element = FindElement(Document, id);
        if (element is null) return null;
        var candidates = FindParameters(element, id);
        return candidates is null ? null : ReadParameter(candidates, id, name);
    }

    /// <summary>Sets a parameter within the caller's open model transaction.</summary>
    /// <param name="id">The instance or type ID.</param>
    /// <param name="name">The visible name, built-in name or alias, or shared parameter GUID.</param>
    /// <param name="value">The string, integer, or numeric value in library units.</param>
    /// <returns><see langword="true" /> if Revit accepted the write; otherwise, <see langword="false" />.</returns>
    /// <exception cref="InvalidOperationException">The script has no writable transaction or the workstation is locked.</exception>
    /// <remarks>An instance match takes precedence; a write to a type parameter affects all instances of that type.</remarks>
    public static bool SetParameter(long id, string name, object value)
    {
        ValidateName(name, nameof(name));
        if (value is null) throw new ArgumentNullException(nameof(value));
        var context = Context;
        var document = Document;
        if (ActionCommandExecutor.ReadOnlyMode) throw new InvalidOperationException(PolicyProvider.ReadOnlyMessage);
        if (!context.TracksScopes || !document.IsModifiable)
            throw new InvalidOperationException("Lib.SetParameter requires an open transaction in auto or group mode.");
        context.ThrowIfCancellationRequested();
        var element = FindElement(document, id);
        if (element is null) return false;
        try
        {
            var (parameter, _) = ActionMutations.ResolveParameter(element, name, null, preferInstance: true);
            if (parameter.IsReadOnly) throw new InvalidOperationException($"Parameter '{name}' is read-only.");
            ActionMutations.WriteParameter(parameter, name, value, useScriptUnits: true);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                          Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            RecordSkip($"element {id} write parameter {name}", exception);
            return false;
        }
    }

    /// <summary>Lists levels in elevation order.</summary>
    /// <returns>The levels with their elevations in millimeters.</returns>
    public static IReadOnlyList<LevelRow> Levels()
    {
        var document = Document;
        var context = Context;
        const int pageSize = 2000;
        var page = CatalogReader.Read(document, "levels", null, pageSize);
        var rows = new List<LevelRow>(page.Total);
        while (true)
        {
            foreach (var item in page.Items)
            {
                context.ThrowIfCancellationRequested();
                var id = item.Id.GetValueOrDefault();
                if (FindElement(document, id) is not Level level) continue;
                try
                {
                    rows.Add(new LevelRow(id, item.Name, RevitValueReader.ToMillimeters(level.Elevation)));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException exception)
                {
                    RecordSkip($"level {id}", exception);
                }
            }
            if (!page.HasMore) break;
            page = CatalogReader.Read(document, "levels", null, pageSize, checked((int)page.NextOffset));
        }
        return rows;
    }

    /// <summary>Lists non-template views.</summary>
    /// <param name="type">The Revit view type name, or <see langword="null" /> for all types.</param>
    /// <param name="nameContains">The case-insensitive name substring, or <see langword="null" /> for all names.</param>
    /// <returns>The matching views.</returns>
    public static IReadOnlyList<ViewListItem> Views(string? type = null, string? nameContains = null)
        => ReadCommandReader.ReadViews(Document, type, nameContains).Views;

    /// <summary>Lists sheets and their placed views and schedules.</summary>
    /// <returns>The sheets ordered by number.</returns>
    public static IReadOnlyList<SheetListItem> Sheets()
    {
        var document = Document;
        _ = Diagnostics;
        var job = ControlJobParseResult.Create(ControlJobKind.ListSheets, "list-sheets");
        job.Limit = int.MaxValue;
        return SheetListReader.Read(document, job).Sheets;
    }

    /// <summary>Lists room identity and measurements without boundary geometry.</summary>
    /// <returns>The rooms, including unplaced rooms.</returns>
    public static IReadOnlyList<RoomRow> Rooms()
    {
        var context = Context;
        using var collector = CollectCategory(Document, nameof(BuiltInCategory.OST_Rooms));
        var rows = new List<RoomRow>();
        foreach (var element in collector)
        {
            context.ThrowIfCancellationRequested();
            if (element is not Room room) continue;
            var id = RevitValueReader.GetId(room.Id);
            try
            {
                var details = ViewElementReader.ReadRoom(room, includeBoundaries: false);
                rows.Add(new RoomRow(id, room.Number, room.Name, details.Level, details.AreaM2, details.VolumeM3));
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException exception)
            {
                RecordSkip($"room {id}", exception);
            }
        }
        return rows;
    }

    /// <summary>Reads the current selection in the script's target UI document.</summary>
    /// <returns>The selected IDs; an unavailable selection is reported as skipped.</returns>
    public static IReadOnlyList<long> Selection()
    {
        var context = Context;
        var uiDocument = context.UiDocument;
        if (uiDocument is not null && uiDocument.Document.Equals(context.Document))
            return uiDocument.Selection.GetElementIds().Select(RevitValueReader.GetId).ToArray();
        RecordSkip("selection", new InvalidOperationException("The target document has no active UI selection."));
        return [];
    }

    /// <summary>Creates a tabular result with named columns and ordered cells.</summary>
    /// <param name="columns">The column names in cell order.</param>
    /// <param name="rows">The rows with one cell per column.</param>
    /// <returns>The result with <c>columns</c> and <c>rows</c> properties.</returns>
    public static object Table(string[] columns, IEnumerable<object?[]> rows)
    {
        if (columns is null) throw new ArgumentNullException(nameof(columns));
        if (rows is null) throw new ArgumentNullException(nameof(rows));
        return new { columns, rows = ValidateRows() };

        IEnumerable<object?[]> ValidateRows()
        {
            foreach (var row in rows)
            {
                if (row is null || row.Length != columns.Length)
                    throw new ArgumentException("Each row must have one cell per column.", nameof(rows));
                yield return row;
            }
        }
    }

    /// <summary>Reads the table supplied by a spreadsheet form field.</summary>
    /// <param name="inline">The inline table argument, or <see langword="null" /> for a spill file.</param>
    /// <param name="path">The registered input path for this run, or <see langword="null" /> for inline data.</param>
    /// <returns>The table with named columns and typed cells.</returns>
    public static RevitModelMcp.Core.Spreadsheets.SpreadsheetTable ReadTable(string? inline, string? path) =>
        RevitModelMcp.PackForms.PackRunArguments.ReadTable(inline, path);

    private static ScriptContext Context => ScriptContext.Current ??
        throw new InvalidOperationException("Lib requires an active script on the Revit thread.");

    private static Document Document => Context.Document ??
        throw new InvalidOperationException("The script has no target document.");

    private static SkippedReadDiagnostics Diagnostics => SkippedReadDiagnostics.Current ??= new SkippedReadDiagnostics();

    private static FilteredElementCollector CollectCategory(Document document, string category)
        => QueryFilterBuilder.Build(document, new ElementFilterSpec { Categories = [category] }, []).CreateCollector();

    private static void RecordSkip(string what, Exception exception) => Diagnostics.Add(what, exception);

    private static void ValidateName(string name, string argument)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A name is required.", argument);
    }

    private static Element? FindElement(Document document, long id)
    {
        try
        {
            var element = ActionCommandExecutor.CreateId(id).ToElement(document);
            if (element is not null) return element;
            RecordSkip($"element {id}", new ArgumentException("Element was not found."));
        }
        catch (Exception exception) when (exception is OverflowException or Autodesk.Revit.Exceptions.ArgumentException)
        {
            RecordSkip($"element {id}", exception);
        }
        return null;
    }

    private static List<(Parameter Parameter, ParameterCandidate Candidate)>? FindParameters(Element element, long id)
    {
        try
        {
            return ActionMutations.CollectParameterCandidates(element, includeType: true);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException exception)
        {
            RecordSkip($"element {id} parameters", exception);
            return null;
        }
    }

    private static object? ReadParameter(List<(Parameter Parameter, ParameterCandidate Candidate)> candidates, long id, string name)
    {
        try
        {
            var (parameter, _) = ActionMutations.ResolveParameter(candidates, name, null, preferInstance: true);
            if (!parameter.HasValue) return null;
            return parameter.StorageType switch
            {
                StorageType.String => parameter.AsString(),
                StorageType.Integer => parameter.AsInteger(),
                StorageType.ElementId => RevitValueReader.GetId(parameter.AsElementId()),
                StorageType.Double => ReadDouble(parameter),
                _ => throw new ArgumentException("Unsupported parameter storage type.")
            };
        }
        catch (Exception exception) when (exception is ArgumentException or Autodesk.Revit.Exceptions.ApplicationException)
        {
            RecordSkip($"element {id} read parameter {name}", exception);
            return null;
        }
    }

    private static object? ReadDouble(Parameter parameter)
    {
        var spec = parameter.Definition.GetDataType();
        if (spec == SpecTypeId.Number || !UnitUtils.IsMeasurableSpec(spec)) return parameter.AsDouble();
        var measurement = ViewElementReader.ReadDisplayMeasurement(parameter.AsDouble(), spec, includeAngle: true);
        return measurement.Value is double value ? value : parameter.AsValueString();
    }
}
